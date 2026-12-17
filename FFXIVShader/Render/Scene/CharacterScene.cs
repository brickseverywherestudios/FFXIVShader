using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D12_ELEMENTS_LAYOUT;
using static TerraFX.Interop.DirectX.D3D12_HEAP_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_GEOMETRY_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_GEOMETRY_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_BARRIER_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_STATES;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using GameControl = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace FFXIVShader.Render;

/// <summary>
/// The local player's character in the ray-traced scene, posed every frame.
///  - When the worn models change: read each .mdl (our own v6 reader, mods included via resolved paths),
///    reshape other-race gear with the racial deformer, merge everything into one vertex/index set
///    (on a worker thread).
///  - Every frame (render thread): read the live skeleton (Havok model pose), build skin matrices
///    (inverse rest pose * live pose * character transform), skin all vertices on the CPU straight into
///    an upload ring (world space), and rebuild the character's BLAS from it on the GPU.
/// The maths is verified offline against the game's own silhouette (docs/findings.md).
/// Shader side (RtCommon.hlsli): instance mask 0x04, InstanceContributionToHitGroupIndex = 0x800000,
/// t13 = indices, t14 = this frame's world positions, t15 = first index per mesh, t24 = uv and strand
/// direction per corner, t25 = the real colours (<see cref="CharacterTextures"/>), u11 = learned average colours.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class CharacterScene : IDisposable
{
    public const uint InstanceFlag = 0x800000;
    public const uint InstanceMask = 0x04;
    public const int MaxMeshes = 256;
    /// <summary>In t15: this mesh is hair (RtCommon.hlsli, CharacterIsHair).</summary>
    private const uint HairFlag = 0x80000000;
    /// <summary>... and nothing but fur (a tail).</summary>
    private const uint FurFlag = 0x40000000;
    /// <summary>... clothes on the upper body: hair rests on them.</summary>
    private const uint TopFlag = 0x20000000;
    public const int AlbedoStride = 32;   // per mesh: uint3 colour sums + count, float3 learned colour + valid
    private const int Slots = 3;

    public string Status { get; private set; } = "No character yet.";
    /// <summary>This frame's upload ring slot (valid after <see cref="Record"/>).</summary>
    public int Slot => slot;

    private sealed class Geometry
    {
        public Vector3[] Rest = Array.Empty<Vector3>();       // reshaped to the wearer's race, model space
        public ushort[] Bones = Array.Empty<ushort>();        // vertexCount * 8, index into BoneNames
        public float[] Weights = Array.Empty<float>();       // vertexCount * 8, normalised
        public uint[] Indices = Array.Empty<uint>();         // into Rest
        public List<(uint Start, uint Count, bool Hair)> Meshes = new();
        public Vector4[] Corners = Array.Empty<Vector4>();   // per index: uv, strand direction (parts of the triangle's two edges)
        public string[] BoneNames = Array.Empty<string>();
        public byte[] Textures = Array.Empty<byte>();         // CharacterTextures.Pack
        public HashSet<(uint Start, uint Count)> HairDraws = new(), WholeHair = new();
        public HashSet<int> FurMeshes = new(), TopMeshes = new();
        public List<int> HairVertices = new();                // into Rest
        public StrandGrowth.Point[] StrandPoints = Array.Empty<StrandGrowth.Point>();
        public uint[] StrandGuides = Array.Empty<uint>();
        public StrandGrowth.Link[] StrandLinks = Array.Empty<StrandGrowth.Link>();
        public StrandGrowth.Segment[] StrandSegments = Array.Empty<StrandGrowth.Segment>();
        public string Summary = "";
    }

    private volatile Geometry? pending;
    private Geometry? geometry;
    private Task? loading;
    private readonly nint[] lastHandles = new nint[64];
    private static RaceDeformer? deformer;

    // Skeleton lookup for the current geometry.
    private nint skeletonKey;
    private int[] bonePartial = Array.Empty<int>(), boneIndex = Array.Empty<int>();
    private Matrix4x4[] invRest = Array.Empty<Matrix4x4>();
    private Matrix4x4[] skin = Array.Empty<Matrix4x4>();

    // DX12.
    private Dx12Bridge? bridge;
    private ID3D12Resource* dummy, albedo, indexBuf, geomBuf, cornerBuf, textureBuf, textureUpload, posRing, blas, scratch;
    private byte* posMapped;
    private D3D12_RAYTRACING_GEOMETRY_DESC[] blasGeoms = Array.Empty<D3D12_RAYTRACING_GEOMETRY_DESC>();
    private readonly ulong[] slotFence = new ulong[Slots];
    private int frame, slot;
    private bool recorded, texturesCopied, resetAlbedo = true;
    private long lastLook;
    private DateTime lastLoad;
    private ulong positionsAddress;

    public void Init(Dx12Bridge b)
    {
        if (bridge != null) return;
        bridge = b;
        dummy = b.CreateBuffer(256, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        albedo = b.CreateBuffer(MaxMeshes * AlbedoStride, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
            D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        try { strands.Init(b); }
        catch (Exception e) { StrandStatus = "Hair strands unavailable: " + e.Message; Plugin.Log.Error(e, "Hair strands"); }
    }

    /// <summary>GPU addresses for t13 (indices), t14 (positions), t15 (mesh starts) and u11 (colours); valid even without a character.</summary>
    public void GetAddresses(Span<ulong> a)
    {
        var d = dummy->GetGPUVirtualAddress();
        var has = geometry != null && indexBuf != null;
        a[0] = has ? indexBuf->GetGPUVirtualAddress() : d;
        a[1] = has && positionsAddress != 0 ? positionsAddress : d;
        a[2] = has ? geomBuf->GetGPUVirtualAddress() : d;
        a[3] = albedo->GetGPUVirtualAddress();
    }

    private readonly StrandHair strands = new();
    // ---- what a hat leaves of the hair: the parts the game really draws
    private (uint Start, uint Count)[] visible = Array.Empty<(uint, uint)>(), visibleNext = Array.Empty<(uint, uint)>();
    private int visibleFor;

    /// <summary>Render thread, every frame the game's hair was taken out: which draws it was going to make.</summary>
    public void WatchHairParts(IReadOnlySet<(uint Start, uint Count)> seen)
    {
        if (seen.Count == 0) return;
        if (seen.Count != visibleNext.Length || !Array.TrueForAll(visibleNext, seen.Contains))
        {
            visibleNext = seen.OrderBy(x => x).ToArray();
            visibleFor = 0;
        }
        else if (++visibleFor == 20 && geometry is { } g)                       // it stays like this: not a passing detail level
            visible = Array.TrueForAll(visibleNext, g.WholeHair.Contains) ? Array.Empty<(uint, uint)>() : visibleNext;
    }

    /// <summary>The draws that make up the player's hair and tail.</summary>
    public HashSet<(uint Start, uint Count)>? HairDraws => geometry?.HairDraws;
    /// <summary>Set by the renderer each frame: grow real hair strands (StrandHair).</summary>
    public bool StrandsWanted { get; set; }
    public (Vector2 Speed, float Travelled) Wind { set => strands.Wind = value; }
    /// <summary>From the camera to the hair, metres (how many strands are worth drawing).</summary>
    public float CameraDistance { get; set; }
    /// <summary>This frame's TLAS has the strands (<see cref="StrandInstance"/>).</summary>
    public bool StrandsInScene { get; private set; }
    public D3D12_RAYTRACING_INSTANCE_DESC StrandInstance { get; private set; }
    public ulong StrandVertsAddress => strands.Ready ? strands.VertsAddress : dummy->GetGPUVirtualAddress();
    public ulong StrandSegmentsAddress => strands.Ready ? strands.SegmentsAddress : dummy->GetGPUVirtualAddress();
    public string StrandStatus { get; private set; } = "";
    public bool StrandsReady => strands.Ready;
    public ulong LastStrandVertsAddress => strands.Ready ? strands.LastVertsAddress : dummy->GetGPUVirtualAddress();
    /// <summary>GPU address of last frame's vertices (this frame's right after a change of gear).</summary>
    public ulong LastPositionsAddress => lastPositionsAddress != 0 ? lastPositionsAddress : positionsAddress != 0 ? positionsAddress : dummy->GetGPUVirtualAddress();
    private ulong lastPositionsAddress;
    /// <summary>This frame's world positions of the hair ribbons' corners (to find the hair on screen).</summary>
    public Vector3[] HairPositions { get; private set; } = Array.Empty<Vector3>();

    /// <summary>GPU address for t25: the real colours per mesh.</summary>
    public ulong TexturesAddress => geometry != null && textureBuf != null ? textureBuf->GetGPUVirtualAddress() : dummy->GetGPUVirtualAddress();

    /// <summary>GPU address for t24: uv and strand direction of every triangle corner.</summary>
    public ulong CornersAddress => geometry != null && cornerBuf != null ? cornerBuf->GetGPUVirtualAddress() : dummy->GetGPUVirtualAddress();

    /// <summary>True once after the character's models changed: the learned colours must be cleared.</summary>
    public bool ConsumeAlbedoReset()
    {
        var r = resetAlbedo;
        resetAlbedo = false;
        return r;
    }

    /// <summary>Render thread, once per frame after Present: remember which GPU work used this frame's ring slot.</summary>
    public void EndFrame()
    {
        if (!recorded || bridge == null) return;
        slotFence[slot] = bridge.LatestValue;
        recorded = false;
    }

    /// <summary>
    /// Render thread: pose the character and record its BLAS build into <paramref name="list"/>.
    /// False if there is no character (yet); otherwise <paramref name="instance"/> is its TLAS entry.
    /// </summary>
    public bool Record(ID3D12GraphicsCommandList4* list, out D3D12_RAYTRACING_INSTANCE_DESC instance)
    {
        instance = default;
        if (bridge == null) return false;
        var chara = LocalCharacter();
        if (chara == null) { Status = "No character to trace."; return false; }

        WatchModels(chara);
        if (pending is { } next)
        {
            pending = null;
            Swap(next);
        }
        var g = geometry;
        if (textureUpload != null && !texturesCopied)
        {
            list->CopyBufferRegion(textureBuf, 0, textureUpload, 0, (ulong)g!.Textures.Length);
            var ready = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION };
            ready.Transition.pResource = textureBuf;
            ready.Transition.Subresource = 0xFFFFFFFF;
            ready.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_DEST;
            ready.Transition.StateAfter = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
            list->ResourceBarrier(1, &ready);
            texturesCopied = true;
        }
        if (g == null || indexBuf == null) { if (loading == null) Status = "Loading the character's models..."; return false; }

        var skel = chara->Skeleton;
        if (skel == null || skel->PartialSkeletonCount == 0) return false;
        if (!PoseBones(skel, g)) { Status = "Skeleton not readable this frame."; return false; }

        // This frame's ring slot: wait (rarely needed) until the GPU finished the frame that used it last.
        frame++;
        slot = frame % Slots;
        bridge.WaitFor(slotFence[slot]);
        recorded = true;
        var dst = (Vector3*)(posMapped + (long)slot * g.Rest.Length * 12);
        SkinInto(g, dst);
        if (HairPositions.Length != g.HairVertices.Count) HairPositions = new Vector3[g.HairVertices.Count];
        for (var i = 0; i < HairPositions.Length; i++) HairPositions[i] = Skinned(g, g.HairVertices[i]);
        lastPositionsAddress = positionsAddress;
        positionsAddress = posRing->GetGPUVirtualAddress() + (ulong)((long)slot * g.Rest.Length * 12);

        for (var i = 0; i < blasGeoms.Length; i++) blasGeoms[i].Triangles.VertexBuffer.StartAddress = positionsAddress;
        fixed (D3D12_RAYTRACING_GEOMETRY_DESC* pd = blasGeoms)
        {
            var build = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
            {
                DestAccelerationStructureData = blas->GetGPUVirtualAddress(),
                Inputs = BlasInputs(pd, blasGeoms.Length),
                ScratchAccelerationStructureData = scratch->GetGPUVirtualAddress(),
            };
            list->BuildRaytracingAccelerationStructure(&build, 0, null);
        }
        var barrier = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV };
        barrier.UAV.pResource = blas;
        list->ResourceBarrier(1, &barrier);
        GpuTimes.Mark(list, "character");
        StrandsInScene = StrandsWanted && strands.Ready;
        if (StrandsInScene) StrandInstance = strands.Record(list, blas->GetGPUVirtualAddress(), indexBuf->GetGPUVirtualAddress(), positionsAddress, geomBuf->GetGPUVirtualAddress(), slot, Body(g),
            new StrandHair.Wearer { Head = HeadCentre, HeadTurn = headTurn, Time = poseTime }, CameraDistance);

        var inst = new D3D12_RAYTRACING_INSTANCE_DESC();
        var t = (float*)&inst;
        t[0] = 1; t[5] = 1; t[10] = 1; // identity: vertices are already in world space
        inst.InstanceID = 0;
        inst.InstanceMask = (byte)InstanceMask;
        inst.InstanceContributionToHitGroupIndex = InstanceFlag;
        inst.AccelerationStructure = blas->GetGPUVirtualAddress();
        instance = inst;
        Status = "Tracing the character: " + g.Summary;
        return true;
    }

    // ---------------------------------------------------------------- game side

    private static CharacterBase* LocalCharacter()
    {
        var control = GameControl.Instance();
        if (control == null || control->LocalPlayer == null) return null;
        var draw = ((GameObject*)control->LocalPlayer)->DrawObject;
        if (draw == null || ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)draw)->GetObjectType() != ObjectType.CharacterBase) return null;
        return (CharacterBase*)draw;
    }

    /// <summary>Start a (re)load on a worker thread when the worn models change.</summary>
    private void WatchModels(CharacterBase* chara)
    {
        if (loading is { IsCompleted: false }) return;
        var count = Math.Min(chara->SlotCount, lastHandles.Length);
        var changed = false;
        for (var s = 0; s < lastHandles.Length; s++)
        {
            var m = s < count ? chara->Models[s] : null;
            var h = m == null ? 0 : (nint)m->ModelResourceHandle;
            if (h != lastHandles[s]) { lastHandles[s] = h; changed = true; }
        }
        // Dyes, skin and hair colours: also reload, but not more often than every 3 seconds (some gear animates its colours).
        var look = CharacterTextures.Fingerprint(chara) * 31 + HashParts(visible);
        if (!changed && (look == lastLook || DateTime.UtcNow - lastLoad < TimeSpan.FromSeconds(3))) return;
        lastLook = look;
        lastLoad = DateTime.UtcNow;

        var materials = new List<CharacterTextures.Source?[]>();
        var paths = new List<string>();
        for (var s = 0; s < count; s++)
        {
            var m = chara->Models[s];
            if (m == null || m->ModelResourceHandle == null) continue;
            paths.Add(m->ModelResourceHandle->ResourceHandle.FileName.ToString());
            materials.Add(CharacterTextures.Collect(chara, s));
        }
        // Target race: from the character's own body/face model; bone parents: from the live skeleton.
        ushort target = 0;
        foreach (var p in paths)
            if (p.Contains("/obj/face/") || p.Contains("/obj/body/")) { target = RaceDeformer.RaceOf(p); if (p.Contains("/obj/face/")) break; }
        var parents = SkeletonParents(chara->Skeleton);
        var parts = visible;
        if (changed) { parts = visible = visibleNext = Array.Empty<(uint, uint)>(); lastLook = CharacterTextures.Fingerprint(chara) * 31 + HashParts(visible); }
        Status = "Loading the character's models...";
        loading = Task.Run(() =>
        {
            try { pending = Load(paths, materials, parts, target, parents); }
            catch (Exception e)
            {
                Status = "Character load failed: " + e.Message;
                Plugin.Log.Error(e, "Character load");
            }
        });
    }

    private static long HashParts((uint Start, uint Count)[] parts)
    {
        long h = 7;
        foreach (var (a, b) in parts) h = h * 1000003 + a * 31L + b;
        return h;
    }

    /// <summary>Triangles of a hair mesh the game doesn't draw; null = all are drawn, or not known (yet).</summary>
    private static bool[]? HiddenTriangles(CharacterModel model, int mesh, (uint Start, uint Count)[] visible)
    {
        if (mesh >= model.Near.Count) return null;
        var (from, count) = model.Near[mesh];
        var mine = new List<(uint Start, uint Count)>();
        foreach (var v in visible)
            foreach (var (start, n, _) in model.Draws)
                if (start == v.Start && n == v.Count && start >= from && start + n <= from + count) { mine.Add(v); break; }
        if (mine.Count == 0 || mine.Exists(v => v.Count == count)) return null;
        var hidden = new bool[count / 3];
        for (var t = 0; t < hidden.Length; t++) hidden[t] = !mine.Exists(v => from + t * 3 >= v.Start && from + t * 3 < v.Start + v.Count);
        return hidden;
    }

    internal static Dictionary<string, string> SkeletonParents(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel)
    {
        var result = new Dictionary<string, string>();
        if (skel == null) return result;
        for (var p = 0; p < skel->PartialSkeletonCount; p++)
        {
            var hk = HkSkeleton(skel, p);
            if (hk == null) continue;
            var parents = *(short**)(hk + 24);
            var count = *(int*)(hk + 32);
            var bones = *(byte**)(hk + 40);
            for (var b = 0; b < count; b++)
                if (parents[b] >= 0) result[BoneName(bones, b)] = BoneName(bones, parents[b]);
        }
        return result;
    }

    private static readonly object DeformerLock = new();

    /// <summary>Gear made for another race is reshaped to the wearer's. False if it fits as it is.</summary>
    internal static bool Reshape(CharacterModel model, ushort race, ushort targetRace, Dictionary<string, string> parentOf)
    {
        if (targetRace == 0 || race == 0 || race == targetRace) return false;
        lock (DeformerLock)
        {
            if (deformer == null && Plugin.DataManager.GameData.GetFile("chara/xls/boneDeformer/human.pbd")?.Data is { } pbd) deformer = new RaceDeformer(pbd);
            if (deformer?.Chain(race, targetRace) is not { } chain) return false;
            RaceDeformer.Apply(model, chain, parentOf);
        }
        return true;
    }

    private static Geometry Load(List<string> paths, List<CharacterTextures.Source?[]> materials, (uint Start, uint Count)[] visible, ushort targetRace, Dictionary<string, string> parentOf)
    {
        var g = new Geometry();
        var rest = new List<Vector3>();
        var bones = new List<ushort>();
        var weights = new List<float>();
        var indices = new List<uint>();
        var corners = new List<Vector4>();
        var names = new List<string>();
        var boneSlot = new Dictionary<string, ushort>();
        var boneNames = new List<string>();
        int loaded = 0, reshaped = 0, failed = 0;
        var pictures = new List<CharacterTextures.Baked?>();
        var hairSources = new List<StrandGrowth.Source>();
        for (var pi = 0; pi < paths.Count; pi++)
        {
            var path = paths[pi];
            var baked = new Dictionary<int, CharacterTextures.Baked?>();
            CharacterModel model;
            try
            {
                var bytes = ReadModel(path);
                if (bytes == null) { failed++; continue; }
                model = CharacterModel.Parse(bytes);
            }
            catch (Exception e)
            {
                failed++;
                Plugin.Log.Warning($"Character model {path}: {e.Message}");
                continue;
            }
            for (var mi = 0; mi < model.Near.Count && mi < model.Meshes.Count; mi++)
                if (model.Meshes[mi].Material < model.Materials.Length && IsHair(model.Materials[model.Meshes[mi].Material])) g.WholeHair.Add(model.Near[mi]);
            foreach (var (from, n, material) in model.Draws)
                if (material < model.Materials.Length && IsHair(model.Materials[material])) g.HairDraws.Add((from, n));
            if (Reshape(model, RaceDeformer.RaceOf(path), targetRace, parentOf)) reshaped++;
            var map = new ushort[model.Bones.Length];
            for (var b = 0; b < map.Length; b++)
            {
                if (!boneSlot.TryGetValue(model.Bones[b], out var id))
                {
                    id = (ushort)boneNames.Count;
                    boneNames.Add(model.Bones[b]);
                    boneSlot[model.Bones[b]] = id;
                }
                map[b] = id;
            }
            for (var mi = 0; mi < model.Meshes.Count; mi++)
            {
                var mesh = model.Meshes[mi];
                if (mesh.Indices.Length < 3 || g.Meshes.Count >= MaxMeshes) continue;
                var baseVertex = (uint)rest.Count;
                for (var v = 0; v < mesh.Positions.Length; v++)
                {
                    rest.Add(mesh.Positions[v]);
                    float total = 0;
                    for (var k = 0; k < 8; k++) total += Math.Max(0, mesh.Weights[v * 8 + k]);
                    for (var k = 0; k < 8; k++)
                    {
                        var w = mesh.Weights[v * 8 + k];
                        var b = mesh.BoneIds[v * 8 + k];
                        weights.Add(w > 0 && total > 0 && b < map.Length ? w / total : 0);
                        bones.Add(b < map.Length ? map[b] : (ushort)0);
                    }
                }
                var start = (uint)indices.Count;
                var triangles = mesh.Indices.Length / 3 * 3;
                var material = mesh.Material < model.Materials.Length ? model.Materials[mesh.Material] : "";
                var hidden = IsHair(material) ? HiddenTriangles(model, mi, visible) : null;
                // A hidden triangle shrinks to a point: no ray meets it.
                for (var i = 0; i < triangles; i++) indices.Add(baseVertex + mesh.Indices[hidden?[i / 3] == true ? i / 3 * 3 : i]);
                if (!baked.TryGetValue(mesh.Material, out var picture))
                {
                    var source = mesh.Material < materials[pi].Length ? materials[pi][mesh.Material] : null;
                    baked[mesh.Material] = picture = source == null ? null : CharacterTextures.Bake(source);
                    names.Add($"{g.Meshes.Count}: {material} {source?.Shader} " + (picture == null ? "no picture, table " + (source?.Table != null) + " " + string.Join(" ", source?.Textures.Select(t => $"{t.Key:X8}={t.Value}") ?? Array.Empty<string>()) : $"{picture.Width}x{picture.Height} average {picture.Average:0.000}"));
                }
                pictures.Add(picture);
                AddCorners(mesh, triangles, picture?.Hair, corners);
                if (IsHair(material))
                    for (var v = 0; v < mesh.Positions.Length; v++) g.HairVertices.Add((int)baseVertex + v);
                if (IsHair(material))
                    hairSources.Add(new StrandGrowth.Source
                    {
                        Positions = mesh.Positions, Uvs = mesh.Uvs, Indices = mesh.Indices, Fuzz = IsTail(material) ? Enumerable.Repeat(true, mesh.Positions.Length).ToArray() : StrandGrowth.FuzzVertices(model, mesh), Hidden = hidden,
                        Picture = picture?.Hair, FirstIndex = start, MeshIndex = (uint)g.Meshes.Count,
                    });
                if (material.Contains("_top_")) g.TopMeshes.Add(g.Meshes.Count);
                if (IsTail(material)) g.FurMeshes.Add(g.Meshes.Count);
                g.Meshes.Add((start, (uint)triangles, IsHair(material)));
            }
            loaded++;
        }
        g.Rest = rest.ToArray();
        g.Bones = bones.ToArray();
        g.Weights = weights.ToArray();
        g.Indices = indices.ToArray();
        g.Corners = corners.ToArray();
        Plugin.Log.Information("Character materials: " + string.Join("; ", names));
        g.Textures = CharacterTextures.Pack(pictures);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        (g.StrandPoints, g.StrandSegments, var grown) = StrandGrowth.Grow(hairSources);
        (g.StrandGuides, g.StrandLinks) = StrandGrowth.Group(g.StrandPoints, StrandGrowth.RestPoints(hairSources, g.StrandPoints));
        Plugin.Log.Information($"Character hair: {grown}, {g.StrandGuides.Length} guides, in {clock.Elapsed.TotalSeconds:0.0} s.");
        g.BoneNames = boneNames.ToArray();
        g.Summary = $"{loaded} models ({reshaped} reshaped to race c{targetRace:D4}{(failed > 0 ? $", {failed} failed" : "")}), " +
                    $"{g.Meshes.Count} meshes, {g.Rest.Length:N0} vertices, {g.Indices.Length / 3:N0} triangles.";
        return g;
    }

    /// <summary>Hair and tails by the game's material names: mt_c0801h0115_hir_a, mt_c0801t0004_a.</summary>
    internal static bool IsHair(string material) =>
        material.Contains("_hir_") || IsTail(material);

    /// <summary>A tail is fur all over, also its root (which hangs on the hip, not on a tail bone).</summary>
    private static bool IsTail(string material) => System.Text.RegularExpressions.Regex.IsMatch(material, @"mt_c\d{4}t\d{4}");

    /// <summary>
    /// Per triangle corner: uv, and which way the hair painted there runs (<see cref="HairPicture"/>), as parts of the
    /// triangle's two edges, so it follows the pose without being skinned itself.
    /// </summary>
    private static void AddCorners(CharacterModel.Mesh mesh, int indexCount, HairPicture? hair, List<Vector4> corners)
    {
        Span<Vector2> uv = stackalloc Vector2[3];
        for (var i = 0; i < indexCount; i += 3)
        {
            for (var k = 0; k < 3; k++) uv[k] = mesh.Uvs[mesh.Indices[i + k]];
            Vector2 t1 = uv[1] - uv[0], t2 = uv[2] - uv[0], middle = (uv[0] + uv[1] + uv[2]) / 3;
            var det = t1.X * t2.Y - t2.X * t1.Y;
            var main = hair?.FlowAt(middle) ?? Vector2.Zero;
            for (var k = 0; k < 3; k++)
            {
                var part = Vector2.Zero;
                if (hair != null && MathF.Abs(det) > 1e-12f)
                {
                    var f = hair.FlowAt(Vector2.Lerp(uv[k], middle, 0.15f));     // a little inside: corners can lie off the hair
                    if (Vector2.Dot(f, main) < 0) f = -f;                        // the painting has no front or back end
                    part = new Vector2(f.X * t2.Y - t2.X * f.Y, t1.X * f.Y - f.X * t1.Y) / det;
                    Vector3 p0 = mesh.Positions[mesh.Indices[i]], e1 = mesh.Positions[mesh.Indices[i + 1]] - p0, e2 = mesh.Positions[mesh.Indices[i + 2]] - p0;
                    var length = (e1 * part.X + e2 * part.Y).Length();
                    part = length > 1e-9f ? part / length : Vector2.Zero;
                }
                corners.Add(new Vector4(uv[k], part.X, part.Y));
            }
        }
    }

    /// <summary>A resolved model path: a game path, or (with mods) "|prefix|C:\...\file.mdl".</summary>
    internal static byte[]? ReadModel(string path)
    {
        var p = path;
        if (p.StartsWith('|'))
        {
            var end = p.IndexOf('|', 1);
            if (end > 0) p = p[(end + 1)..];
        }
        if (Path.IsPathRooted(p)) return File.Exists(p) ? File.ReadAllBytes(p) : null;
        return Plugin.DataManager.GameData.GetFile(p)?.Data;
    }

    // ---------------------------------------------------------------- posing

    private static byte* HkPose(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel, int partial)
    {
        var ps = &skel->PartialSkeletons[partial];
        return (byte*)ps->HavokPoses[0];
    }

    private static byte* HkSkeleton(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel, int partial)
    {
        var pose = HkPose(skel, partial);
        return pose == null ? null : *(byte**)pose;
    }

    private static string BoneName(byte* bones, int index)
    {
        var p = (byte*)((nint)(*(byte**)(bones + index * 16)) & ~1); // hkStringPtr keeps a flag in bit 0
        if (p == null) return "";
        var len = 0;
        while (len < 128 && p[len] != 0) len++;
        return System.Text.Encoding.UTF8.GetString(p, len);
    }

    /// <summary>hkQsTransformf (translation 4, rotation xyzw 4, scale 4 floats) -> row-vector matrix S*R*T.</summary>
    internal static Matrix4x4 Qs(float* f) =>
        Matrix4x4.CreateScale(f[8], f[9], f[10]) *
        Matrix4x4.CreateFromQuaternion(new Quaternion(f[4], f[5], f[6], f[7])) *
        Matrix4x4.CreateTranslation(f[0], f[1], f[2]);

    private static Matrix4x4[] Chain(float* transforms, short* parents, int count)
    {
        var m = new Matrix4x4[count];
        for (var i = 0; i < count; i++)
        {
            var local = Qs(transforms + i * 12);
            m[i] = parents[i] < 0 || parents[i] >= i ? local : local * m[parents[i]];
        }
        return m;
    }

    /// <summary>How far the character moved since the last frame, metres.</summary>
    public float Speed { get; private set; }
    private Vector3 lastPlace;

    /// <summary>The pose as the game drew it: see <see cref="SnapshotPose"/>.</summary>
    private sealed class PoseSnapshot
    {
        public int Moment;
        public double Time;                                             // when the game worked it out, seconds
        public nint Key;
        public Matrix4x4 World;
        public Matrix4x4[]?[] Partials = Array.Empty<Matrix4x4[]?>();   // model-space pose per bone
    }
    private double updateStarted, poseTime;
    private readonly PoseSnapshot?[] poses = new PoseSnapshot?[8];      // by moment (RenderInfo.LatestMoment)

    /// <summary>
    /// Game thread, at the start of each update, next to <see cref="RenderInfo.SnapshotCamera"/>. The render thread draws
    /// the frame the last update produced while the game already works on the next one: read live, the pose was one frame
    /// ahead of the drawn body (centimetres while walking: light started inside the face and chest, which went black).
    /// </summary>
    public void SnapshotPose()
    {
        // What we save now was worked out by the last update, for the moment that one started.
        var worked = updateStarted;
        updateStarted = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        var chara = LocalCharacter();
        var skel = chara == null ? null : chara->Skeleton;
        if (skel == null || skel->PartialSkeletonCount == 0) { Keep(null); return; }
        var partials = skel->PartialSkeletonCount;
        var s = new PoseSnapshot { Time = worked, Key = SkeletonKey(skel), World = WorldOf(skel), Partials = new Matrix4x4[]?[partials] };
        for (var p = 0; p < partials; p++) s.Partials[p] = ModelPose(skel, p);
        Keep(s);
    }

    private void Keep(PoseSnapshot? s)
    {
        var moment = RenderInfo.LatestMoment;
        if (s != null) s.Moment = moment;
        if (moment >= 0) System.Threading.Volatile.Write(ref poses[moment % poses.Length], s);
    }

    internal static nint SkeletonKey(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel)
    {
        nint key = skel->PartialSkeletonCount;
        for (var p = 0; p < skel->PartialSkeletonCount; p++) key = key * 31 + (nint)HkSkeleton(skel, p);
        return key;
    }

    internal static Matrix4x4 WorldOf(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel)
    {
        var t = skel->Transform;
        return Matrix4x4.CreateScale((Vector3)t.Scale) * Matrix4x4.CreateFromQuaternion((Quaternion)t.Rotation) *
               Matrix4x4.CreateTranslation((Vector3)t.Position);
    }

    /// <summary>One partial's model-space pose: the pose's model array when in sync, else the chained local pose.</summary>
    internal static Matrix4x4[]? ModelPose(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel, int p)
    {
        var pose = HkPose(skel, p);
        var hk = pose == null ? null : *(byte**)pose;
        if (hk == null) return null;
        var count = *(int*)(hk + 32);
        if (pose[56] != 0 && *(int*)(pose + 32) == count)
        {
            var model = *(float**)(pose + 24);
            var m = new Matrix4x4[count];
            for (var b = 0; b < count; b++) m[b] = Qs(model + b * 12);
            return m;
        }
        return *(int*)(pose + 16) == count ? Chain(*(float**)(pose + 8), *(short**)(hk + 24), count) : null;
    }

    /// <summary>One partial's model-space pose where the game keeps it (12 floats per bone, see <see cref="Qs"/>); null if it isn't up to date.</summary>
    internal static float* PoseInPlace(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel, int p)
    {
        var pose = HkPose(skel, p);
        var hk = pose == null ? null : *(byte**)pose;
        return hk != null && pose[56] != 0 && *(int*)(pose + 32) == *(int*)(hk + 32) ? *(float**)(pose + 24) : null;
    }

    /// <summary>Every bone of a skeleton by name, and the partials' rest poses (model space).</summary>
    internal static Dictionary<string, (int P, int B)> RestPose(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel, out Matrix4x4[]?[] rest)
    {
        var where = new Dictionary<string, (int P, int B)>();
        rest = new Matrix4x4[]?[skel->PartialSkeletonCount];
        for (var p = 0; p < rest.Length; p++)
        {
            var hk = HkSkeleton(skel, p);
            if (hk == null) continue;
            var count = *(int*)(hk + 32);
            var bones = *(byte**)(hk + 40);
            for (var b = 0; b < count; b++) where.TryAdd(BoneName(bones, b), (p, b));
            if (*(int*)(hk + 64) == count) rest[p] = Chain(*(float**)(hk + 56), *(short**)(hk + 24), count);
        }
        return where;
    }

    /// <summary>Skin matrices for this frame. Re-maps bone names to the skeleton when it changes.</summary>
    private bool PoseBones(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel, Geometry g)
    {
        var partials = skel->PartialSkeletonCount;
        var key = SkeletonKey(skel);
        if (key != skeletonKey || bonePartial.Length != g.BoneNames.Length)
        {
            skeletonKey = key;
            var where = RestPose(skel, out var rest);
            bonePartial = new int[g.BoneNames.Length];
            boneIndex = new int[g.BoneNames.Length];
            invRest = new Matrix4x4[g.BoneNames.Length];
            skin = new Matrix4x4[g.BoneNames.Length];
            for (var i = 0; i < g.BoneNames.Length; i++)
            {
                bonePartial[i] = -1;
                if (!where.TryGetValue(g.BoneNames[i], out var at) || rest[at.P] is not { } r) continue;
                if (!Matrix4x4.Invert(r[at.B], out invRest[i])) continue;
                bonePartial[i] = at.P;
                boneIndex[i] = at.B;
            }
        }

        // The pose the game drew (snapshot), or the live one if that is off or doesn't fit this skeleton.
        var moment = RenderInfo.DrawnMoment >= 0 ? RenderInfo.DrawnMoment : RenderInfo.LatestMoment;
        var snap = RenderInfo.UseCameraSnapshot && moment >= 0 ? System.Threading.Volatile.Read(ref this.poses[moment % this.poses.Length]) : null;
        // Not saved yet (this very instant)? Then the live pose is still the right one.
        if (snap != null && (snap.Moment != moment || snap.Key != key || snap.Partials.Length != partials)) snap = null;
        var world = snap?.World ?? WorldOf(skel);
        poseTime = snap?.Time ?? updateStarted;
        var poses = snap?.Partials;
        if (poses == null)
        {
            poses = new Matrix4x4[]?[partials];
            for (var p = 0; p < partials; p++) poses[p] = ModelPose(skel, p);
        }
        Speed = Vector3.Distance(world.Translation, lastPlace);          // per frame
        lastPlace = world.Translation;
        for (var i = 0; i < skin.Length; i++)
        {
            var p = bonePartial[i];
            skin[i] = p >= 0 && poses[p] is { } m && boneIndex[i] < m.Length ? invRest[i] * m[boneIndex[i]] * world : world;
        }
        return true;
    }

    private void SkinInto(Geometry g, Vector3* dst)
    {
        var rest = g.Rest;
        Parallel.For(0, (rest.Length + 1023) / 1024, chunk =>
        {
            var end = Math.Min(rest.Length, (chunk + 1) * 1024);
            for (var v = chunk * 1024; v < end; v++)
            {
                dst[v] = Skinned(g, v);
            }
        });
    }

    // ---- what hair bumps into: capsules between bones, sizes for a body whose head bone is 1.42 m up
    private static readonly (string A, string B, float Radius, Vector3 OffA, Vector3 OffB)[] BodyParts =
    {
        ("j_kao", "j_kao", 0.088f, new(0, 0.085f, 0.012f), new(0, 0.05f, 0.005f)),       // head; first: also HeadCentre
        ("j_kubi", "j_kao", 0.045f, default, default),
        ("j_sebo_c", "j_sebo_b", 0.095f, new(0, 0.04f, 0), default),
        ("j_ude_a_l", "j_ude_a_r", 0.055f, default, default),
        ("j_ude_a_l", "j_ude_b_l", 0.045f, default, default),
        ("j_ude_a_r", "j_ude_b_r", 0.045f, default, default),
    };
    private readonly (Vector4 A, Vector4 B)[] body = new (Vector4, Vector4)[BodyParts.Length];
    /// <summary>Middle of the skull (xyz) and the body's size next to the 1.42 m one (w = 0: unknown); up from there.</summary>
    public Vector4 HeadCentre { get; private set; }
    public Vector3 HeadUp { get; private set; } = Vector3.UnitY;
    private Quaternion headTurn = Quaternion.Identity;

    private ReadOnlySpan<(Vector4 A, Vector4 B)> Body(Geometry g)
    {
        HeadCentre = default;
        var head = Array.IndexOf(g.BoneNames, "j_kao");
        if (head < 0 || bonePartial[head] < 0 || !Matrix4x4.Invert(invRest[head], out var headRest)) return default;
        var size = headRest.Translation.Y / 1.42f;
        var n = 0;
        foreach (var (a, b, radius, offA, offB) in BodyParts)
            if (Posed(g, a, offA * size, out var p) && Posed(g, b, offB * size, out var q))
                body[n++] = (new Vector4(p, radius * size), new Vector4(q, 0));
        if (n > 0) HeadCentre = new Vector4(body[0].A.X, body[0].A.Y, body[0].A.Z, size);
        if (Matrix4x4.Decompose(skin[head], out _, out var turned, out _)) headTurn = turned;
        HeadUp = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, skin[head]));
        return body.AsSpan(0, n);
    }

    private bool Posed(Geometry g, string bone, Vector3 off, out Vector3 at)
    {
        at = default;
        var i = Array.IndexOf(g.BoneNames, bone);
        if (i < 0 || bonePartial[i] < 0 || !Matrix4x4.Invert(invRest[i], out var rest)) return false;
        at = Vector3.Transform(rest.Translation + off, skin[i]);
        return true;
    }

    private Vector3 Skinned(Geometry g, int v)
    {
        var p = g.Rest[v];
        var acc = Vector3.Zero;
        var any = false;
        for (var k = 0; k < 8; k++)
        {
            var w = g.Weights[v * 8 + k];
            if (w <= 0) continue;
            acc += Vector3.Transform(p, skin[g.Bones[v * 8 + k]]) * w;
            any = true;
        }
        return any ? acc : Vector3.Transform(p, skin.Length > 0 ? skin[0] : Matrix4x4.Identity);
    }

    // ---------------------------------------------------------------- GPU buffers

    private void Swap(Geometry g)
    {
        var b = bridge!;
        b.WaitIdle();
        ReleaseGeometryBuffers();
        geometry = g;
        skeletonKey = 0;
        resetAlbedo = true;
        positionsAddress = lastPositionsAddress = 0;
        if (g.Rest.Length == 0 || g.Meshes.Count == 0) { Status = "The character has no readable models."; return; }

        indexBuf = UploadBuffer(g.Indices.AsSpan());
        var starts = new uint[g.Meshes.Count];
        for (var i = 0; i < starts.Length; i++) starts[i] = g.Meshes[i].Start | (g.Meshes[i].Hair ? HairFlag : 0) | (g.FurMeshes.Contains(i) ? FurFlag : 0) | (g.TopMeshes.Contains(i) ? TopFlag : 0);
        geomBuf = UploadBuffer(starts.AsSpan());
        cornerBuf = UploadBuffer(g.Corners.AsSpan());
        textureUpload = UploadBuffer(g.Textures.AsSpan());
        textureBuf = b.CreateBuffer((ulong)g.Textures.Length, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST);
        texturesCopied = false;
        strands.Upload(g.StrandPoints, g.StrandSegments, g.StrandGuides, g.StrandLinks);
        var ringSize = (ulong)g.Rest.Length * 12 * Slots;
        posRing = b.CreateBuffer(ringSize, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mapped;
        if (posRing->Map(0, null, &mapped).FAILED) throw new InvalidOperationException("Map(character positions) failed");
        posMapped = (byte*)mapped;
        Array.Fill(slotFence, 0UL);

        blasGeoms = new D3D12_RAYTRACING_GEOMETRY_DESC[g.Meshes.Count];
        var indexVa = indexBuf->GetGPUVirtualAddress();
        for (var i = 0; i < blasGeoms.Length; i++)
        {
            var d = new D3D12_RAYTRACING_GEOMETRY_DESC
            {
                Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES,
                Flags = g.Meshes[i].Hair ? D3D12_RAYTRACING_GEOMETRY_FLAG_NONE : D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE,
            };
            d.Triangles.VertexBuffer.StartAddress = posRing->GetGPUVirtualAddress();
            d.Triangles.VertexBuffer.StrideInBytes = 12;
            d.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
            d.Triangles.VertexCount = (uint)g.Rest.Length;
            d.Triangles.IndexBuffer = indexVa + g.Meshes[i].Start * 4UL;
            d.Triangles.IndexFormat = DXGI_FORMAT_R32_UINT;
            d.Triangles.IndexCount = g.Meshes[i].Count;
            blasGeoms[i] = d;
        }
        fixed (D3D12_RAYTRACING_GEOMETRY_DESC* pd = blasGeoms)
        {
            var inputs = BlasInputs(pd, blasGeoms.Length);
            D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info;
            b.Device->GetRaytracingAccelerationStructurePrebuildInfo(&inputs, &info);
            blas = b.CreateBuffer(info.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
                D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE);
            scratch = b.CreateBuffer(Math.Max(info.ScratchDataSizeInBytes, 256), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
                D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        }
        Plugin.Log.Information("Character: " + g.Summary);
    }

    private static D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS BlasInputs(D3D12_RAYTRACING_GEOMETRY_DESC* geometries, int count)
    {
        var inputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL,
            Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_BUILD,
            NumDescs = (uint)count,
            DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY,
        };
        inputs.pGeometryDescs = geometries;
        return inputs;
    }

    private ID3D12Resource* UploadBuffer<T>(ReadOnlySpan<T> data) where T : unmanaged
    {
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(data);
        var buf = bridge!.CreateBuffer((ulong)Math.Max(bytes.Length, 16), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mapped;
        if (buf->Map(0, null, &mapped).FAILED) throw new InvalidOperationException("Map failed");
        bytes.CopyTo(new Span<byte>(mapped, bytes.Length));
        buf->Unmap(0, null);
        return buf;
    }

    private void ReleaseGeometryBuffers()
    {
        D3DUtil.Release(ref indexBuf);
        D3DUtil.Release(ref geomBuf);
        D3DUtil.Release(ref cornerBuf);
        D3DUtil.Release(ref textureBuf);
        D3DUtil.Release(ref textureUpload);
        strands.ReleaseGeometry();
        D3DUtil.Release(ref posRing); // releasing also unmaps
        posMapped = null;
        D3DUtil.Release(ref blas);
        D3DUtil.Release(ref scratch);
        blasGeoms = Array.Empty<D3D12_RAYTRACING_GEOMETRY_DESC>();
    }

    public void Dispose()
    {
        bridge?.WaitIdle();
        ReleaseGeometryBuffers();
        D3DUtil.Release(ref dummy);
        D3DUtil.Release(ref albedo);
        strands.Dispose();
    }
}
