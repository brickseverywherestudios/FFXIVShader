using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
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

namespace FFXIVShader.Render;

/// <summary>
/// DX12 data for a captured world: acceleration structures plus everything a ray hit needs to shade.
///
/// Shared GPU buffers ("pools"), uploaded once into fast GPU memory:
///   Positions (float3) / Uvs (2 x float4: uv + octahedral smooth normal; second uv + share of the second layer) / Indices (uint): every model's data concatenated;
///   Geoms: one entry per mesh = (first index in Indices, first vertex, material);
///   Materials: where their pictures are in TexturePool, two layers (MaterialGpu);
///   TexturePool: every small BGRA8 picture, back to back (sampled by hand in shaders).
/// One BLAS per unique model with one geometry per mesh (cut-out meshes are non-opaque, so rays stop
/// to test their texture's alpha); one TLAS whose instances carry, in InstanceContributionToHitGroupIndex,
/// where their model's meshes start in Geoms. Shader-side layout: Shaders/RtCommon.hlsli.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class WorldAccel : IDisposable
{
    public ID3D12Resource* Tlas { get; private set; }
    public int InstanceCount { get; private set; }
    /// <summary>The world's TLAS entries, kept so a per-frame TLAS can add the character to them.</summary>
    public D3D12_RAYTRACING_INSTANCE_DESC[] Instances { get; private set; } = Array.Empty<D3D12_RAYTRACING_INSTANCE_DESC>();
    public int BlasCount => blases.Count;

    /// <summary>A model's place in the pools and its BLAS layout (pointing at the pooled, still vertices).</summary>
    public sealed class ModelInfo
    {
        public uint VertexBase, VertexCount;
        public D3D12_RAYTRACING_GEOMETRY_DESC[] Geometry = Array.Empty<D3D12_RAYTRACING_GEOMETRY_DESC>();
        /// <summary>Some of its corners sway in the wind.</summary>
        public bool Sways;
    }
    public ModelInfo[] Models { get; private set; } = Array.Empty<ModelInfo>();
    /// <summary>Per entry of <see cref="Instances"/>: its model and where it stands.</summary>
    public int[] InstanceModel { get; private set; } = Array.Empty<int>();
    public Matrix4x4[] InstanceWorld { get; private set; } = Array.Empty<Matrix4x4>();

    /// <summary>GPU addresses for t5..t10: Indices, Uvs, Positions, Geoms, Materials, TexturePool.</summary>
    public readonly ulong[] PoolAddresses = new ulong[6];

    private readonly Dx12Bridge bridge;
    private readonly List<nint> blases = new();
    private readonly List<nint> pools = new();
    /// <summary>What each piece of geometry is (model, kind of mesh, material), for diagnostics.</summary>
    public string[] About { get; private set; } = [];
    private readonly List<nint> temporary = new(); // upload buffers and scratch: freed once the GPU finished

    [StructLayout(LayoutKind.Sequential)]
    private struct GeomGpu { public uint IndexOffset, VertexOffset; public int Material; public uint Pad; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MaterialGpu
    {
        public uint TexOffset, Width, Height; public float AlphaThreshold;
        public Vector3 Diffuse; public uint Flags; // bit 0: water surface
        public Vector3 Emissive; public float Fetch;
        public uint Surface, SurfaceSize, Colour2, Colour2Size;        // sizes: width | height << 16, 0 = none
        public uint Surface2, Surface2Size; public Vector2 Bumpiness;
        public Vector3 Diffuse2; public uint Glow;
        public Vector4 ColourScale, SurfaceScale;
    }

    public WorldAccel(Dx12Bridge bridge) => this.bridge = bridge;

    /// <param name="terrainAtCellCentre">See the depth check toggle; false = centre each plate's geometry on BoundsCenter.</param>
    public void Build(ID3D12GraphicsCommandList4* list, WorldCapture.Result world, bool terrainAtCellCentre)
    {
        var device = bridge.Device;

        // ---- Concatenate geometry into pools.
        var models = new List<WorldCapture.Geometry>();
        var modelIndex = new Dictionary<string, int>();
        var vertexBase = new List<uint>();
        var indexBase = new List<uint>();
        var firstGeom = new List<uint>();
        var positions = new List<float>();
        var uvs = new List<float>();
        var indices = new List<uint>();
        var geoms = new List<GeomGpu>();
        foreach (var (path, g) in world.Geometries)
        {
            if (g.Indices.Length < 3 || g.Parts.Count == 0) continue;
            modelIndex[path] = models.Count;
            models.Add(g);
            vertexBase.Add((uint)(positions.Count / 3));
            indexBase.Add((uint)indices.Count);
            firstGeom.Add((uint)geoms.Count);
            foreach (var part in g.Parts)
                geoms.Add(new GeomGpu { IndexOffset = (uint)indices.Count + part.IndexStart, VertexOffset = (uint)(positions.Count / 3), Material = part.Material });
            positions.AddRange(g.Positions);
            uvs.AddRange(g.Uvs.Length == g.Positions.Length / 3 * 8 ? g.Uvs : NoUvs(g.Positions.Length / 3));
            indices.AddRange(g.Indices);
        }

        About = models.SelectMany(m => m.Parts).Select(p => p.About ?? "").ToArray();

        // ---- Materials and the texture pool.
        var texOffsets = new uint[world.Textures.Count];
        uint texWords = 0;
        for (var i = 0; i < world.Textures.Count; i++)
        {
            texOffsets[i] = texWords;
            texWords += (uint)(world.Textures[i].Width * world.Textures[i].Height);
        }
        var texPool = new byte[Math.Max(16, texWords * 4)];
        for (var i = 0; i < world.Textures.Count; i++)
            Buffer.BlockCopy(world.Textures[i].Bgra, 0, texPool, (int)(texOffsets[i] * 4), world.Textures[i].Bgra.Length);
        uint Size(int texture) => texture < 0 ? 0 : (uint)world.Textures[texture].Width | (uint)world.Textures[texture].Height << 16;
        var materials = new MaterialGpu[Math.Max(1, world.Materials.Count)];
        for (var i = 0; i < world.Materials.Count; i++)
        {
            var m = world.Materials[i];
            var t = m.Texture >= 0 ? world.Textures[m.Texture] : null;
            materials[i] = new MaterialGpu
            {
                TexOffset = m.Texture >= 0 ? texOffsets[m.Texture] : 0,
                Width = (uint)(t?.Width ?? 0), Height = (uint)(t?.Height ?? 0),
                AlphaThreshold = m.AlphaThreshold,
                Diffuse = m.DiffuseColor,
                Flags = m.IsWater ? 1u : 0u,
                Emissive = m.EmissiveColor, Fetch = m.Fetch,
                Surface = m.Surface >= 0 ? texOffsets[m.Surface] : 0, SurfaceSize = Size(m.Surface),
                Colour2 = m.Texture2 >= 0 ? texOffsets[m.Texture2] : 0, Colour2Size = Size(m.Texture2),
                Surface2 = m.Surface2 >= 0 ? texOffsets[m.Surface2] : 0, Surface2Size = Size(m.Surface2),
                Glow = m.Glow >= 0 ? texOffsets[m.Glow] + 1 : 0,
                Bumpiness = m.Bumpiness, Diffuse2 = m.DiffuseColor2, ColourScale = m.ColourScale, SurfaceScale = m.SurfaceScale,
            };
        }

        var indicesBuf = Pool(list, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(indices)));
        var uvsBuf = Pool(list, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(uvs)));
        var positionsBuf = Pool(list, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(positions)));
        var geomsBuf = Pool(list, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(geoms)));
        var materialsBuf = Pool(list, MemoryMarshal.AsBytes(materials.AsSpan()));
        var texBuf = Pool(list, texPool);
        PoolAddresses[0] = indicesBuf->GetGPUVirtualAddress();
        PoolAddresses[1] = uvsBuf->GetGPUVirtualAddress();
        PoolAddresses[2] = positionsBuf->GetGPUVirtualAddress();
        PoolAddresses[3] = geomsBuf->GetGPUVirtualAddress();
        PoolAddresses[4] = materialsBuf->GetGPUVirtualAddress();
        PoolAddresses[5] = texBuf->GetGPUVirtualAddress();
        // The copies must land before the builds read positions and indices.
        Transition(list, new[] { indicesBuf, uvsBuf, positionsBuf, geomsBuf, materialsBuf, texBuf });

        // ---- One BLAS per model, one geometry per mesh.
        var posVa = positionsBuf->GetGPUVirtualAddress();
        var idxVa = indicesBuf->GetGPUVirtualAddress();
        var blasDescs = new D3D12_RAYTRACING_GEOMETRY_DESC[models.Count][];
        var results = new nint[models.Count];
        ulong maxScratch = 0;
        for (var mi = 0; mi < models.Count; mi++)
        {
            var g = models[mi];
            var descs = new D3D12_RAYTRACING_GEOMETRY_DESC[g.Parts.Count];
            for (var p = 0; p < g.Parts.Count; p++)
            {
                var part = g.Parts[p];
                // Cut-outs and water are non-opaque: rays test their texture / pass through water.
                var cutout = part.Material >= 0 && (world.Materials[part.Material].AlphaThreshold > 0 || world.Materials[part.Material].IsWater);
                var d = new D3D12_RAYTRACING_GEOMETRY_DESC
                {
                    Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES,
                    Flags = cutout ? D3D12_RAYTRACING_GEOMETRY_FLAG_NONE : D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE,
                };
                d.Triangles.VertexBuffer.StartAddress = posVa + vertexBase[mi] * 12UL;
                d.Triangles.VertexBuffer.StrideInBytes = 12;
                d.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
                d.Triangles.VertexCount = (uint)(g.Positions.Length / 3);
                d.Triangles.IndexBuffer = idxVa + (indexBase[mi] + part.IndexStart) * 4UL;
                d.Triangles.IndexFormat = DXGI_FORMAT_R32_UINT;
                d.Triangles.IndexCount = part.IndexCount;
                descs[p] = d;
            }
            blasDescs[mi] = descs;
            fixed (D3D12_RAYTRACING_GEOMETRY_DESC* pd = descs)
            {
                var inputs = BlasInputs(pd, descs.Length);
                D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info;
                device->GetRaytracingAccelerationStructurePrebuildInfo(&inputs, &info);
                var result = bridge.CreateBuffer(info.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT,
                    D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE);
                results[mi] = (nint)result;
                blases.Add((nint)result);
                maxScratch = Math.Max(maxScratch, info.ScratchDataSizeInBytes);
            }
        }

        // ---- Instances.
        var instances = new List<D3D12_RAYTRACING_INSTANCE_DESC>(world.Instances.Count);
        var instanceModel = new List<int>(world.Instances.Count);
        var instanceWorld = new List<Matrix4x4>(world.Instances.Count);
        foreach (var inst in world.Instances)
        {
            if (!modelIndex.TryGetValue(inst.Path, out var mi)) continue;
            var g = models[mi];
            var m = !inst.IsTerrain || inst.TerrainPlaced ? inst.World
                : terrainAtCellCentre ? Matrix4x4.CreateTranslation(inst.TerrainCentre)
                : Matrix4x4.CreateTranslation(inst.TerrainCentre - (g.Min + g.Max) * 0.5f);
            var desc = new D3D12_RAYTRACING_INSTANCE_DESC();
            // DXR wants a 3x4 row-major matrix for column vectors; System.Numerics is row-vector: transpose.
            var t = (float*)&desc;
            t[0] = m.M11; t[1] = m.M21; t[2] = m.M31; t[3] = m.M41;
            t[4] = m.M12; t[5] = m.M22; t[6] = m.M32; t[7] = m.M42;
            t[8] = m.M13; t[9] = m.M23; t[10] = m.M33; t[11] = m.M43;
            desc.InstanceID = (uint)instances.Count & 0xFFFFFF;
            desc.InstanceMask = inst.IsTerrain ? 0x02u : 0x01u;
            desc.InstanceContributionToHitGroupIndex = firstGeom[mi]; // where this model's meshes start in Geoms
            desc.AccelerationStructure = ((ID3D12Resource*)results[mi])->GetGPUVirtualAddress();
            instances.Add(desc);
            instanceModel.Add(mi);
            instanceWorld.Add(m);
        }
        InstanceCount = instances.Count;
        Instances = instances.ToArray();
        InstanceModel = instanceModel.ToArray();
        InstanceWorld = instanceWorld.ToArray();
        var infos = new ModelInfo[models.Count];
        for (var mi = 0; mi < models.Count; mi++)
            infos[mi] = new ModelInfo { VertexBase = vertexBase[mi], VertexCount = (uint)(models[mi].Positions.Length / 3), Geometry = blasDescs[mi], Sways = models[mi].Sways };
        Models = infos;

        var instanceBuffer = Upload(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(instances)));
        var tlasInputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL,
            Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE,
            NumDescs = (uint)instances.Count,
            DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY,
        };
        tlasInputs.InstanceDescs = instanceBuffer->GetGPUVirtualAddress();
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO tlasInfo;
        device->GetRaytracingAccelerationStructurePrebuildInfo(&tlasInputs, &tlasInfo);
        Tlas = bridge.CreateBuffer(tlasInfo.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT,
            D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE);
        var scratch = bridge.CreateBuffer(Math.Max(maxScratch, tlasInfo.ScratchDataSizeInBytes), D3D12_HEAP_TYPE_DEFAULT,
            D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        temporary.Add((nint)scratch);

        // ---- Build every BLAS (sharing the scratch buffer, so one after another), then the TLAS.
        var scratchBarrier = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV };
        scratchBarrier.UAV.pResource = scratch;
        for (var mi = 0; mi < models.Count; mi++)
        {
            fixed (D3D12_RAYTRACING_GEOMETRY_DESC* pd = blasDescs[mi])
            {
                var build = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
                {
                    DestAccelerationStructureData = ((ID3D12Resource*)results[mi])->GetGPUVirtualAddress(),
                    Inputs = BlasInputs(pd, blasDescs[mi].Length),
                    ScratchAccelerationStructureData = scratch->GetGPUVirtualAddress(),
                };
                list->BuildRaytracingAccelerationStructure(&build, 0, null);
            }
            list->ResourceBarrier(1, &scratchBarrier);
        }
        var all = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV }; // null resource = all UAV work
        list->ResourceBarrier(1, &all);
        var tlasBuild = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
        {
            DestAccelerationStructureData = Tlas->GetGPUVirtualAddress(),
            Inputs = tlasInputs,
            ScratchAccelerationStructureData = scratch->GetGPUVirtualAddress(),
        };
        list->BuildRaytracingAccelerationStructure(&tlasBuild, 0, null);
        list->ResourceBarrier(1, &all);
    }

    private static D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS BlasInputs(D3D12_RAYTRACING_GEOMETRY_DESC* geometries, int count)
    {
        var inputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL,
            Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE,
            NumDescs = (uint)count,
            DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY,
        };
        inputs.pGeometryDescs = geometries;
        return inputs;
    }

    /// <summary>A buffer in fast GPU memory, filled by a copy recorded into <paramref name="list"/>.</summary>
    private ID3D12Resource* Pool(ID3D12GraphicsCommandList4* list, ReadOnlySpan<byte> data)
    {
        var size = (ulong)Math.Max(data.Length, 16);
        var upload = Upload(data);
        var dst = bridge.CreateBuffer(size, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST);
        pools.Add((nint)dst);
        list->CopyBufferRegion(dst, 0, upload, 0, size);
        return dst;
    }

    private static void Transition(ID3D12GraphicsCommandList4* list, ID3D12Resource*[] resources)
    {
        var barriers = stackalloc D3D12_RESOURCE_BARRIER[resources.Length];
        for (var i = 0; i < resources.Length; i++)
        {
            barriers[i] = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION };
            barriers[i].Transition.pResource = resources[i];
            barriers[i].Transition.Subresource = 0xFFFFFFFF; // all subresources
            barriers[i].Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_DEST;
            barriers[i].Transition.StateAfter = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
        }
        list->ResourceBarrier((uint)resources.Length, barriers);
    }

    private ID3D12Resource* Upload(ReadOnlySpan<byte> data)
    {
        var buf = bridge.CreateBuffer((ulong)Math.Max(data.Length, 16), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mapped;
        if (buf->Map(0, null, &mapped).FAILED) throw new InvalidOperationException("Map failed");
        data.CopyTo(new Span<byte>(mapped, data.Length));
        buf->Unmap(0, null);
        temporary.Add((nint)buf);
        return buf;
    }

    /// <summary>Call once the GPU finished the build (e.g. after <see cref="Dx12Bridge.WaitIdle"/>).</summary>
    public void FreeTemporaries()
    {
        foreach (var r in temporary) ((ID3D12Resource*)r)->Release();
        temporary.Clear();
    }

    public void Dispose()
    {
        FreeTemporaries();
        foreach (var r in blases) ((ID3D12Resource*)r)->Release();
        blases.Clear();
        foreach (var r in pools) ((ID3D12Resource*)r)->Release();
        pools.Clear();
        var t = Tlas;
        D3DUtil.Release(ref t);
        Tlas = null;
    }

    /// <summary>Per-vertex data for a model without it: uv 0 and the "no normal" marker.</summary>
    private static float[] NoUvs(int vertices)
    {
        var a = new float[vertices * 8];
        for (var v = 0; v < vertices; v++) { a[v * 8 + 2] = 2; a[v * 8 + 3] = 2; }
        return a;
    }
}
