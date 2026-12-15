using System;
using System.Collections.Generic;
using System.IO;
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
/// t13 = indices, t14 = this frame's world positions, t15 = first index per mesh, u11 = learned colours.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class CharacterScene : IDisposable
{
    public const uint InstanceFlag = 0x800000;
    public const uint InstanceMask = 0x04;
    public const int MaxMeshes = 256;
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
        public List<(uint Start, uint Count)> Meshes = new();
        public string[] BoneNames = Array.Empty<string>();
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
    private ID3D12Resource* dummy, albedo, indexBuf, geomBuf, posRing, blas, scratch;
    private byte* posMapped;
    private D3D12_RAYTRACING_GEOMETRY_DESC[] blasGeoms = Array.Empty<D3D12_RAYTRACING_GEOMETRY_DESC>();
    private readonly ulong[] slotFence = new ulong[Slots];
    private int frame, slot;
    private bool recorded, resetAlbedo = true;
    private ulong positionsAddress;

    public void Init(Dx12Bridge b)
    {
        if (bridge != null) return;
        bridge = b;
        dummy = b.CreateBuffer(256, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        albedo = b.CreateBuffer(MaxMeshes * AlbedoStride, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
            D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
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
        if (!changed) return;

        var paths = new List<string>();
        for (var s = 0; s < count; s++)
        {
            var m = chara->Models[s];
            if (m == null || m->ModelResourceHandle == null) continue;
            paths.Add(m->ModelResourceHandle->ResourceHandle.FileName.ToString());
        }
        // Target race: from the character's own body/face model; bone parents: from the live skeleton.
        ushort target = 0;
        foreach (var p in paths)
            if (p.Contains("/obj/face/") || p.Contains("/obj/body/")) { target = RaceDeformer.RaceOf(p); if (p.Contains("/obj/face/")) break; }
        var parents = SkeletonParents(chara->Skeleton);
        Status = "Loading the character's models...";
        loading = Task.Run(() =>
        {
            try { pending = Load(paths, target, parents); }
            catch (Exception e)
            {
                Status = "Character load failed: " + e.Message;
                Plugin.Log.Error(e, "Character load");
            }
        });
    }

    private static Dictionary<string, string> SkeletonParents(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel)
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

    private static Geometry Load(List<string> paths, ushort targetRace, Dictionary<string, string> parentOf)
    {
        if (deformer == null)
        {
            var pbd = Plugin.DataManager.GameData.GetFile("chara/xls/boneDeformer/human.pbd")?.Data;
            if (pbd != null) deformer = new RaceDeformer(pbd);
        }
        var g = new Geometry();
        var rest = new List<Vector3>();
        var bones = new List<ushort>();
        var weights = new List<float>();
        var indices = new List<uint>();
        var boneSlot = new Dictionary<string, ushort>();
        var boneNames = new List<string>();
        int loaded = 0, reshaped = 0, failed = 0;
        foreach (var path in paths)
        {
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
            var race = RaceDeformer.RaceOf(path);
            if (deformer != null && targetRace != 0 && race != 0 && race != targetRace && deformer.Chain(race, targetRace) is { } chain)
            {
                RaceDeformer.Apply(model, chain, parentOf);
                reshaped++;
            }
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
            foreach (var mesh in model.Meshes)
            {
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
                for (var i = 0; i < triangles; i++) indices.Add(baseVertex + mesh.Indices[i]);
                g.Meshes.Add((start, (uint)triangles));
            }
            loaded++;
        }
        g.Rest = rest.ToArray();
        g.Bones = bones.ToArray();
        g.Weights = weights.ToArray();
        g.Indices = indices.ToArray();
        g.BoneNames = boneNames.ToArray();
        g.Summary = $"{loaded} models ({reshaped} reshaped to race c{targetRace:D4}{(failed > 0 ? $", {failed} failed" : "")}), " +
                    $"{g.Meshes.Count} meshes, {g.Rest.Length:N0} vertices, {g.Indices.Length / 3:N0} triangles.";
        return g;
    }

    /// <summary>A resolved model path: a game path, or (with mods) "|prefix|C:\...\file.mdl".</summary>
    private static byte[]? ReadModel(string path)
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
    private static Matrix4x4 Qs(float* f) =>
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

    /// <summary>Skin matrices for this frame. Re-maps bone names to the skeleton when it changes.</summary>
    private bool PoseBones(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel, Geometry g)
    {
        var partials = skel->PartialSkeletonCount;
        nint key = partials;
        for (var p = 0; p < partials; p++) key = key * 31 + (nint)HkSkeleton(skel, p);
        if (key != skeletonKey || bonePartial.Length != g.BoneNames.Length)
        {
            skeletonKey = key;
            var where = new Dictionary<string, (int P, int B)>();
            var rest = new Matrix4x4[partials][];
            for (var p = 0; p < partials; p++)
            {
                var hk = HkSkeleton(skel, p);
                if (hk == null) continue;
                var count = *(int*)(hk + 32);
                var bones = *(byte**)(hk + 40);
                for (var b = 0; b < count; b++) where.TryAdd(BoneName(bones, b), (p, b));
                if (*(int*)(hk + 64) == count) rest[p] = Chain(*(float**)(hk + 56), *(short**)(hk + 24), count);
            }
            bonePartial = new int[g.BoneNames.Length];
            boneIndex = new int[g.BoneNames.Length];
            invRest = new Matrix4x4[g.BoneNames.Length];
            skin = new Matrix4x4[g.BoneNames.Length];
            for (var i = 0; i < g.BoneNames.Length; i++)
            {
                bonePartial[i] = -1;
                if (!where.TryGetValue(g.BoneNames[i], out var at) || rest[at.P] == null) continue;
                if (!Matrix4x4.Invert(rest[at.P][at.B], out invRest[i])) continue;
                bonePartial[i] = at.P;
                boneIndex[i] = at.B;
            }
        }

        var t = skel->Transform;
        var world = Matrix4x4.CreateScale((Vector3)t.Scale) * Matrix4x4.CreateFromQuaternion((Quaternion)t.Rotation) *
                    Matrix4x4.CreateTranslation((Vector3)t.Position);

        // Live model-space pose per partial: the pose's model array when in sync, else chained local pose.
        var live = stackalloc nint[partials];
        Matrix4x4[]?[] chained = new Matrix4x4[]?[partials];
        for (var p = 0; p < partials; p++)
        {
            var pose = HkPose(skel, p);
            var hk = pose == null ? null : *(byte**)pose;
            live[p] = 0;
            if (hk == null) continue;
            var count = *(int*)(hk + 32);
            if (pose[56] != 0 && *(int*)(pose + 32) == count) live[p] = (nint)(*(float**)(pose + 24));
            else if (*(int*)(pose + 16) == count) chained[p] = Chain(*(float**)(pose + 8), *(short**)(hk + 24), count);
        }
        for (var i = 0; i < skin.Length; i++)
        {
            var p = bonePartial[i];
            if (p < 0) { skin[i] = world; continue; }
            Matrix4x4 pose;
            if (live[p] != 0) pose = Qs((float*)live[p] + boneIndex[i] * 12);
            else if (chained[p] is { } c) pose = c[boneIndex[i]];
            else { skin[i] = world; continue; }
            skin[i] = invRest[i] * pose * world;
        }
        return true;
    }

    private void SkinInto(Geometry g, Vector3* dst)
    {
        var rest = g.Rest;
        var bones = g.Bones;
        var weights = g.Weights;
        var m = skin;
        Parallel.For(0, (rest.Length + 1023) / 1024, chunk =>
        {
            var end = Math.Min(rest.Length, (chunk + 1) * 1024);
            for (var v = chunk * 1024; v < end; v++)
            {
                var p = rest[v];
                var acc = Vector3.Zero;
                var any = false;
                for (var k = 0; k < 8; k++)
                {
                    var w = weights[v * 8 + k];
                    if (w <= 0) continue;
                    acc += Vector3.Transform(p, m[bones[v * 8 + k]]) * w;
                    any = true;
                }
                dst[v] = any ? acc : Vector3.Transform(p, m.Length > 0 ? m[0] : Matrix4x4.Identity);
            }
        });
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
        positionsAddress = 0;
        if (g.Rest.Length == 0 || g.Meshes.Count == 0) { Status = "The character has no readable models."; return; }

        indexBuf = UploadBuffer(g.Indices.AsSpan());
        var starts = new uint[g.Meshes.Count];
        for (var i = 0; i < starts.Length; i++) starts[i] = g.Meshes[i].Start;
        geomBuf = UploadBuffer(starts.AsSpan());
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
                Flags = D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE,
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
    }
}
