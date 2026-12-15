using System;
using System.Collections.Generic;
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
/// DX12 acceleration structures for a captured world: one bottom-level structure (BLAS) per unique
/// model, one top-level structure (TLAS) placing every instance. Built once per capture, in one
/// command list (a one-time hitch). Upload buffers and scratch are freed after the build.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class WorldAccel : IDisposable
{
    public ID3D12Resource* Tlas { get; private set; }
    public int InstanceCount { get; private set; }
    public int BlasCount => blases.Count;

    private readonly Dx12Bridge bridge;
    private readonly List<nint> blases = new();
    private readonly List<nint> temporary = new(); // freed once the GPU finished building

    public WorldAccel(Dx12Bridge bridge) => this.bridge = bridge;

    /// <summary>Record all builds into <paramref name="list"/>. Call <see cref="FreeTemporaries"/> after the GPU finished.</summary>
    /// <param name="terrainAtCellCentre">
    /// Terrain plate vertices are local to a 64x64 grid cell. false: centre each plate's geometry on the
    /// game's BoundsCenter; true: treat BoundsCenter as the cell centre (plain translation). The depth
    /// check shows which is right.
    /// </param>
    public void Build(ID3D12GraphicsCommandList4* list, WorldCapture.Result world, bool terrainAtCellCentre)
    {
        var device = bridge.Device;
        var blasIndex = new Dictionary<string, int>();
        var geometries = new List<WorldCapture.Geometry>();
        foreach (var (path, g) in world.Geometries)
        {
            if (g.Indices.Length < 3) continue;
            blasIndex[path] = geometries.Count;
            geometries.Add(g);
        }

        // Prebuild sizes, buffers, and one scratch buffer big enough for the largest BLAS.
        var descs = new D3D12_RAYTRACING_GEOMETRY_DESC[geometries.Count];
        var results = new nint[geometries.Count];
        ulong maxScratch = 0;
        for (var i = 0; i < geometries.Count; i++)
        {
            var g = geometries[i];
            var vb = Upload(MemoryMarshal.AsBytes<float>(g.Positions));
            var ib = Upload(MemoryMarshal.AsBytes<uint>(g.Indices));
            var d = new D3D12_RAYTRACING_GEOMETRY_DESC { Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES, Flags = D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE };
            d.Triangles.VertexBuffer.StartAddress = vb->GetGPUVirtualAddress();
            d.Triangles.VertexBuffer.StrideInBytes = 12;
            d.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
            d.Triangles.VertexCount = (uint)(g.Positions.Length / 3);
            d.Triangles.IndexBuffer = ib->GetGPUVirtualAddress();
            d.Triangles.IndexFormat = DXGI_FORMAT_R32_UINT;
            d.Triangles.IndexCount = (uint)g.Indices.Length;
            descs[i] = d;

            var inputs = BlasInputs(&d);
            D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info;
            device->GetRaytracingAccelerationStructurePrebuildInfo(&inputs, &info);
            var result = bridge.CreateBuffer(info.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT,
                D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE);
            results[i] = (nint)result;
            blases.Add((nint)result);
            maxScratch = Math.Max(maxScratch, info.ScratchDataSizeInBytes);
        }

        // Instances.
        var instances = new List<D3D12_RAYTRACING_INSTANCE_DESC>(world.Instances.Count);
        foreach (var inst in world.Instances)
        {
            if (!blasIndex.TryGetValue(inst.Path, out var bi)) continue;
            var g = geometries[bi];
            var m = !inst.IsTerrain ? inst.World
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
            desc.AccelerationStructure = ((ID3D12Resource*)results[bi])->GetGPUVirtualAddress();
            instances.Add(desc);
        }
        InstanceCount = instances.Count;

        var scratchSize = maxScratch;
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
        scratchSize = Math.Max(scratchSize, tlasInfo.ScratchDataSizeInBytes);
        var scratch = bridge.CreateBuffer(scratchSize, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        temporary.Add((nint)scratch);

        // Build every BLAS (sharing the scratch buffer, so one after another), then the TLAS.
        var scratchBarrier = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV };
        scratchBarrier.UAV.pResource = scratch;
        for (var i = 0; i < geometries.Count; i++)
        {
            fixed (D3D12_RAYTRACING_GEOMETRY_DESC* d = &descs[i])
            {
                var build = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
                {
                    DestAccelerationStructureData = ((ID3D12Resource*)results[i])->GetGPUVirtualAddress(),
                    Inputs = BlasInputs(d),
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

    private static D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS BlasInputs(D3D12_RAYTRACING_GEOMETRY_DESC* geometry)
    {
        var inputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL,
            Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE,
            NumDescs = 1,
            DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY,
        };
        inputs.pGeometryDescs = geometry;
        return inputs;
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
        var t = Tlas;
        D3DUtil.Release(ref t);
        Tlas = null;
    }
}
