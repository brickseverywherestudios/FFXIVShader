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
        public float[] Uvs = Array.Empty<float>();       // per vertex 8: u, v, smooth normal (octahedral x, y); second u, v, share of the second layer, 0
        public uint[] Indices = Array.Empty<uint>();     // model-local vertex indices
        public List<Part> Parts = new();                 // one per mesh: its index range and material
        public Vector3 Min, Max;
    }

    /// <summary>One mesh of a model: a range of its index list, drawn with one material.</summary>
    public readonly record struct Part(uint IndexStart, uint IndexCount, int Material);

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
    public bool Grass = true;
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
                var g = LoadGeometry(data, inst.Path, result);
                if (g == null) { result.FailedModels++; result.Geometries[inst.Path] = new Geometry { Path = inst.Path }; continue; }
                result.Geometries[inst.Path] = g;
                result.Triangles += g.Indices.Length / 3;
                if (++done % 100 == 0) Status = $"Loading models: {done} unique so far...";
            }
            PlaceTerrain(data, result);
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
            foreach (var mesh in model.Meshes)
            {
                if (mesh?.Vertices == null || mesh.Indices == null || mesh.Indices.Length < 3) continue;
                var baseVertex = (uint)(positions.Count / 3);
                foreach (var v in mesh.Vertices)
                {
                    var p = v.Position ?? Vector4.Zero;
                    positions.Add(p.X); positions.Add(p.Y); positions.Add(p.Z);
                    var uv = v.UV ?? Vector4.Zero;
                    var nrm = v.Normal ?? Vector3.Zero;
                    var oct = Octahedral(new Vector3(nrm.X, nrm.Y, nrm.Z));
                    uvs.Add(uv.X); uvs.Add(uv.Y); uvs.Add(oct.X); uvs.Add(oct.Y);
                    uvs.Add(uv.Z); uvs.Add(uv.W); uvs.Add(Math.Clamp(v.Color?.W ?? 0, 0, 1)); uvs.Add(0);
                    var p3 = new Vector3(p.X, p.Y, p.Z);
                    min = Vector3.Min(min, p3);
                    max = Vector3.Max(max, p3);
                }
                var start = (uint)indices.Count;
                foreach (var i in mesh.Indices) indices.Add(baseVertex + i);
                parts.Add(new Part(start, (uint)mesh.Indices.Length, LoadMaterial(data, mesh.Material, result)));
            }
            if (indices.Count < 3) return new Geometry { Path = path };
            return new Geometry
            {
                Path = path, Positions = positions.ToArray(), Uvs = uvs.ToArray(), Indices = indices.ToArray(),
                Parts = parts, Min = min, Max = max,
            };
        }
        catch (Exception e)
        {
            Plugin.Log.Debug($"Model load failed {path}: {e.Message}");
            return null;
        }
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
