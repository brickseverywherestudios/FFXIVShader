using System;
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
using static TerraFX.Interop.Windows.Windows;

namespace FFXIVShader.Render;

/// <summary>
/// Real hair strands for the player's character, on the graphics card (docs/renderer-plan.md, "Strand hair").
/// <see cref="StrandGrowth"/> grows them when the hairstyle loads. Every frame Shaders/StrandSim.hlsl moves
/// the guide hairs, Shaders/StrandPose.hlsl lets all others follow, and Shaders/Strands.hlsl turns each segment into a thin ribbon (every strand turned its own way around itself), rebuilt into their own BLAS. Core.hlsl traces them where the game drew hair (instance mask 0x08).
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class StrandHair : IDisposable
{
    public const uint InstanceFlag = 0x400000;
    public const uint InstanceMask = 0x08;
    // ---------------------------------------------------------------- graphics card

    private Dx12Bridge? bridge;
    private ID3D12RootSignature* rootSignature, simRootSignature, poseRootSignature;
    private ID3D12PipelineState* pipeline, simPipeline, posePipeline;
    private ID3D12Resource* pointBuf, segBuf, indexBuf, vertBuf, vertBufLast, placeBuf, guideBuf, linkBuf, guidePlaceBuf, speedBuf, offBuf, bodyTree, bodyScratch, bodyInstance, simRing, blas, scratch, dummy;
    private bool readable, readableLast, hasLast;       // of vertBuf and vertBufLast
    private int segmentCount, sinceBuild;
    private const int RebuildEvery = 60;
    private D3D12_RAYTRACING_GEOMETRY_DESC geometry;

    public bool Ready => blas != null && segmentCount > 0;
    public ulong VertsAddress => vertBuf != null ? vertBuf->GetGPUVirtualAddress() : dummy->GetGPUVirtualAddress();
    /// <summary>The corners one frame ago (how far each strand moved).</summary>
    public ulong LastVertsAddress => hasLast ? vertBufLast->GetGPUVirtualAddress() : VertsAddress;
    public ulong SegmentsAddress => segBuf != null ? segBuf->GetGPUVirtualAddress() : dummy->GetGPUVirtualAddress();

    public void Init(Dx12Bridge b)
    {
        bridge = b;
        dummy = b.CreateBuffer(256, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        // A scene of just the character, for hair to find its clothes in.
        bodyInstance = b.CreateBuffer((ulong)sizeof(D3D12_RAYTRACING_INSTANCE_DESC) * Slots, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* instances;
        Check(bodyInstance->Map(0, null, &instances), "Map (hair and clothes)");
        bodyMapped = (D3D12_RAYTRACING_INSTANCE_DESC*)instances;
        var tree = BodyInputs(0);
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO size;
        b.Device->GetRaytracingAccelerationStructurePrebuildInfo(&tree, &size);
        bodyTree = b.CreateBuffer(size.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE);
        bodyScratch = b.CreateBuffer(Math.Max(size.ScratchDataSizeInBytes, 256), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        simRing = b.CreateBuffer(ParamsSlot * Slots, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mapped;
        Check(simRing->Map(0, null, &mapped), "Map (strand movement)");
        simMapped = (byte*)mapped;
        var made = Pipeline(b, "Strands.cso");
        rootSignature = made.Root; pipeline = made.State;
        made = Pipeline(b, "StrandSim.cso");
        simRootSignature = made.Root; simPipeline = made.State;
        made = Pipeline(b, "StrandPose.cso");
        poseRootSignature = made.Root; posePipeline = made.State;
    }

    private D3D12_RAYTRACING_INSTANCE_DESC* bodyMapped;

    private static D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS BodyInputs(ulong instance)
    {
        var inputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL, Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_BUILD,
            NumDescs = 1, DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY,
        };
        inputs.InstanceDescs = instance;
        return inputs;
    }

    private struct Made { public ID3D12RootSignature* Root; public ID3D12PipelineState* State; }

    private static Made Pipeline(Dx12Bridge b, string shader)
    {
        var bytes = RtScene.LoadShader(shader);
        fixed (byte* p = bytes)
        {
            ID3D12RootSignature* rs;
            Check(b.Device->CreateRootSignature(0, p, (nuint)bytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rs), "root signature " + shader);
            var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = rs, CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = p, BytecodeLength = (nuint)bytes.Length } };
            ID3D12PipelineState* pso;
            Check(b.Device->CreateComputePipelineState(&desc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "pipeline " + shader);
            return new Made { Root = rs, State = pso };
        }
    }

    // ---- movement (StrandSim.hlsl, StrandPose.hlsl)
    private const int Slots = 3, ParamsSlot = 512, MaxBody = 8;
    private byte* simMapped;
    private bool restart = true;
    private int guideCount;
    private float shown = 1;

    /// <summary>
    /// How much of the hair to draw from this far away. A strand is far thinner than a pixel, so half of them twice as wide
    /// cover the same and look the same. Strands are in random order: the first ones are spread over the whole head.
    /// </summary>
    private static float ShareAt(float metres) => metres < 0.9f ? 1 : metres < 2.5f ? 0.5f : metres < 6 ? 0.25f : 0.125f;
    private double lastTime;
    private Vector4 lastHead;
    private Quaternion lastTurn = Quaternion.Identity;

    /// <summary>The wind (m/s, towards x and z) and how far it has blown so far. Zero in rooms.</summary>
    public (Vector2 Speed, float Travelled) Wind;
    /// <summary>How much of the wind hair feels: near the ground and around a head it is weak, and hair should not stream.</summary>
    private const float Felt = 0.11f;

    /// <summary>The character as the hair sees it this frame.</summary>
    public struct Wearer
    {
        public Vector4 Head;                         // middle of the skull, body size (0 = unknown: the hair doesn't move)
        public Quaternion HeadTurn;
        public double Time;                          // when the game posed it, seconds
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SimParams
    {
        public uint GuideCount, StrandCount, Restart, Steps;
        public float H, Time; public uint BodyCount; public float WindX;
        public Vector4 Head;
        public Vector3 HeadWas; public float WindZ;
        public Quaternion Turned;
        public Vector3 Moved; public float Blown;
    }

    /// <summary>Render thread, with the GPU idle (CharacterScene.Swap): new strands for a new hairstyle.</summary>
    public void Upload(StrandGrowth.Point[] points, StrandGrowth.Segment[] segments, uint[] guides, StrandGrowth.Link[] links)
    {
        ReleaseGeometry();
        segmentCount = segments.Length;
        if (segmentCount == 0 || bridge == null) return;
        var b = bridge;
        pointBuf = UploadBuffer(points.AsSpan());
        segBuf = UploadBuffer(segments.AsSpan());
        var indices = new uint[segmentCount * 6];
        for (var s = 0; s < segmentCount; s++)
        {
            uint v = (uint)s * 4;
            var i = s * 6;
            indices[i] = v; indices[i + 1] = v + 1; indices[i + 2] = v + 2;
            indices[i + 3] = v + 2; indices[i + 4] = v + 1; indices[i + 5] = v + 3;
        }
        indexBuf = UploadBuffer(indices.AsSpan());
        vertBuf = b.CreateBuffer((ulong)segmentCount * 4 * 12, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        vertBufLast = b.CreateBuffer((ulong)segmentCount * 4 * 12, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        var pointBytes = (ulong)points.Length * 16;
        placeBuf = b.CreateBuffer(pointBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        guideCount = guides.Length;
        guideBuf = UploadBuffer(guides.AsSpan());
        linkBuf = UploadBuffer(links.AsSpan());
        var guideBytes = (ulong)guideCount * (StrandGrowth.Segments + 1) * 16;
        guidePlaceBuf = b.CreateBuffer(guideBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        offBuf = b.CreateBuffer(guideBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        speedBuf = b.CreateBuffer(guideBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        restart = true;
        shown = 1;
        readable = readableLast = hasLast = false;
        sinceBuild = 0;

        geometry = new D3D12_RAYTRACING_GEOMETRY_DESC { Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES, Flags = D3D12_RAYTRACING_GEOMETRY_FLAG_NONE };
        geometry.Triangles.VertexBuffer.StartAddress = vertBuf->GetGPUVirtualAddress();
        geometry.Triangles.VertexBuffer.StrideInBytes = 12;
        geometry.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
        geometry.Triangles.VertexCount = (uint)segmentCount * 4;
        geometry.Triangles.IndexBuffer = indexBuf->GetGPUVirtualAddress();
        geometry.Triangles.IndexFormat = DXGI_FORMAT_R32_UINT;
        geometry.Triangles.IndexCount = (uint)indices.Length;
        fixed (D3D12_RAYTRACING_GEOMETRY_DESC* g = &geometry)
        {
            var inputs = Inputs(g);
            D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info;
            b.Device->GetRaytracingAccelerationStructurePrebuildInfo(&inputs, &info);
            blas = b.CreateBuffer(info.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
                D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE);
            scratch = b.CreateBuffer(Math.Max(Math.Max(info.ScratchDataSizeInBytes, info.UpdateScratchDataSizeInBytes), 256), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
                D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        }
    }

    private static D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS Inputs(D3D12_RAYTRACING_GEOMETRY_DESC* g)
    {
        var inputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL,
            Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_BUILD | D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_ALLOW_UPDATE,
            NumDescs = 1,
            DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY,
        };
        inputs.pGeometryDescs = g;
        return inputs;
    }

    /// <summary>Render thread: place the strands on this frame's posed copy and build their BLAS. The TLAS entry.</summary>
    /// <param name="slot">This frame's upload slot (0..2), free on the GPU.</param>
    /// <param name="body">Capsules the hair stays out of: one end + radius, other end.</param>
    public D3D12_RAYTRACING_INSTANCE_DESC Record(ID3D12GraphicsCommandList4* list, ulong charTree, ulong charIndices, ulong charPositions, ulong meshStarts, int slot,
                                                 ReadOnlySpan<(Vector4 A, Vector4 B)> body, in Wearer wearer, float distance)
    {
        var share = ShareAt(distance);
        if (share != shown && ShareAt(distance * (share < shown ? 0.92f : 1.08f)) == share) { shown = share; sinceBuild = 0; }   // 8% to spare: no flipping
        var strandsShown = (int)(segmentCount / StrandGrowth.Segments * shown);
        var segmentsShown = strandsShown * StrandGrowth.Segments;
        geometry.Triangles.VertexCount = (uint)segmentsShown * 4;
        geometry.Triangles.IndexCount = (uint)segmentsShown * 6;
        // Move. Time is the game's: how far apart the two poses are, not when we happen to draw them (while running, the
        // difference jolts the hair every frame).
        const float FeltMove = 0.6f, FeltTurn = 0.55f;             // how much of the head's movement the hair feels
        var dt = wearer.Time - lastTime;
        var start = restart || dt < 0 || dt > 0.5 || wearer.Head.W <= 0 || lastHead.W <= 0;
        var turn = Quaternion.Normalize(wearer.HeadTurn * Quaternion.Inverse(lastTurn));
        if (turn.W < 0) turn = -turn;
        Vector3 head = new(wearer.Head.X, wearer.Head.Y, wearer.Head.Z), headWas = start ? head : new(lastHead.X, lastHead.Y, lastHead.Z);
        var steps = start || dt <= 0 ? 0 : Math.Clamp((int)Math.Round(dt * 120), 1, 6);
        var at = simMapped + slot * ParamsSlot;
        var count = Math.Min(body.Length, MaxBody);
        *(SimParams*)at = new SimParams
        {
            GuideCount = (uint)guideCount, StrandCount = (uint)strandsShown, Restart = start ? 1u : 0, Steps = (uint)steps,
            H = steps == 0 ? 1 / 120f : (float)Math.Min(dt, 0.08) / steps, Time = (float)(wearer.Time % 3600), BodyCount = (uint)count, WindX = Wind.Speed.X * Felt, WindZ = Wind.Speed.Y * Felt, Blown = Wind.Travelled * Felt,
            Head = new Vector4(head, Math.Max(wearer.Head.W, 0.1f)), HeadWas = headWas,
            Turned = start ? Quaternion.Identity : Quaternion.Slerp(Quaternion.Identity, turn, 1 - FeltTurn),
            Moved = (head - headWas) * (1 - FeltMove),
        };
        restart = false;
        lastTime = wearer.Time;
        lastHead = wearer.Head;
        lastTurn = wearer.HeadTurn;
        var ends = (Vector4*)(at + sizeof(SimParams));
        for (var i = 0; i < count; i++) { ends[i] = body[i].A; ends[MaxBody + i] = body[i].B; }
        bodyMapped[slot] = default;
        var placed = (float*)&bodyMapped[slot];
        placed[0] = 1; placed[5] = 1; placed[10] = 1;
        bodyMapped[slot].InstanceMask = 1;
        bodyMapped[slot].AccelerationStructure = charTree;
        var body3d = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
        {
            DestAccelerationStructureData = bodyTree->GetGPUVirtualAddress(),
            Inputs = BodyInputs(bodyInstance->GetGPUVirtualAddress() + (ulong)(slot * sizeof(D3D12_RAYTRACING_INSTANCE_DESC))),
            ScratchAccelerationStructureData = bodyScratch->GetGPUVirtualAddress(),
        };
        list->BuildRaytracingAccelerationStructure(&body3d, 0, null);
        var built = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV };
        built.UAV.pResource = bodyTree;
        list->ResourceBarrier(1, &built);

        list->SetComputeRootSignature(simRootSignature);
        list->SetPipelineState(simPipeline);
        list->SetComputeRootConstantBufferView(0, simRing->GetGPUVirtualAddress() + (ulong)(slot * ParamsSlot));
        list->SetComputeRootShaderResourceView(1, charIndices);
        list->SetComputeRootShaderResourceView(2, charPositions);
        list->SetComputeRootShaderResourceView(3, pointBuf->GetGPUVirtualAddress());
        list->SetComputeRootShaderResourceView(4, guideBuf->GetGPUVirtualAddress());
        list->SetComputeRootUnorderedAccessView(5, guidePlaceBuf->GetGPUVirtualAddress());
        list->SetComputeRootUnorderedAccessView(6, speedBuf->GetGPUVirtualAddress());
        list->SetComputeRootUnorderedAccessView(7, offBuf->GetGPUVirtualAddress());
        list->SetComputeRootShaderResourceView(8, bodyTree->GetGPUVirtualAddress());
        list->SetComputeRootShaderResourceView(9, meshStarts);
        list->Dispatch((uint)(guideCount + 7) / 8, 1, 1);
        var guided = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV };
        guided.UAV.pResource = offBuf;
        list->ResourceBarrier(1, &guided);

        // Everyone else follows.
        list->SetComputeRootSignature(poseRootSignature);
        list->SetPipelineState(posePipeline);
        list->SetComputeRootConstantBufferView(0, simRing->GetGPUVirtualAddress() + (ulong)(slot * ParamsSlot));
        list->SetComputeRootShaderResourceView(1, charIndices);
        list->SetComputeRootShaderResourceView(2, charPositions);
        list->SetComputeRootShaderResourceView(3, pointBuf->GetGPUVirtualAddress());
        list->SetComputeRootShaderResourceView(4, linkBuf->GetGPUVirtualAddress());
        list->SetComputeRootUnorderedAccessView(5, placeBuf->GetGPUVirtualAddress());
        list->SetComputeRootUnorderedAccessView(6, offBuf->GetGPUVirtualAddress());
        list->Dispatch((uint)(strandsShown + 15) / 16, 1, 1);
        var moved = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV };
        moved.UAV.pResource = placeBuf;
        list->ResourceBarrier(1, &moved);

        // Two sets of corners, taking turns: this frame's and the last one's.
        hasLast = readable;
        var swap = vertBuf; vertBuf = vertBufLast; vertBufLast = swap;
        (readable, readableLast) = (readableLast, readable);
        geometry.Triangles.VertexBuffer.StartAddress = vertBuf->GetGPUVirtualAddress();
        if (readable) Transition(list, vertBuf, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        list->SetComputeRootSignature(rootSignature);
        list->SetPipelineState(pipeline);
        var constants = stackalloc uint[4] { (uint)segmentsShown, StrandGrowth.Segments, BitConverter.SingleToUInt32Bits(1 / shown), 0 };
        list->SetComputeRoot32BitConstants(0, 4, constants, 0);
        list->SetComputeRootUnorderedAccessView(1, placeBuf->GetGPUVirtualAddress());
        list->SetComputeRootShaderResourceView(2, pointBuf->GetGPUVirtualAddress());
        list->SetComputeRootUnorderedAccessView(3, vertBuf->GetGPUVirtualAddress());
        list->Dispatch((uint)(segmentsShown + 63) / 64, 1, 1);
        Transition(list, vertBuf, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        readable = true;
        GpuTimes.Mark(list, "hair movement");

        fixed (D3D12_RAYTRACING_GEOMETRY_DESC* g = &geometry)
        {
            var build = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
            {
                DestAccelerationStructureData = blas->GetGPUVirtualAddress(),
                Inputs = Inputs(g),
                ScratchAccelerationStructureData = scratch->GetGPUVirtualAddress(),
            };
            // The strands keep their neighbours while they move, so the old tree is adjusted; now and then a fresh one.
            if (sinceBuild++ % RebuildEvery != 0)
            {
                build.Inputs.Flags |= D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PERFORM_UPDATE;
                build.SourceAccelerationStructureData = build.DestAccelerationStructureData;
            }
            list->BuildRaytracingAccelerationStructure(&build, 0, null);
        }
        var barrier = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV };
        barrier.UAV.pResource = blas;
        list->ResourceBarrier(1, &barrier);

        GpuTimes.Mark(list, "hair tree");

        var inst = new D3D12_RAYTRACING_INSTANCE_DESC();
        var t = (float*)&inst;
        t[0] = 1; t[5] = 1; t[10] = 1;               // world space already
        inst.InstanceMask = (byte)InstanceMask;
        inst.InstanceContributionToHitGroupIndex = InstanceFlag;
        inst.AccelerationStructure = blas->GetGPUVirtualAddress();
        return inst;
    }

    private static void Transition(ID3D12GraphicsCommandList4* list, ID3D12Resource* r, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to)
    {
        var b = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION };
        b.Transition.pResource = r;
        b.Transition.Subresource = 0xFFFFFFFF;
        b.Transition.StateBefore = from;
        b.Transition.StateAfter = to;
        list->ResourceBarrier(1, &b);
    }

    private ID3D12Resource* UploadBuffer<T>(ReadOnlySpan<T> data) where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(data);
        var buf = bridge!.CreateBuffer((ulong)Math.Max(bytes.Length, 16), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mapped;
        if (buf->Map(0, null, &mapped).FAILED) throw new InvalidOperationException("Map failed (strands)");
        bytes.CopyTo(new Span<byte>(mapped, bytes.Length));
        buf->Unmap(0, null);
        return buf;
    }

    private static void Check(TerraFX.Interop.Windows.HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    public void ReleaseGeometry()
    {
        D3DUtil.Release(ref pointBuf);
        D3DUtil.Release(ref segBuf);
        D3DUtil.Release(ref indexBuf);
        D3DUtil.Release(ref vertBuf);
        D3DUtil.Release(ref vertBufLast);
        D3DUtil.Release(ref placeBuf);
        D3DUtil.Release(ref speedBuf);
        D3DUtil.Release(ref guideBuf);
        D3DUtil.Release(ref linkBuf);
        D3DUtil.Release(ref guidePlaceBuf);
        D3DUtil.Release(ref offBuf);
        D3DUtil.Release(ref blas);
        D3DUtil.Release(ref scratch);
        segmentCount = 0;
        readable = readableLast = hasLast = false;
    }

    public void Dispose()
    {
        ReleaseGeometry();
        D3DUtil.Release(ref pipeline);
        D3DUtil.Release(ref rootSignature);
        D3DUtil.Release(ref simPipeline);
        D3DUtil.Release(ref simRootSignature);
        D3DUtil.Release(ref posePipeline);
        D3DUtil.Release(ref poseRootSignature);
        simMapped = null;
        bodyMapped = null;
        D3DUtil.Release(ref bodyInstance);
        D3DUtil.Release(ref bodyTree);
        D3DUtil.Release(ref bodyScratch);
        D3DUtil.Release(ref simRing);
        D3DUtil.Release(ref dummy);
    }
}
