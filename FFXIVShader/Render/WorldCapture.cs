using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using LuminaModel = Lumina.Models.Models.Model;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace FFXIVShader.Render;

/// <summary>
/// Builds our own copy of the visible world for ray tracing, from the game's LIVE scene graph
/// (so only layers that are really active are included):
///  1. Snapshot (game thread): walk Scene.World's object tree; record every BgObject's model path
///     and transform, and every terrain plate's model path and world-space bounds centre.
///  2. Load (background): parse each unique .mdl once with Lumina into one merged triangle list
///     (high LOD), with its local bounding box.
///  3. The DX12 side (<see cref="WorldAccel"/>) turns the result into acceleration structures.
/// Characters, effects and water surfaces are not included yet.
/// </summary>
public sealed unsafe class WorldCapture
{
    public sealed class Geometry
    {
        public string Path = "";
        public float[] Positions = Array.Empty<float>(); // xyz per vertex, model space
        public uint[] Indices = Array.Empty<uint>();
        public Vector3 Min, Max;
    }

    public readonly record struct Instance(string Path, Matrix4x4 World, bool IsTerrain, Vector3 TerrainCentre);

    public sealed class Result
    {
        public List<Instance> Instances = new();
        public Dictionary<string, Geometry> Geometries = new();
        public int BgObjects, TerrainPlates, FailedModels;
        public long Triangles;
        public double Seconds;
    }

    public volatile bool Requested;
    public string Status { get; private set; } = "Not captured yet.";
    /// <summary>Set when a capture finished; taken (and cleared) by the DX12 side.</summary>
    public volatile Result? Completed;
    private volatile bool busy;

    /// <summary>Game thread (framework update): take the snapshot if requested.</summary>
    public void OnFrameworkUpdate()
    {
        if (!Requested || busy) return;
        Requested = false;
        busy = true;
        var start = DateTime.Now;
        List<Instance> instances;
        int bg, plates;
        try { (instances, bg, plates) = Snapshot(); }
        catch (Exception e)
        {
            busy = false;
            Status = "Snapshot failed: " + e.Message;
            Plugin.Log.Error(e, "World snapshot");
            return;
        }
        Status = $"Snapshot: {bg} objects, {plates} terrain plates. Loading models...";
        Task.Run(() => Load(instances, bg, plates, start));
    }

    private static (List<Instance>, int, int) Snapshot()
    {
        var list = new List<Instance>();
        int bg = 0, plates = 0;
        var world = World.Instance();
        if (world == null) return (list, 0, 0);
        var visited = new HashSet<nint>();
        Visit((SceneObject*)world, 0, list, visited, ref bg, ref plates);
        return (list, bg, plates);
    }

    private static void Visit(SceneObject* o, int depth, List<Instance> list, HashSet<nint> visited, ref int bg, ref int plates)
    {
        if (o == null || depth > 64 || !visited.Add((nint)o)) return;
        switch (o->GetObjectType())
        {
            case ObjectType.BgObject:
            {
                var b = (BgObject*)o;
                var path = ModelPath(b->ModelResourceHandle);
                if (path != null)
                {
                    var world = Matrix4x4.CreateScale((Vector3)o->Scale) *
                                Matrix4x4.CreateFromQuaternion((Quaternion)o->Rotation) *
                                Matrix4x4.CreateTranslation((Vector3)o->Position);
                    list.Add(new Instance(path, world, false, default));
                    bg++;
                }
                break;
            }
            case ObjectType.Terrain:
            {
                var t = (Terrain*)o;
                foreach (var platePtr in t->TerrainPlates)
                {
                    var plate = platePtr.Value;
                    if (plate == null) continue;
                    var path = ModelPath(plate->ModelResourceHandle);
                    if (path == null) continue;
                    list.Add(new Instance(path, Matrix4x4.Identity, true, (Vector3)plate->BoundsCenter));
                    plates++;
                }
                break;
            }
        }

        // Children form a circular sibling list.
        var first = o->ChildObject;
        var c = first;
        for (var guard = 0; c != null && guard < 100000; guard++)
        {
            Visit(c, depth + 1, list, visited, ref bg, ref plates);
            c = c->NextSiblingObject;
            if (c == first) break;
        }
    }

    private static string? ModelPath(FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.ModelResourceHandle* h)
    {
        if (h == null) return null;
        var name = h->ResourceHandle.FileName.ToString();
        return string.IsNullOrEmpty(name) || !name.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) ? null : name;
    }

    private void Load(List<Instance> instances, int bg, int plates, DateTime start)
    {
        var result = new Result { Instances = instances, BgObjects = bg, TerrainPlates = plates };
        try
        {
            var data = Plugin.DataManager.GameData;
            var done = 0;
            foreach (var inst in instances)
            {
                if (result.Geometries.ContainsKey(inst.Path)) continue;
                var g = LoadGeometry(data, inst.Path);
                if (g == null) { result.FailedModels++; result.Geometries[inst.Path] = new Geometry { Path = inst.Path }; continue; }
                result.Geometries[inst.Path] = g;
                result.Triangles += g.Indices.Length / 3;
                if (++done % 100 == 0) Status = $"Loading models: {done} unique so far...";
            }
            // Drop instances whose model failed or has no triangles.
            result.Instances.RemoveAll(i => result.Geometries[i.Path].Indices.Length == 0);
            result.Seconds = (DateTime.Now - start).TotalSeconds;
            Status = $"Captured {result.Instances.Count} instances ({bg} objects, {plates} terrain plates), " +
                     $"{result.Geometries.Count} unique models ({result.FailedModels} failed), {result.Triangles:N0} triangles " +
                     $"in {result.Seconds:0.0} s. Building on the GPU...";
            Completed = result;
        }
        catch (Exception e)
        {
            Status = "Model loading failed: " + e.Message;
            Plugin.Log.Error(e, "World model loading");
        }
        finally { busy = false; }
    }

    private static Geometry? LoadGeometry(Lumina.GameData data, string path)
    {
        try
        {
            var model = new LuminaModel(data, path, LuminaModel.ModelLod.High, 1);
            var positions = new List<float>();
            var indices = new List<uint>();
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            foreach (var mesh in model.Meshes)
            {
                if (mesh?.Vertices == null || mesh.Indices == null) continue;
                var baseVertex = (uint)(positions.Count / 3);
                foreach (var v in mesh.Vertices)
                {
                    var p = v.Position ?? Vector4.Zero;
                    positions.Add(p.X); positions.Add(p.Y); positions.Add(p.Z);
                    var p3 = new Vector3(p.X, p.Y, p.Z);
                    min = Vector3.Min(min, p3);
                    max = Vector3.Max(max, p3);
                }
                foreach (var i in mesh.Indices) indices.Add(baseVertex + i);
            }
            if (indices.Count < 3) return new Geometry { Path = path };
            return new Geometry { Path = path, Positions = positions.ToArray(), Indices = indices.ToArray(), Min = min, Max = max };
        }
        catch (Exception e)
        {
            Plugin.Log.Debug($"Model load failed {path}: {e.Message}");
            return null;
        }
    }
}
