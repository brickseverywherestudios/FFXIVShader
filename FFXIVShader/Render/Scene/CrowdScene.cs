using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D12_HEAP_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_GEOMETRY_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_STATES;
using static TerraFX.Interop.Windows.Windows;
using ObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;
using GameControl = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using Skeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;

namespace FFXIVShader.Render;

/// <summary>
/// Everyone but the player in the ray-traced scene: other players, NPCs, monsters, mounts, minions, and the weapons of all
/// (the player's too). The player has <see cref="CharacterScene"/>, with real hair and full textures.
///  - Game thread, every update (<see cref="Update"/>): the nearest bodies, and how their bones lie, kept per moment like the
///    player's pose. Only this thread follows the game's pointers.
///  - Worker: models and small pictures of their materials.
///  - Render thread (<see cref="Record"/>): Shaders/CrowdPose.hlsl bends the bodies, then their BLASes are adjusted.
/// All bodies share a few big buffers (t33..t37 in RtCommon.hlsli); <see cref="Ranges"/> hands out pieces of them.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class CrowdScene : IDisposable
{
    public const uint InstanceFlag = 0x200000, InstanceMask = 0x10;
    public const int MaxBodies = 64;
    private const float MaxDistance = 45;                                 // metres from the camera
    private const int MaxVertices = 700_000, MaxIndices = 3_000_000, MaxMeshes = 2048, MaxTexels = 12_000_000, MaxBones = 12_000;
    private const int PictureSize = 128, Moments = 8, RebuildEvery = 40;

    public string Status { get; private set; } = "";
    public int Shown { get; private set; }

    // ---------------------------------------------------------------- data

    [StructLayout(LayoutKind.Sequential)]
    private struct RestVertex { public Vector3 P; public uint B0, B1, B2, B3, W0, W1; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MeshGpu { public uint IndexStart, VertexFirst, TexAt, TexSize, Flags, Pad; }   // Flags: flat colour (24 bit) | hair << 31

    [StructLayout(LayoutKind.Sequential)]
    private struct BoneRow { public Vector4 X, Y, Z; }

    /// <summary>A body as loaded: what the graphics card gets.</summary>
    private sealed class Data
    {
        public RestVertex[] Rest = Array.Empty<RestVertex>();
        public Vector2[] Uvs = Array.Empty<Vector2>();
        public uint[] Indices = Array.Empty<uint>();
        public List<(uint Start, uint Count, bool Hair, CharacterTextures.Baked? Picture, Vector3 Colour)> Meshes = new();
        public string[] Bones = Array.Empty<string>();
    }

    /// <summary>What a load needs, read on the game thread.</summary>
    private sealed class Request
    {
        public List<(string Path, uint Parts, CharacterTextures.Source?[] Materials)> Models = new();
        public List<(CharacterTextures.Source Source, nint Texture)> Tables = new();   // dye tables still on the graphics card (we hold a reference)
        public nint[] Copies = Array.Empty<nint>();
        public int CopiedAt = -1;
        public ushort Race;
        public Dictionary<string, string> Parents = new();
    }

    private sealed class Frame { public int Moment = -1; public Data? Data; public BoneRow[] Bones = Array.Empty<BoneRow>(); }

    private sealed class Body
    {
        // Game thread.
        public long Look;
        public int Seen, NextLook;
        public float Distance;
        public CharacterBase* Live;
        public nint SkeletonKey;
        public Data? MappedFor;
        public (int Partial, int Bone)[] Where = Array.Empty<(int, int)>();
        public Matrix4x4[] InvRest = Array.Empty<Matrix4x4>();
        // Between the threads.
        public volatile Request? Wanted;
        public volatile Data? Loaded;                                      // ready for the graphics card
        public volatile Data? Active;                                      // on the graphics card
        public volatile bool Busy;
        public readonly Frame[] Frames = NewFrames();
        private static Frame[] NewFrames() { var f = new Frame[Moments]; for (var i = 0; i < f.Length; i++) f[i] = new Frame(); return f; }
        // Render thread.
        public Gpu? Gpu;
    }

    private sealed class Gpu
    {
        public int Vertex, Vertices, Index, Indices, Mesh, Meshes, Texel, Texels;
        public nint Blas, Scratch;
        public D3D12_RAYTRACING_GEOMETRY_DESC[] Geometry = Array.Empty<D3D12_RAYTRACING_GEOMETRY_DESC>();
        public bool Built;
    }

    /// <summary>Hands out pieces of a buffer.</summary>
    private sealed class Ranges
    {
        private readonly int size;
        private readonly SortedList<int, int> used = new();
        public Ranges(int size) => this.size = size;
        public int Take(int count)
        {
            if (count == 0) return 0;
            var at = 0;
            foreach (var (start, n) in used) { if (start - at >= count) break; at = start + n; }
            if (at + count > size) return -1;
            used.Add(at, count);
            return at;
        }
        public void Free(int at, int count) { if (count > 0 && at >= 0) used.Remove(at); }
    }

    // ---------------------------------------------------------------- game thread

    private readonly Dictionary<nint, Body> bodies = new();
    private volatile Body[] current = Array.Empty<Body>();
    private int updates;
    public volatile bool Wanted = true;

    /// <summary>Game thread, at the start of each update, right after CharacterScene.SnapshotPose (same moments).</summary>
    public void Update()
    {
        if (!Wanted || broken) { current = Array.Empty<Body>(); return; }
        try { Look(); }
        catch (Exception e)
        {
            broken = true;
            current = Array.Empty<Body>();
            Status = "Other characters stopped: " + e.Message;
            Plugin.Log.Error(e, "Crowd");
        }
    }

    private void Look()
    {
        updates++;
        var near = new List<Body>();
        var manager = GameObjectManager.Instance();
        var cam = RenderInfo.GetRenderCamera();
        if (manager == null || cam == null) return;
        var view = (Matrix4x4)cam->ViewMatrix;
        view.M14 = 0; view.M24 = 0; view.M34 = 0; view.M44 = 1;
        if (!Matrix4x4.Invert(view, out var inverse)) return;
        var eye = inverse.Translation;
        var control = GameControl.Instance();
        var player = control == null || control->LocalPlayer == null ? null : ((GameObject*)control->LocalPlayer)->DrawObject;
        foreach (var pointer in manager->Objects.IndexSorted)
        {
            var o = pointer.Value;
            if (o == null || o->DrawObject == null) continue;
            Consider((SceneObject*)o->DrawObject, o->DrawObject == player, eye, near, 0);
        }
        near.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        if (near.Count > MaxBodies) near.RemoveRange(MaxBodies, near.Count - MaxBodies);
        foreach (var b in near) Watch(b);
        var moment = RenderInfo.LatestMoment;
        // Only reading, and the game thread waits here: its objects can't go away meanwhile.
        if (moment >= 0) Parallel.ForEach(near, b => Pose(b, moment));
        foreach (var b in bodies.Values) b.Live = null;
        if (updates % 120 == 0)
        {
            var gone = new List<nint>();
            foreach (var (key, b) in bodies) if (updates - b.Seen > 120 && !b.Busy) gone.Add(key);
            foreach (var key in gone) bodies.Remove(key);
        }
        current = near.ToArray();
    }

    /// <summary>A body and what hangs on it (weapons are children of who holds them).</summary>
    private void Consider(SceneObject* o, bool skip, Vector3 eye, List<Body> near, int depth)
    {
        if (o->GetObjectType() != ObjectType.CharacterBase || !((DrawObject*)o)->IsVisible) return;
        var chara = (CharacterBase*)o;
        if (!skip && chara->Skeleton != null && chara->Skeleton->PartialSkeletonCount > 0 && chara->Models != null)
        {
            var distance = Vector3.Distance((Vector3)chara->Skeleton->Transform.Position, eye);
            if (distance < MaxDistance)
            {
                if (!bodies.TryGetValue((nint)o, out var b)) bodies[(nint)o] = b = new Body();
                if (b.Seen != updates) near.Add(b);
                b.Seen = updates;
                b.Distance = distance;
                b.Live = chara;
            }
        }
        if (depth >= 2) return;
        var first = o->ChildObject;
        var c = first;
        for (var guard = 0; c != null && guard < 32; guard++)
        {
            Consider(c, false, eye, near, depth + 1);
            c = c->NextSiblingObject;
            if (c == first) break;
        }
    }

    /// <summary>Asks for a load when the body is new or looks different.</summary>
    private void Watch(Body b)
    {
        if (b.Busy || updates < b.NextLook) return;
        b.NextLook = updates + 20;
        var chara = b.Live;
        var look = CharacterTextures.Fingerprint(chara);
        for (var s = 0; s < chara->SlotCount; s++)
        {
            var m = chara->Models[s];
            if (m != null) look = look * 1000003 + (nint)m->ModelResourceHandle * 31 + m->EnabledAttributeIndexMask;
        }
        if (look == b.Look) return;
        if (b.Look != 0) b.NextLook = updates + 200;                       // some gear changes its colours all the time
        var r = new Request();
        ushort body = 0;
        for (var s = 0; s < chara->SlotCount; s++)
        {
            var m = chara->Models[s];
            if (m == null || m->ModelResourceHandle == null) continue;
            var path = m->ModelResourceHandle->ResourceHandle.FileName.ToString();
            r.Models.Add((path, m->EnabledAttributeIndexMask, CharacterTextures.Collect(chara, s, r.Tables)));
            if (path.Contains("/obj/face/")) r.Race = RaceDeformer.RaceOf(path);
            else if (path.Contains("/obj/body/")) body = RaceDeformer.RaceOf(path);
        }
        if (r.Models.Count == 0) return;
        b.Look = look;
        if (r.Race == 0) r.Race = body;
        if (r.Race != 0) r.Parents = CharacterScene.SkeletonParents(chara->Skeleton);
        b.Busy = true;
        b.Wanted = r;
    }

    private static void Pose(Body b, int moment)
    {
        if (b.Active is not { } data) return;
        var skeleton = b.Live->Skeleton;
        var key = CharacterScene.SkeletonKey(skeleton);
        if (key != b.SkeletonKey || b.MappedFor != data) { Map(b, skeleton, data); b.SkeletonKey = key; b.MappedFor = data; }
        var world = CharacterScene.WorldOf(skeleton);
        int partials = skeleton->PartialSkeletonCount;
        var direct = new nint[partials];
        var other = new Matrix4x4[]?[partials];
        for (var p = 0; p < partials; p++)
        {
            direct[p] = (nint)CharacterScene.PoseInPlace(skeleton, p);
            if (direct[p] == 0) other[p] = CharacterScene.ModelPose(skeleton, p);
        }
        var frame = b.Frames[moment % Moments];
        Volatile.Write(ref frame.Moment, -1);
        if (frame.Bones.Length != b.Where.Length) frame.Bones = new BoneRow[b.Where.Length];
        for (var i = 0; i < b.Where.Length; i++)
        {
            var (p, bone) = b.Where[i];
            Matrix4x4 m;
            if (p >= 0 && direct[p] != 0) m = b.InvRest[i] * CharacterScene.Qs((float*)direct[p] + bone * 12) * world;
            else if (p >= 0 && other[p] is { } pose && bone < pose.Length) m = b.InvRest[i] * pose[bone] * world;
            else m = world;
            frame.Bones[i] = new BoneRow { X = new(m.M11, m.M21, m.M31, m.M41), Y = new(m.M12, m.M22, m.M32, m.M42), Z = new(m.M13, m.M23, m.M33, m.M43) };
        }
        frame.Data = data;
        Volatile.Write(ref frame.Moment, moment);
    }

    /// <summary>Where each of the models' bones is in the skeleton.</summary>
    private static void Map(Body b, Skeleton* skeleton, Data data)
    {
        var where = CharacterScene.RestPose(skeleton, out var rest);
        b.Where = new (int, int)[data.Bones.Length];
        b.InvRest = new Matrix4x4[data.Bones.Length];
        for (var i = 0; i < data.Bones.Length; i++)
        {
            b.Where[i] = (-1, 0);
            if (where.TryGetValue(data.Bones[i], out var at) && rest[at.P] is { } r && Matrix4x4.Invert(r[at.B], out b.InvRest[i])) b.Where[i] = at;
        }
    }

    // ---------------------------------------------------------------- worker

    private static Data Load(Request r)
    {
        var data = new Data();
        var rest = new List<RestVertex>();
        var uvs = new List<Vector2>();
        var indices = new List<uint>();
        var slots = new Dictionary<string, ushort>();
        var names = new List<string>();
        foreach (var (path, parts, materials) in r.Models)
        {
            CharacterModel model;
            try
            {
                var bytes = CharacterScene.ReadModel(path);
                if (bytes == null) continue;
                model = CharacterModel.Parse(bytes);
            }
            catch (Exception e) { Plugin.Log.Debug($"Crowd model {path}: {e.Message}"); continue; }
            CharacterScene.Reshape(model, RaceDeformer.RaceOf(path), r.Race, r.Parents);
            var map = new ushort[model.Bones.Length];
            for (var b = 0; b < map.Length; b++)
            {
                if (!slots.TryGetValue(model.Bones[b], out var id)) { slots[model.Bones[b]] = id = (ushort)names.Count; names.Add(model.Bones[b]); }
                map[b] = id;
            }
            var baked = new Dictionary<int, CharacterTextures.Baked?>();
            for (var mi = 0; mi < model.Meshes.Count; mi++)
            {
                var mesh = model.Meshes[mi];
                var source = mesh.Material < materials.Length ? materials[mesh.Material] : null;
                var shader = source?.Shader ?? "";
                if (shader is "charactertattoo.shpk" or "characterocclusion.shpk") continue;                              // thin overlays on the face
                var start = (uint)indices.Count;
                foreach (var (from, count, needs) in model.Parts[mi])
                    if ((needs & parts) == needs)
                        for (var i = from; i < from + count / 3 * 3 && i < mesh.Indices.Length; i++) indices.Add((uint)rest.Count + mesh.Indices[i]);
                var made = (uint)indices.Count - start;
                if (made < 3) continue;
                for (var v = 0; v < mesh.Positions.Length; v++) { rest.Add(Vertex(mesh, v, map)); uvs.Add(mesh.Uvs[v]); }
                if (!baked.TryGetValue(mesh.Material, out var picture)) baked[mesh.Material] = picture = source == null ? null : CharacterTextures.Bake(source, PictureSize);
                var name = mesh.Material < model.Materials.Length ? model.Materials[mesh.Material] : "";
                data.Meshes.Add((start, made, shader == "hair.shpk" || CharacterScene.IsHair(name), picture, shader == "iris.shpk" ? new Vector3(0.08f) : new Vector3(0.22f)));
            }
        }
        if (names.Count == 0) names.Add("");
        data.Rest = rest.ToArray();
        data.Uvs = uvs.ToArray();
        data.Indices = indices.ToArray();
        data.Bones = names.ToArray();
        return data;
    }

    private static RestVertex Vertex(CharacterModel.Mesh mesh, int v, ushort[] map)
    {
        Span<uint> bone = stackalloc uint[8], weight = stackalloc uint[8];
        float total = 0;
        for (var k = 0; k < 8; k++) total += Math.Max(0, mesh.Weights[v * 8 + k]);
        for (var k = 0; k < 8; k++)
        {
            var b = mesh.BoneIds[v * 8 + k];
            if (total <= 0 || b >= map.Length) continue;
            bone[k] = map[b];
            weight[k] = (uint)(Math.Max(0, mesh.Weights[v * 8 + k]) / total * 255 + 0.5f);
        }
        return new RestVertex
        {
            P = mesh.Positions[v], B0 = bone[0] | bone[1] << 16, B1 = bone[2] | bone[3] << 16, B2 = bone[4] | bone[5] << 16, B3 = bone[6] | bone[7] << 16,
            W0 = weight[0] | weight[1] << 8 | weight[2] << 16 | weight[3] << 24, W1 = weight[4] | weight[5] << 8 | weight[6] << 16 | weight[7] << 24,
        };
    }

    // ---------------------------------------------------------------- render thread

    private Dx12Bridge? bridge;
    private ID3D12RootSignature* rootSignature;
    private ID3D12PipelineState* pipeline;
    private ID3D12Resource* restBuf, uvBuf, indexBuf, meshBuf, texBuf, positionBuf, boneRing, dummy;
    private BoneRow* boneMapped;
    private readonly Ranges vertices = new(MaxVertices), indexRanges = new(MaxIndices), meshRanges = new(MaxMeshes), texels = new(MaxTexels);
    private readonly HashSet<Body> placed = new();
    private readonly List<(nint Resource, ulong Fence)> retired = new();
    private int frameNumber;
    private volatile bool broken;
    private bool positionsReadable;

    /// <summary>For t33..t37: meshes, indices, positions, uvs, pictures. Valid even without anyone.</summary>
    public void GetAddresses(Span<ulong> a)
    {
        a.Fill(dummy->GetGPUVirtualAddress());
        if (meshBuf == null) return;
        a[0] = meshBuf->GetGPUVirtualAddress();
        a[1] = indexBuf->GetGPUVirtualAddress();
        a[2] = positionBuf->GetGPUVirtualAddress();
        a[3] = uvBuf->GetGPUVirtualAddress();
        a[4] = texBuf->GetGPUVirtualAddress();
    }

    public void Init(Dx12Bridge b)
    {
        bridge = b;
        dummy = b.CreateBuffer(256, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
    }

    private void Create()
    {
        var b = bridge!;
        var bytes = RtScene.LoadShader("CrowdPose.cso");
        fixed (byte* p = bytes)
        {
            ID3D12RootSignature* rs;
            Check(b.Device->CreateRootSignature(0, p, (nuint)bytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rs), "root signature (crowd)");
            rootSignature = rs;
            var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = rs, CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = p, BytecodeLength = (nuint)bytes.Length } };
            ID3D12PipelineState* pso;
            Check(b.Device->CreateComputePipelineState(&desc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "pipeline (crowd)");
            pipeline = pso;
        }
        restBuf = Fast((long)MaxVertices * sizeof(RestVertex), false);
        uvBuf = Fast(MaxVertices * 8L, false);
        indexBuf = Fast(MaxIndices * 4L, false);
        texBuf = Fast(MaxTexels * 4L, false);
        positionBuf = Fast(MaxVertices * 12L, true);
        boneRing = b.CreateBuffer((ulong)(MaxBones * sizeof(BoneRow) * Dx12Bridge.SlotCount), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* m;
        Check(boneRing->Map(0, null, &m), "Map (crowd bones)");
        boneMapped = (BoneRow*)m;
        meshBuf = Fast((long)MaxMeshes * sizeof(MeshGpu), false);
    }

    private ID3D12Resource* Fast(long size, bool writes) => bridge!.CreateBuffer((ulong)size, D3D12_HEAP_TYPE_DEFAULT,
        writes ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE,
        writes ? D3D12_RESOURCE_STATE_UNORDERED_ACCESS : D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);

    /// <summary>Pose everyone near and bring their BLASes up to date. Writes their TLAS entries; returns how many.</summary>
    public int Record(ID3D12GraphicsCommandList4* list, D3D12_RAYTRACING_INSTANCE_DESC[] into)
    {
        Shown = 0;
        if (broken || bridge == null) return 0;
        try { return RecordAll(list, into); }
        catch (Exception e)
        {
            broken = true;
            Status = "Other characters stopped: " + e.Message;
            Plugin.Log.Error(e, "Crowd");
            return 0;
        }
    }

    private int RecordAll(ID3D12GraphicsCommandList4* list, D3D12_RAYTRACING_INSTANCE_DESC[] into)
    {
        frameNumber++;
        if (meshBuf == null) Create();
        for (var i = retired.Count - 1; i >= 0; i--)
            if (bridge!.IsDone(retired[i].Fence)) { ((ID3D12Resource*)retired[i].Resource)->Release(); retired.RemoveAt(i); }

        var now = current;
        var keep = new HashSet<Body>(now);
        foreach (var gone in new List<Body>(placed))
            if (!keep.Contains(gone)) { Free(gone); gone.Active = null; gone.Look = 0; gone.NextLook = 0; placed.Remove(gone); }
        var uploads = 0;
        foreach (var b in now)
        {
            if (b.Wanted is { } r) Prepare(b, r);
            if (uploads < 2 && b.Loaded is { } data) { b.Loaded = null; Place(list, b, data); uploads++; }
        }

        // Bend.
        var moment = RenderInfo.DrawnMoment >= 0 ? RenderInfo.DrawnMoment : RenderInfo.LatestMoment;
        var show = new List<Body>();
        var bones = 0;
        var slot = bridge!.CurrentSlot;
        var constants = stackalloc uint[4];
        if (moment >= 0)
            foreach (var b in now)
            {
                if (b.Gpu is not { } g || show.Count >= into.Length) continue;
                var frame = b.Frames[moment % Moments];
                if (Volatile.Read(ref frame.Moment) != moment || frame.Data != b.Active || bones + frame.Bones.Length > MaxBones) continue;
                if (show.Count == 0)
                {
                    if (positionsReadable) Transition(list, positionBuf, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
                    list->SetComputeRootSignature(rootSignature);
                    list->SetPipelineState(pipeline);
                    list->SetComputeRootShaderResourceView(1, restBuf->GetGPUVirtualAddress());
                    list->SetComputeRootShaderResourceView(2, boneRing->GetGPUVirtualAddress() + (ulong)((long)slot * MaxBones * sizeof(BoneRow)));
                    list->SetComputeRootUnorderedAccessView(3, positionBuf->GetGPUVirtualAddress());
                }
                frame.Bones.AsSpan().CopyTo(new Span<BoneRow>(boneMapped + slot * MaxBones + bones, frame.Bones.Length));
                constants[0] = (uint)g.Vertex; constants[1] = (uint)g.Vertices; constants[2] = (uint)bones; constants[3] = 0;
                list->SetComputeRoot32BitConstants(0, 4, constants, 0);
                list->Dispatch((uint)(g.Vertices + 63) / 64, 1, 1);
                bones += frame.Bones.Length;
                show.Add(b);
            }
        Shown = show.Count;
        Status = $"{Shown} others in the scene, {now.Length} near.";
        if (show.Count == 0) return 0;
        Transition(list, positionBuf, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        positionsReadable = true;

        // Their BLASes, side by side: each has its own scratch.
        for (var i = 0; i < show.Count; i++)
        {
            var g = show[i].Gpu!;
            var adjust = g.Built && (frameNumber + g.Mesh) % RebuildEvery != 0;
            fixed (D3D12_RAYTRACING_GEOMETRY_DESC* geometry = g.Geometry)
            {
                var build = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
                {
                    DestAccelerationStructureData = ((ID3D12Resource*)g.Blas)->GetGPUVirtualAddress(),
                    Inputs = Inputs(geometry, g.Geometry.Length),
                    ScratchAccelerationStructureData = ((ID3D12Resource*)g.Scratch)->GetGPUVirtualAddress(),
                };
                if (adjust)
                {
                    build.Inputs.Flags |= D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PERFORM_UPDATE;
                    build.SourceAccelerationStructureData = build.DestAccelerationStructureData;
                }
                list->BuildRaytracingAccelerationStructure(&build, 0, null);
            }
            g.Built = true;
            var inst = new D3D12_RAYTRACING_INSTANCE_DESC();
            var t = (float*)&inst;
            t[0] = 1; t[5] = 1; t[10] = 1;                                 // world space already
            inst.InstanceMask = (byte)InstanceMask;
            inst.InstanceContributionToHitGroupIndex = InstanceFlag | (uint)g.Mesh;
            inst.AccelerationStructure = ((ID3D12Resource*)g.Blas)->GetGPUVirtualAddress();
            into[i] = inst;
        }
        var all = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE.D3D12_RESOURCE_BARRIER_TYPE_UAV };
        list->ResourceBarrier(1, &all);
        GpuTimes.Mark(list, "others");
        return show.Count;
    }

    /// <summary>The dye tables are on the graphics card: ask for copies, fetch them some frames later (no waiting), then load.</summary>
    private void Prepare(Body b, Request r)
    {
        if (r.CopiedAt < 0)
        {
            r.Copies = new nint[r.Tables.Count];
            for (var i = 0; i < r.Copies.Length; i++) r.Copies[i] = CharacterTextures.BeginTable(r.Tables[i].Texture);
            r.CopiedAt = frameNumber;
            return;
        }
        if (frameNumber < r.CopiedAt + 5) return;
        for (var i = 0; i < r.Copies.Length; i++) r.Tables[i].Source.Table = CharacterTextures.EndTable(r.Copies[i]);
        b.Wanted = null;
        Task.Run(() =>
        {
            try { b.Loaded = Load(r); }
            catch (Exception e) { b.Busy = false; Plugin.Log.Warning("Crowd load: " + e.Message); }
        });
    }

    private void Place(ID3D12GraphicsCommandList4* list, Body b, Data d)
    {
        Free(b);
        b.Active = null;
        b.Busy = false;
        if (d.Meshes.Count == 0 || d.Rest.Length == 0) return;
        var offsets = new Dictionary<CharacterTextures.Baked, int>();
        var texelCount = 0;
        foreach (var m in d.Meshes)
            if (m.Picture is { } p && offsets.TryAdd(p, texelCount)) texelCount += p.Width * p.Height;
        var g = new Gpu { Vertices = d.Rest.Length, Indices = d.Indices.Length, Meshes = d.Meshes.Count, Texels = texelCount };
        g.Vertex = vertices.Take(g.Vertices);
        g.Index = indexRanges.Take(g.Indices);
        g.Mesh = meshRanges.Take(g.Meshes);
        g.Texel = texels.Take(g.Texels);
        if (g.Vertex < 0 || g.Index < 0 || g.Mesh < 0 || g.Texel < 0)
        {
            vertices.Free(g.Vertex, g.Vertices);
            indexRanges.Free(g.Index, g.Indices);
            meshRanges.Free(g.Mesh, g.Meshes);
            texels.Free(g.Texel, g.Texels);
            Plugin.Log.Debug("Crowd: no room left for one more.");
            return;
        }
        var meshes = new MeshGpu[g.Meshes];
        g.Geometry = new D3D12_RAYTRACING_GEOMETRY_DESC[g.Meshes];
        for (var i = 0; i < g.Meshes; i++)
        {
            var (start, count, hair, picture, colour) = d.Meshes[i];
            meshes[i] = new MeshGpu
            {
                IndexStart = (uint)g.Index + start, VertexFirst = (uint)g.Vertex,
                TexAt = picture == null ? 0 : (uint)(g.Texel + offsets[picture]), TexSize = picture == null ? 0 : (uint)picture.Width | (uint)picture.Height << 16,
                Flags = Byte(colour.Z) | Byte(colour.Y) << 8 | Byte(colour.X) << 16 | (hair ? 0x80000000 : 0),
            };
            var geometry = new D3D12_RAYTRACING_GEOMETRY_DESC
            {
                Type = D3D12_RAYTRACING_GEOMETRY_TYPE.D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES,
                Flags = hair ? D3D12_RAYTRACING_GEOMETRY_FLAG_NONE : D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE,
            };
            geometry.Triangles.VertexBuffer.StartAddress = positionBuf->GetGPUVirtualAddress() + (ulong)g.Vertex * 12;
            geometry.Triangles.VertexBuffer.StrideInBytes = 12;
            geometry.Triangles.VertexFormat = DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT;
            geometry.Triangles.VertexCount = (uint)g.Vertices;
            geometry.Triangles.IndexBuffer = indexBuf->GetGPUVirtualAddress() + ((ulong)g.Index + start) * 4;
            geometry.Triangles.IndexFormat = DXGI_FORMAT.DXGI_FORMAT_R32_UINT;
            geometry.Triangles.IndexCount = count;
            g.Geometry[i] = geometry;
        }
        var pool = new byte[texelCount * 4];
        foreach (var (p, o) in offsets) p.Bgra.AsSpan(0, p.Width * p.Height * 4).CopyTo(pool.AsSpan(o * 4));
        Copy(list, restBuf, (long)g.Vertex * sizeof(RestVertex), MemoryMarshal.AsBytes(d.Rest.AsSpan()));
        Copy(list, uvBuf, g.Vertex * 8L, MemoryMarshal.AsBytes(d.Uvs.AsSpan()));
        Copy(list, indexBuf, g.Index * 4L, MemoryMarshal.AsBytes(d.Indices.AsSpan()));
        Copy(list, meshBuf, (long)g.Mesh * sizeof(MeshGpu), MemoryMarshal.AsBytes(meshes.AsSpan()));
        Copy(list, texBuf, g.Texel * 4L, pool);
        fixed (D3D12_RAYTRACING_GEOMETRY_DESC* geometry = g.Geometry)
        {
            var inputs = Inputs(geometry, g.Geometry.Length);
            D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info;
            bridge!.Device->GetRaytracingAccelerationStructurePrebuildInfo(&inputs, &info);
            g.Blas = (nint)bridge.CreateBuffer(info.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE);
            g.Scratch = (nint)bridge.CreateBuffer(Math.Max(Math.Max(info.ScratchDataSizeInBytes, info.UpdateScratchDataSizeInBytes), 256), D3D12_HEAP_TYPE_DEFAULT,
                D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        }
        b.Gpu = g;
        b.Active = d;
        placed.Add(b);
    }

    private static uint Byte(float linear) => (uint)(MathF.Sqrt(Math.Clamp(linear, 0, 1)) * 255 + 0.5f);

    private void Copy(ID3D12GraphicsCommandList4* list, ID3D12Resource* to, long at, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return;
        var upload = bridge!.CreateBuffer((ulong)data.Length, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* m;
        Check(upload->Map(0, null, &m), "Map (crowd)");
        data.CopyTo(new Span<byte>(m, data.Length));
        upload->Unmap(0, null);
        Transition(list, to, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_DEST);
        list->CopyBufferRegion(to, (ulong)at, upload, 0, (ulong)data.Length);
        Transition(list, to, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        Retire((nint)upload);
    }

    /// <summary>Release once the frame being recorded is through (its "done" signal is the next value).</summary>
    private void Retire(nint resource) => retired.Add((resource, bridge!.LatestValue + 1));

    private void Free(Body b)
    {
        if (b.Gpu is not { } g) return;
        b.Gpu = null;
        vertices.Free(g.Vertex, g.Vertices);
        indexRanges.Free(g.Index, g.Indices);
        meshRanges.Free(g.Mesh, g.Meshes);
        texels.Free(g.Texel, g.Texels);
        Retire(g.Blas);
        Retire(g.Scratch);
    }

    private static D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS Inputs(D3D12_RAYTRACING_GEOMETRY_DESC* geometry, int count)
    {
        var inputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE.D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL,
            Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_BUILD | D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_ALLOW_UPDATE,
            NumDescs = (uint)count,
            DescsLayout = D3D12_ELEMENTS_LAYOUT.D3D12_ELEMENTS_LAYOUT_ARRAY,
        };
        inputs.pGeometryDescs = geometry;
        return inputs;
    }

    private static void Transition(ID3D12GraphicsCommandList4* list, ID3D12Resource* r, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to)
    {
        var b = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE.D3D12_RESOURCE_BARRIER_TYPE_TRANSITION };
        b.Transition.pResource = r;
        b.Transition.Subresource = 0xFFFFFFFF;
        b.Transition.StateBefore = from;
        b.Transition.StateAfter = to;
        list->ResourceBarrier(1, &b);
    }

    private static void Check(TerraFX.Interop.Windows.HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    /// <summary>The caller has made sure the graphics card is idle.</summary>
    public void Dispose()
    {
        Wanted = false;
        broken = true;
        foreach (var b in placed) Free(b);
        placed.Clear();
        foreach (var (r, _) in retired) ((ID3D12Resource*)r)->Release();
        retired.Clear();
        D3DUtil.Release(ref restBuf);
        D3DUtil.Release(ref uvBuf);
        D3DUtil.Release(ref indexBuf);
        D3DUtil.Release(ref meshBuf);
        D3DUtil.Release(ref texBuf);
        D3DUtil.Release(ref positionBuf);
        boneMapped = null;
        D3DUtil.Release(ref boneRing);
        D3DUtil.Release(ref dummy);
        D3DUtil.Release(ref pipeline);
        D3DUtil.Release(ref rootSignature);
    }
}
