using System;
using System.Collections.Generic;
using System.Linq;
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
        public float[] Uvs = Array.Empty<float>();       // per vertex 8: u, v, smooth normal (octahedral x, y); second u, v, share of the second layer, sway
        /// <summary>Some corners sway in the wind (the last Uvs entry holds the bits of the second vertex colour: r, g, b in bytes 0-2).</summary>
        public bool Sways;
        public uint[] Indices = Array.Empty<uint>();     // model-local vertex indices
        public List<Part> Parts = new();                 // one per mesh: its index range and material
        public Vector3 Min, Max;
    }

    /// <summary>One mesh of a model: a range of its index list, drawn with one material.</summary>
    public readonly record struct Part(uint IndexStart, uint IndexCount, int Material)
    {
        /// <summary>For diagnostics: model, kind of mesh, material, shader.</summary>
        public string? About { get; init; }
    }

    /// <summary>What a ray hit needs of a material: diffuse texture, cut-out threshold, tint and glow.</summary>
    /// <summary>IsWater: a water surface (water/river shader): see-through for rays, a mirror for reflections.</summary>
    public readonly record struct MaterialInfo(int Texture, float AlphaThreshold, Vector3 DiffuseColor, Vector3 EmissiveColor, bool IsWater = false)
    {
        /// <summary>Bumps, roughness and tint of the shine in one picture (R, G = normal, B = roughness, A = tint); -1 = none.</summary>
        public int Surface { get; init; } = -1;
        /// <summary>Second layer, painted over the first by the vertex colour's alpha; -1 = none.</summary>
        public int Texture2 { get; init; } = -1;
        public int Surface2 { get; init; } = -1;
        public Vector3 DiffuseColor2 { get; init; } = Vector3.One;
        /// <summary>How often the pictures repeat: first layer (x, y), second (z, w).</summary>
        public Vector4 ColourScale { get; init; } = Vector4.One;
        public Vector4 SurfaceScale { get; init; } = Vector4.One;
        public Vector2 Bumpiness { get; init; } = Vector2.One;
        /// <summary>Where a glowing material glows and in which colours, same size as its colour picture; -1 = evenly.</summary>
        public int Glow { get; init; } = -1;
        /// <summary>Water: metres the wind can blow over it.</summary>
        public float Fetch { get; init; }
        /// <summary>Water with the river shader: may flow.</summary>
        public bool IsRiver { get; init; }
    }

    /// <summary>A diffuse texture, decoded to a small BGRA8 mip (at most 256 px).</summary>
    public sealed class TextureData
    {
        public int Width, Height;
        public byte[] Bgra = Array.Empty<byte>();
    }

    /// <summary>Material constant g_AlphaThreshold (CRC id): present and above 0 on cut-out materials (leaves, cloth edges).</summary>
    private const uint AlphaThresholdId = 0x29AC0223;
    /// <summary>Material constants g_DiffuseColor and g_EmissiveColor (CRC ids, bg.shpk).</summary>
    private const uint DiffuseColorId = 0x2C2A34DD, EmissiveColorId = 0x38A64362;

    // Material constants and samplers of bg.shpk by the CRC of their names (docs/findings.md, "Scenery surfaces").
    private const uint ColourScaleId = 0xA5D02C52, NormalScaleUvId = 0xBB99CF76, MultiDiffuseId = 0x3F8AC211, NormalStrengthId = 0xB5545FBB, MultiNormalStrengthId = 0x793AC5A3;
    private const uint ColourMap1 = 0x6968DF0A, NormalMap0 = 0xAAB4D9E9, NormalMap1 = 0xDDB3E97F, SpecularMap0 = 0x1BBC2F12, SpecularMap1 = 0x6CBB1F84;

    public readonly record struct Instance(string Path, Matrix4x4 World, bool IsTerrain, Vector3 TerrainCentre)
    {
        /// <summary>World is exact; TerrainCentre is only for ground that terrain.tera does not list.</summary>
        public bool TerrainPlaced { get; init; }
        /// <summary>A piece of the sea (the terrain's water plates). World is a guess from its grid cell; TerrainCentre is the
        /// middle of the game's box around it.</summary>
        public bool WaterPlate { get; init; }
    }

    public sealed class Result
    {
        public List<Instance> Instances = new();
        public Dictionary<string, Geometry> Geometries = new();
        public List<MaterialInfo> Materials = new();
        public List<TextureData> Textures = new();
        public Dictionary<string, int> MaterialIndex = new();
        public Dictionary<string, int> TextureIndex = new();
        public int BgObjects, TerrainPlates, FailedModels, FailedMaterials, CutoutMaterials, GlowingMaterials, WaterMaterials;
        public long Triangles;
        public double Seconds;
    }

    public volatile bool Requested;
    /// <summary>Take the grass along (takes effect with the next capture).</summary>
    public bool Grass;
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
                foreach (var waterPtr in t->WaterPlates)
                {
                    var plate = waterPtr.Value;
                    if (plate == null) continue;
                    var path = ModelPath(plate->ModelResourceHandle);
                    if (path == null) continue;
                    FFXIVClientStructs.FFXIV.Common.Math.AxisAlignedBounds box;
                    plate->ComputeAxisAlignedBounds(&box);
                    var size = (float)plate->TileWidth;
                    var cell = new Vector3(size * (plate->GridCoordinates.TileX + 0.5f), 0, size * (plate->GridCoordinates.TileZ + 0.5f));
                    var centre = ((Vector3)box.Min + (Vector3)box.Max) * 0.5f;
                    list.Add(new Instance(path, Matrix4x4.CreateTranslation(cell), false, centre) { WaterPlate = true });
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
                var g = LoadGeometry(data, inst.Path, result);
                if (g == null) { result.FailedModels++; result.Geometries[inst.Path] = new Geometry { Path = inst.Path }; continue; }
                result.Geometries[inst.Path] = g;
                result.Triangles += g.Indices.Length / 3;
                if (++done % 100 == 0) Status = $"Loading models: {done} unique so far...";
            }
            PlaceTerrain(data, result);
            PlaceSea(result);
            foreach (var g in result.Geometries.Values) FlattenWater(g, result);
            MeasureWater(result);
            var flowing = result.Geometries.Values.Sum(g => FindFlow(g, result));
            if (flowing > 0) Plugin.Log.Information($"Water: {flowing:N0} square metres of it flow.");
            if (Grass)
            {
                try { Plugin.Log.Information("Grass: " + GrassCapture.Add(data, result, p => LoadGeometry(data, p, result), p => LoadTexture(data, p, result, 1024))); }
                catch (Exception e) { Plugin.Log.Error(e, "Grass"); }
            }
            // Drop instances whose model failed or has no triangles.
            result.Instances.RemoveAll(i => result.Geometries[i.Path].Indices.Length == 0);
            result.Seconds = (DateTime.Now - start).TotalSeconds;
            Status = $"Captured {result.Instances.Count} instances ({bg} objects, {plates} terrain plates), " +
                     $"{result.Geometries.Count} unique models ({result.FailedModels} failed), {result.Triangles:N0} triangles, " +
                     $"{result.Materials.Count} materials ({result.CutoutMaterials} cut-out, {result.GlowingMaterials} glowing, {result.WaterMaterials} water, {result.FailedMaterials} failed), " +
                     $"{result.Textures.Count} textures in {result.Seconds:0.0} s. Building on the GPU...";
            Completed = result;
        }
        catch (Exception e)
        {
            Status = "Model loading failed: " + e.Message;
            Plugin.Log.Error(e, "World model loading");
        }
        finally { busy = false; }
    }

    /// <summary>Puts every piece of ground where the zone's terrain.tera says. The game's own box around a piece is not good enough:
    /// its middle can differ from the middle of the ground (docs/findings.md).</summary>
    private static void PlaceTerrain(Lumina.GameData data, Result result)
    {
        var files = new Dictionary<string, byte[]?>();
        int placed = 0, kept = 0;
        Vector3 worst = default;
        for (var i = 0; i < result.Instances.Count; i++)
        {
            var inst = result.Instances[i];
            if (!inst.IsTerrain) continue;
            var slash = inst.Path.LastIndexOf('/');
            var folder = inst.Path[..(slash + 1)];
            if (!files.TryGetValue(folder, out var tera))
                files[folder] = tera = data.FileExists(folder + "terrain.tera") ? data.GetFile(folder + "terrain.tera")?.Data : null;
            if (tera == null || tera.Length < 52 || !int.TryParse(inst.Path.AsSpan(slash + 1, inst.Path.Length - slash - 5), out var n) ||
                n < 0 || n >= BitConverter.ToInt32(tera, 4) || 56 + n * 4 > tera.Length) { kept++; continue; }
            var size = BitConverter.ToInt32(tera, 8);
            var at = new Vector3(size * (BitConverter.ToInt16(tera, 52 + n * 4) + 0.5f), 0, size * (BitConverter.ToInt16(tera, 54 + n * 4) + 0.5f));
            var g = result.Geometries[inst.Path];
            if (g.Indices.Length > 0) worst = Vector3.Max(worst, Vector3.Abs(inst.TerrainCentre - (g.Min + g.Max) * 0.5f - at));
            result.Instances[i] = inst with { World = Matrix4x4.CreateTranslation(at), TerrainPlaced = true };
            placed++;
        }
        Plugin.Log.Information($"Ground: {placed} pieces placed by terrain.tera, {kept} by their box. The box way would be off by up to {worst.X:F2}, {worst.Y:F2}, {worst.Z:F2} m.");
    }

    /// <summary>The sea: its grid cell if that agrees with the game's box around it, else the box.</summary>
    private static void PlaceSea(Result result)
    {
        int byCell = 0, byBox = 0;
        var worst = 0f;
        for (var i = 0; i < result.Instances.Count; i++)
        {
            var inst = result.Instances[i];
            if (!inst.WaterPlate || !result.Geometries.TryGetValue(inst.Path, out var g) || g.Indices.Length == 0) continue;
            var middle = (g.Min + g.Max) * 0.5f;
            var off = Vector3.Distance(inst.World.Translation + middle, inst.TerrainCentre);
            worst = MathF.Max(worst, off);
            if (off < 0.5f) byCell++;
            else { result.Instances[i] = inst with { World = Matrix4x4.CreateTranslation(inst.TerrainCentre - middle) }; byBox++; }
        }
        if (byCell + byBox > 0) Plugin.Log.Information($"Sea: {byCell} pieces placed by their grid cell, {byBox} by the game's box (cell and box up to {worst:F2} m apart).");
    }

    /// <summary>The game bends its flat waters upwards along beaches, so that they lie on the sand like a carpet (by up to a
    /// metre at Costa del Sol). Water is level: put those edges back down; the sand then rises out of it by itself.</summary>
    private static void FlattenWater(Geometry g, Result result)
    {
        var byHeight = new Dictionary<int, float>();            // area of level water by height (2 cm steps)
        var total = 0f;
        var sloping = new HashSet<int>();                       // vertices of gentle slopes
        var steep = new HashSet<int>();                         // waterfalls and the like: leave them
        foreach (var part in g.Parts)
        {
            if (part.Material < 0 || !result.Materials[part.Material].IsWater) continue;
            for (var i = (int)part.IndexStart; i + 2 < part.IndexStart + part.IndexCount; i += 3)
            {
                int a = (int)g.Indices[i], b = (int)g.Indices[i + 1], c = (int)g.Indices[i + 2];
                Vector3 At(int v) => new(g.Positions[v * 3], g.Positions[v * 3 + 1], g.Positions[v * 3 + 2]);
                var cross = Vector3.Cross(At(b) - At(a), At(c) - At(a));
                var flatArea = MathF.Abs(cross.Y) * 0.5f;
                var up = MathF.Abs(cross.Y) / MathF.Max(cross.Length(), 1e-9f);
                total += flatArea;
                if (up > 0.9999f)
                {
                    var step = (int)MathF.Round(At(a).Y * 50);
                    byHeight[step] = byHeight.GetValueOrDefault(step) + flatArea;
                }
                foreach (var v in new[] { a, b, c }) (up > 0.9f ? sloping : steep).Add(v);
            }
        }
        if (byHeight.Count == 0) return;
        var level = byHeight.MaxBy(h => h.Value);
        if (level.Value < total * 0.5f) return;                 // a river running downhill
        foreach (var v in sloping)
            if (!steep.Contains(v) && g.Positions[v * 3 + 1] - level.Key / 50f is > 0 and < 1.6f) g.Positions[v * 3 + 1] = level.Key / 50f;
    }

    /// <summary>How far the wind can blow over each water: its area divided by its length, so a long river counts with its width
    /// (the game uses its river shader for lakes too). All pieces at the same height (within a metre) count together,
    /// whatever their material: the game cuts the sea into an open part and strips along the beach.</summary>
    private static void MeasureWater(Result result)
    {
        var sizes = new Dictionary<int, (Vector2 Min, Vector2 Max, float Area, float Top)>();
        var heights = new Dictionary<int, HashSet<int>>();      // of each material
        foreach (var inst in result.Instances)
        {
            if (inst.IsTerrain || !result.Geometries.TryGetValue(inst.Path, out var g)) continue;
            foreach (var part in g.Parts)
            {
                if (part.Material < 0 || !result.Materials[part.Material].IsWater) continue;
                Vector3 min = new(float.MaxValue), max = new(float.MinValue);
                for (var c = 0; c < 8; c++)
                {
                    var p = Vector3.Transform(new Vector3((c & 1) == 0 ? g.Min.X : g.Max.X, (c & 2) == 0 ? g.Min.Y : g.Max.Y, (c & 4) == 0 ? g.Min.Z : g.Max.Z), inst.World);
                    min = Vector3.Min(min, p); max = Vector3.Max(max, p);
                }
                float area = 0, height = 0;
                for (var i = (int)part.IndexStart; i + 2 < part.IndexStart + part.IndexCount; i += 3)
                {
                    Vector3 Corner(int c) { var v = (int)g.Indices[i + c] * 3; return Vector3.Transform(new Vector3(g.Positions[v], g.Positions[v + 1], g.Positions[v + 2]), inst.World); }
                    var a = MathF.Abs(Vector3.Cross(Corner(1) - Corner(0), Corner(2) - Corner(0)).Y) * 0.5f;
                    area += a;
                    height += a * (Corner(0).Y + Corner(1).Y + Corner(2).Y) / 3;
                }
                var top = area > 0 ? height / area : max.Y;
                var key = (int)MathF.Round(top);
                if (!heights.TryGetValue(part.Material, out var at)) heights[part.Material] = at = new HashSet<int>();
                at.Add(key);
                var now = sizes.TryGetValue(key, out var s) ? s : (Min: new Vector2(float.MaxValue), Max: new Vector2(float.MinValue), Area: 0f, Top: top);
                sizes[key] = (Vector2.Min(now.Min, new Vector2(min.X, min.Z)), Vector2.Max(now.Max, new Vector2(max.X, max.Z)), now.Area + area, now.Top);
            }
        }
        static float Fetch((Vector2 Min, Vector2 Max, float Area, float Top) w) => 2 * w.Area / MathF.Max(1, Vector2.Distance(w.Min, w.Max));
        foreach (var (material, at) in heights)
            result.Materials[material] = result.Materials[material] with { Fetch = Fetch(sizes[at.MaxBy(h => sizes[h].Area)]) };
        foreach (var (_, water) in sizes.OrderByDescending(s => s.Value.Area).Take(4))
        {
            Plugin.Log.Information($"Water: at height {water.Top:F2}, {water.Area:F0} square metres, {Fetch(water):F0} m for the wind.");
        }
    }

    /// <summary>
    /// Which way and how fast rivers flow, written into the second uv of water (metres per second towards x and z; zero = still).
    /// On models with the river shader the picture's second axis (v) runs downstream (docs/findings.md, "Rivers"); the steeper,
    /// the faster. Flat and wide ones are lakes. Smoothed, so that neighbouring triangles don't tear the waves apart.
    /// Returns the square metres that flow.
    /// </summary>
    private static double FindFlow(Geometry g, Result result)
    {
        double flowing = 0;
        foreach (var part in g.Parts)
        {
            if (part.Material < 0 || !result.Materials[part.Material].IsWater) continue;
            var width = result.Materials[part.Material].Fetch;
            var river = result.Materials[part.Material].IsRiver;
            // Corners at the same spot count as one (the model splits them where its picture has a seam).
            var spots = new Dictionary<(int, int, int), int>();
            var spot = new Dictionary<int, int>();
            var flow = new List<Vector3>();                     // x, z = direction x area; y = slope x area
            var area = new List<float>();
            var sides = new HashSet<(int, int)>();
            var end = part.IndexStart + part.IndexCount;
            Vector3 At(int v) => new(g.Positions[v * 3], g.Positions[v * 3 + 1], g.Positions[v * 3 + 2]);
            for (var i = part.IndexStart; i < end; i++)
            {
                var v = (int)g.Indices[i];
                g.Uvs[v * 8 + 4] = g.Uvs[v * 8 + 5] = 0;
                if (spot.ContainsKey(v)) continue;
                var p = At(v) * 50;
                var key = ((int)MathF.Round(p.X), (int)MathF.Round(p.Y), (int)MathF.Round(p.Z));
                if (!spots.TryGetValue(key, out var s)) { spots[key] = s = flow.Count; flow.Add(default); area.Add(0); }
                spot[v] = s;
            }
            if (!river) continue;
            for (var i = (int)part.IndexStart; i + 2 < end; i += 3)
            {
                int a = (int)g.Indices[i], b = (int)g.Indices[i + 1], c = (int)g.Indices[i + 2];
                Vector3 e1 = At(b) - At(a), e2 = At(c) - At(a), n = Vector3.Cross(e1, e2);
                var size = n.Length();
                float u1 = g.Uvs[b * 8] - g.Uvs[a * 8], v1 = g.Uvs[b * 8 + 1] - g.Uvs[a * 8 + 1], u2 = g.Uvs[c * 8] - g.Uvs[a * 8], v2 = g.Uvs[c * 8 + 1] - g.Uvs[a * 8 + 1];
                var turn = u1 * v2 - v1 * u2;
                if (size < 1e-5f || MathF.Abs(turn) < 1e-9f) continue;
                var along = (e2 * u1 - e1 * u2) / turn;
                var level = new Vector2(along.X, along.Z);
                if (level.LengthSquared() < 1e-9f) continue;
                level = Vector2.Normalize(level);
                var slope = MathF.Sqrt(n.X * n.X + n.Z * n.Z) / MathF.Max(MathF.Abs(n.Y), size * 0.2f);
                foreach (var v in new[] { a, b, c }) { flow[spot[v]] += new Vector3(level.X, MathF.Min(slope, 1), level.Y) * size; area[spot[v]] += size; }
                foreach (var (p, q) in new[] { (spot[a], spot[b]), (spot[b], spot[c]), (spot[c], spot[a]) }) if (p != q) sides.Add(p < q ? (p, q) : (q, p));
            }
            for (var i = 0; i < flow.Count; i++) if (area[i] > 0) flow[i] /= area[i];
            for (var round = 0; round < 3; round++)
            {
                var sum = flow.ToArray();
                var count = new int[flow.Count];
                foreach (var (p, q) in sides) { sum[p] += flow[q]; sum[q] += flow[p]; count[p]++; count[q]++; }
                for (var i = 0; i < flow.Count; i++) flow[i] = sum[i] / (1 + count[i]);
            }
            float Speed(float slope) => MathF.Min(0.7f * Math.Clamp((120 - width) / 80, 0, 1) + 4.5f * MathF.Sqrt(MathF.Max(slope - 0.002f, 0)), 2.8f);
            foreach (var (v, s) in spot)
            {
                g.Uvs[v * 8 + 4] = flow[s].X * Speed(flow[s].Y);
                g.Uvs[v * 8 + 5] = flow[s].Z * Speed(flow[s].Y);
            }
            for (var i = (int)part.IndexStart; i + 2 < end; i += 3)
            {
                int a = (int)g.Indices[i], b = (int)g.Indices[i + 1], c = (int)g.Indices[i + 2];
                if (new Vector2(g.Uvs[a * 8 + 4], g.Uvs[a * 8 + 5]).Length() > 0.1f) flowing += MathF.Abs(Vector3.Cross(At(b) - At(a), At(c) - At(a)).Y) * 0.5f;
            }
        }
        return flowing;
    }

    private static Geometry? LoadGeometry(Lumina.GameData data, string path, Result result)
    {
        try
        {
            var model = new LuminaModel(data, path, LuminaModel.ModelLod.High, 1);
            var positions = new List<float>();
            var uvs = new List<float>();
            var indices = new List<uint>();
            var parts = new List<Part>();
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            var sways = false;
            foreach (var mesh in model.Meshes)
            {
                if (mesh?.Vertices == null || mesh.Indices == null || mesh.Indices.Length < 3) continue;
                var baseVertex = (uint)(positions.Count / 3);
                var colours = Colours(model.File, mesh.MeshIndex, mesh.Vertices.Length);
                for (var vi = 0; vi < mesh.Vertices.Length; vi++)
                {
                    var v = mesh.Vertices[vi];
                    var p = v.Position ?? Vector4.Zero;
                    positions.Add(p.X); positions.Add(p.Y); positions.Add(p.Z);
                    var uv = v.UV ?? Vector4.Zero;
                    var nrm = v.Normal ?? Vector3.Zero;
                    var oct = Octahedral(new Vector3(nrm.X, nrm.Y, nrm.Z));
                    uvs.Add(uv.X); uvs.Add(uv.Y); uvs.Add(oct.X); uvs.Add(oct.Y);
                    // Lumina keeps only the LAST vertex colour; models that sway have two, and the second is the sway.
                    var share = colours != null ? (colours[vi * 2] >> 24) / 255f : Math.Clamp(v.Color?.W ?? 0, 0, 1);
                    var sway = colours != null ? colours[vi * 2 + 1] & 0xFFFFFF : 0;
                    sways |= (sway & 0xFF00FF) != 0;
                    uvs.Add(uv.Z); uvs.Add(uv.W); uvs.Add(share); uvs.Add(BitConverter.UInt32BitsToSingle(sway));
                    var p3 = new Vector3(p.X, p.Y, p.Z);
                    min = Vector3.Min(min, p3);
                    max = Vector3.Max(max, p3);
                }
                var start = (uint)indices.Count;
                foreach (var i in mesh.Indices) indices.Add(baseVertex + i);
                parts.Add(new Part(start, (uint)mesh.Indices.Length, LoadMaterial(data, mesh.Material, result))
                    { About = $"{path} [{string.Join("+", mesh.Types ?? [])}] {mesh.Material?.MaterialPath} {mesh.Material?.ShaderPack} flags {mesh.Material?.File?.MaterialHeader.Unknown1:X}" });
            }
            if (indices.Count < 3) return new Geometry { Path = path };
            return new Geometry
            {
                Path = path, Positions = positions.ToArray(), Uvs = uvs.ToArray(), Indices = indices.ToArray(),
                Parts = parts, Min = min, Max = max, Sways = sways,
            };
        }
        catch (Exception e)
        {
            Plugin.Log.Debug($"Model load failed {path}: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Both vertex colours of a mesh straight from the file, as RGBA bytes (r in the lowest): pairs (first, second) per corner.
    /// Null unless the mesh has two colours as 4 bytes each. The second one says how a corner sways in the wind: r how far,
    /// g when (its share of the swing), b how far it bobs up (docs/findings.md, "How the game sways leaves and flags").
    /// </summary>
    private static uint[]? Colours(Lumina.Data.Files.MdlFile? file, int meshIndex, int count)
    {
        if (file == null || meshIndex < 0 || meshIndex >= file.Meshes.Length || meshIndex >= file.VertexDeclarations.Length) return null;
        Lumina.Data.Parsing.MdlStructs.VertexElement? first = null, second = null;
        foreach (var e in file.VertexDeclarations[meshIndex].VertexElements)
        {
            if (e.Stream == 255) break;
            if (e.Usage != 7 || e.Type != 8) continue;                  // colour, 4 bytes
            if (e.UsageIndex == 0) first = e; else if (e.UsageIndex == 1) second = e;
        }
        if (first is not { } a || second is not { } b) return null;
        var mesh = file.Meshes[meshIndex];
        if (mesh.VertexCount != count) return null;
        var start = (long)file.Lods[0].VertexDataOffset;
        var data = file.Data;
        var result = new uint[count * 2];
        uint At(Lumina.Data.Parsing.MdlStructs.VertexElement e, int v)
        {
            var o = start + mesh.VertexBufferOffset[e.Stream] + (long)v * mesh.VertexBufferStride[e.Stream] + e.Offset;
            return o < 0 || o + 4 > data.Length ? 0 : BitConverter.ToUInt32(data, (int)o);
        }
        for (var v = 0; v < count; v++) { result[v * 2] = At(a, v); result[v * 2 + 1] = At(b, v); }
        return result;
    }

    /// <summary>Index into result.Materials, or -1 (shaded with a plain colour) if it can't be loaded.</summary>
    private static int LoadMaterial(Lumina.GameData data, Lumina.Models.Materials.Material? material, Result result)
    {
        if (material?.MaterialPath == null) return -1;
        if (result.MaterialIndex.TryGetValue(material.MaterialPath, out var existing)) return existing;
        var index = -1;
        try
        {
            material.Update(data);
            var threshold = 0f;
            var diffuseColor = Vector3.One;
            var emissive = Vector3.Zero;
            Vector4 colourScale = Vector4.One, surfaceScale = Vector4.One;
            var diffuse2 = Vector3.One;
            var bumps = Vector2.One;
            var file = material.File;
            if (file?.Constants != null)
                foreach (var c in file.Constants)
                {
                    var o = c.ValueOffset / 4;
                    if (c.ConstantId == AlphaThresholdId && c.ValueSize >= 4) threshold = file.ShaderValues[o];
                    else if (c.ConstantId == DiffuseColorId && c.ValueSize >= 12)
                        diffuseColor = new Vector3(file.ShaderValues[o], file.ShaderValues[o + 1], file.ShaderValues[o + 2]);
                    else if (c.ConstantId == EmissiveColorId && c.ValueSize >= 12)
                        emissive = new Vector3(file.ShaderValues[o], file.ShaderValues[o + 1], file.ShaderValues[o + 2]);
                    else if (c.ConstantId == MultiDiffuseId && c.ValueSize >= 12)
                        diffuse2 = new Vector3(file.ShaderValues[o], file.ShaderValues[o + 1], file.ShaderValues[o + 2]);
                    else if (c.ConstantId == ColourScaleId && c.ValueSize >= 16)
                        colourScale = new Vector4(file.ShaderValues[o], file.ShaderValues[o + 1], file.ShaderValues[o + 2], file.ShaderValues[o + 3]);
                    else if (c.ConstantId == NormalScaleUvId && c.ValueSize >= 16)
                        surfaceScale = new Vector4(file.ShaderValues[o], file.ShaderValues[o + 1], file.ShaderValues[o + 2], file.ShaderValues[o + 3]);
                    else if (c.ConstantId == NormalStrengthId && c.ValueSize >= 4) bumps.X = file.ShaderValues[o];
                    else if (c.ConstantId == MultiNormalStrengthId && c.ValueSize >= 4) bumps.Y = file.ShaderValues[o];
                }
            var diffuse = material.Textures?.FirstOrDefault(t => t.TextureUsageSimple == Lumina.Models.Materials.Texture.Usage.Diffuse);
            var tex = diffuse == null ? -1 : LoadTexture(data, diffuse.TexturePath, result);
            var shader = material.ShaderPack ?? "";
            var isWater = shader.Contains("water", StringComparison.OrdinalIgnoreCase) || shader.Contains("river", StringComparison.OrdinalIgnoreCase);
            index = result.Materials.Count;
            string Map(uint sampler) => material.Textures?.FirstOrDefault(t => (uint)t.TextureUsageRaw == sampler)?.TexturePath ?? "";
            var second = Map(ColourMap1);
            result.Materials.Add(new MaterialInfo(tex, threshold, diffuseColor, emissive, isWater)
            {
                Surface = LoadSurface(data, Map(NormalMap0), Map(SpecularMap0), result),
                Texture2 = IsReal(second) ? LoadTexture(data, second, result) : -1,
                Surface2 = IsReal(second) ? LoadSurface(data, Map(NormalMap1), Map(SpecularMap1), result) : -1,
                Glow = emissive.X + emissive.Y + emissive.Z > 0.001f ? LoadGlow(data, tex, diffuse?.TexturePath ?? "", Map(SpecularMap0), result) : -1,
                IsRiver = shader.Contains("river", StringComparison.OrdinalIgnoreCase),
                DiffuseColor2 = diffuse2, ColourScale = colourScale * surfaceScale, SurfaceScale = surfaceScale, Bumpiness = bumps,
            });
            if (isWater) result.WaterMaterials++;
            if (threshold > 0) result.CutoutMaterials++;
            if (emissive.X + emissive.Y + emissive.Z > 0.001f) result.GlowingMaterials++;
        }
        catch (Exception e)
        {
            result.FailedMaterials++;
            Plugin.Log.Debug($"Material load failed {material.MaterialPath}: {e.Message}");
        }
        result.MaterialIndex[material.MaterialPath] = index;
        return index;
    }

    /// <summary>A unit direction as two numbers (octahedral mapping; decoded by OctDecode in RtCommon.hlsli).
    /// A zero vector (no normal in the model) gives (2, 2), which is never produced by a real normal: the shader then uses the triangle's
    /// own normal.</summary>
    private static Vector2 Octahedral(Vector3 n)
    {
        var l = MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z);
        if (l < 1e-6f) return new Vector2(2, 2);                       // marker: no normal
        n /= l;
        if (n.Z >= 0) return new Vector2(n.X, n.Y);
        return new Vector2((1 - MathF.Abs(n.Y)) * MathF.Sign(n.X == 0 ? 1 : n.X), (1 - MathF.Abs(n.X)) * MathF.Sign(n.Y == 0 ? 1 : n.Y));
    }

    private static bool IsReal(string path) => path.Length > 0 && !path.Contains("/dummy", StringComparison.OrdinalIgnoreCase);

    /// <summary>The normal and the "specular" picture (g = roughness, b = tint of the shine) in one, at most 128 px.</summary>
    private static int LoadSurface(Lumina.GameData data, string normal, string specular, Result result)
    {
        if (!IsReal(normal)) normal = "";
        if (!IsReal(specular)) specular = "";
        if (normal.Length == 0 && specular.Length == 0) return -1;
        var key = normal + "|" + specular;
        if (result.TextureIndex.TryGetValue(key, out var existing)) return existing;
        TextureData? Read(string path)
        {
            try
            {
                var tex = path.Length == 0 ? null : data.GetFile<Lumina.Data.Files.TexFile>(path);
                if (tex == null) return null;
                var mip = 0;
                while (mip + 1 < tex.Header.MipCount && Math.Max(tex.TextureBuffer.WidthOfMipmap(mip), tex.TextureBuffer.HeightOfMipmap(mip)) > 128) mip++;
                var small = tex.TextureBuffer.Filter(mip, 0, Lumina.Data.Files.TexFile.TextureFormat.B8G8R8A8);
                return new TextureData { Width = small.Width, Height = small.Height, Bgra = small.RawData };
            }
            catch (Exception e) { Plugin.Log.Debug($"Texture load failed {path}: {e.Message}"); return null; }
        }
        TextureData? n = Read(normal), s = Read(specular);
        var size = n ?? s;
        var index = -1;
        if (size != null)
        {
            var both = new TextureData { Width = size.Width, Height = size.Height, Bgra = new byte[size.Width * size.Height * 4] };
            for (var y = 0; y < size.Height; y++)
            for (var x = 0; x < size.Width; x++)
            {
                var o = (y * size.Width + x) * 4;
                both.Bgra[o + 2] = n == null ? (byte)128 : n.Bgra[o + 2];
                both.Bgra[o + 1] = n == null ? (byte)128 : n.Bgra[o + 1];
                var at = s == null ? 0 : (y * s.Height / size.Height * s.Width + x * s.Width / size.Width) * 4;
                both.Bgra[o] = s == null ? (byte)180 : s.Bgra[at + 1];              // roughness
                both.Bgra[o + 3] = s == null ? (byte)0 : s.Bgra[at];                // tint
            }
            index = result.Textures.Count;
            result.Textures.Add(both);
        }
        result.TextureIndex[key] = index;
        return index;
    }

    /// <summary>The game's glow (bg.shpk) = glow colour x the surface's own colour x the shine picture's alpha. The last two
    /// in one picture (stored as a square root, like colours).</summary>
    private static int LoadGlow(Lumina.GameData data, int colour, string path, string specular, Result result)
    {
        if (colour < 0) return -1;
        var key = path + "|glow|" + specular;
        if (result.TextureIndex.TryGetValue(key, out var existing)) return existing;
        var c = result.Textures[colour];
        TextureData? mask = null;
        try
        {
            var tex = IsReal(specular) ? data.GetFile<Lumina.Data.Files.TexFile>(specular) : null;
            if (tex != null)
            {
                var mip = 0;
                while (mip + 1 < tex.Header.MipCount && tex.TextureBuffer.WidthOfMipmap(mip) > c.Width) mip++;
                var small = tex.TextureBuffer.Filter(mip, 0, Lumina.Data.Files.TexFile.TextureFormat.B8G8R8A8);
                mask = new TextureData { Width = small.Width, Height = small.Height, Bgra = small.RawData };
            }
        }
        catch (Exception e) { Plugin.Log.Debug($"Texture load failed {specular}: {e.Message}"); }
        var glow = new TextureData { Width = c.Width, Height = c.Height, Bgra = new byte[c.Width * c.Height * 4] };
        for (var y = 0; y < c.Height; y++)
        for (var x = 0; x < c.Width; x++)
        {
            var o = (y * c.Width + x) * 4;
            var a = mask == null ? 1 : MathF.Sqrt(mask.Bgra[(y * mask.Height / c.Height * mask.Width + x * mask.Width / c.Width) * 4 + 3] / 255f);
            for (var k = 0; k < 3; k++) glow.Bgra[o + k] = (byte)(c.Bgra[o + k] * a + 0.5f);
            glow.Bgra[o + 3] = 255;
        }
        result.Textures.Add(glow);
        return result.TextureIndex[key] = result.Textures.Count - 1;
    }

    private static int LoadTexture(Lumina.GameData data, string path, Result result, int most = 256)
    {
        if (result.TextureIndex.TryGetValue(path, out var existing)) return existing;
        var index = -1;
        try
        {
            var tex = data.GetFile<Lumina.Data.Files.TexFile>(path);
            if (tex != null)
            {
                // First mip that is at most this many px on its long side (or the top one if smaller).
                var buffer = tex.TextureBuffer;
                var mip = 0;
                while (mip + 1 < tex.Header.MipCount && Math.Max(buffer.WidthOfMipmap(mip), buffer.HeightOfMipmap(mip)) > most) mip++;
                var small = buffer.Filter(mip, 0, Lumina.Data.Files.TexFile.TextureFormat.B8G8R8A8);
                index = result.Textures.Count;
                result.Textures.Add(new TextureData { Width = small.Width, Height = small.Height, Bgra = small.RawData });
            }
        }
        catch (Exception e) { Plugin.Log.Debug($"Texture load failed {path}: {e.Message}"); }
        result.TextureIndex[path] = index;
        return index;
    }
}
