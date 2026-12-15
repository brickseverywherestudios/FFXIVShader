using System;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D12_DESCRIPTOR_HEAP_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_DESCRIPTOR_HEAP_TYPE;
using static TerraFX.Interop.DirectX.D3D12_ELEMENTS_LAYOUT;
using static TerraFX.Interop.DirectX.D3D12_HEAP_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_GEOMETRY_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_GEOMETRY_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_BARRIER_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_STATES;
using static TerraFX.Interop.DirectX.D3D12_SRV_DIMENSION;
using static TerraFX.Interop.DirectX.D3D12_UAV_DIMENSION;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// "Hello world" for DX12 ray tracing inside FFXIV. A cube is placed 6 m in front of the camera
/// in WORLD space; each frame, just before the UI:
///  1. DX11 writes the game's per-pixel distance into a shared texture and signals the fence.
///  2. DX12 (on the same GPU) traces one ray per pixel into our acceleration structure, stopping at
///     the game's distance (so real scenery hides the cube), writes colour into a shared texture,
///     and signals.
///  3. DX11 waits for that on the GPU and blends the result over the finished scene.
/// If the cube stays put in the world while the camera moves and hides behind real walls, the
/// whole DX11 <-> DX12 bridge, the ray tracing and the camera maths are proven.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class RayTestEffect : IDisposable
{
    public volatile bool Enabled;
    public volatile bool PlaceRequested = true;
    /// <summary>Show the world depth check instead of the test cube (needs a captured world).</summary>
    public volatile bool ShowWorldCheck;
    public volatile float Tolerance = 0.02f;
    public volatile bool TerrainAtCellCentre;
    private WorldCapture.Result? lastCapture;
    public volatile bool RebuildRequested;
    public WorldCapture Capture { get; } = new();
    public string WorldStatus { get; private set; } = "";
    private WorldAccel? world;
    private ID3D12PipelineState* worldPipeline;
    private ID3D12RootSignature* worldRootSignature;
    public string Status { get; private set; } = "Off.";
    public string BridgeInfo => bridge == null ? "not started" : bridge.Ready ? $"{bridge.AdapterName}, ray tracing tier {bridge.RaytracingTier}" : "failed: " + bridge.Error;

    private Dx12Bridge? bridge;
    private bool broken, appliedThisFrame;

    // ---- Per-frame scene: the captured world plus the posed character (see PrepareFrame).
    /// <summary>Put the local player's character into the ray-traced scene.</summary>
    public volatile bool IncludeCharacter = true;
    public CharacterScene Characters { get; } = new();
    public string CharacterStatus => IncludeCharacter ? Characters.Status : "Off.";
    private bool preparedThisFrame;
    /// <summary>True when this frame's scene TLAS includes the character (valid after PrepareFrame).</summary>
    public bool CharacterInScene { get; private set; }
    private ulong sceneTlas;
    private WorldAccel? frameWorld;
    private ID3D12Resource* frameTlas, frameScratch, frameInstances;
    private byte* frameInstancesMapped;
    private int frameInstanceCount;
    private ID3D12RootSignature* resolveRootSignature;
    private ID3D12PipelineState* resolvePipeline;

    // DX12 objects
    private ID3D12RootSignature* rootSignature;
    private ID3D12PipelineState* pipeline;
    private ID3D12DescriptorHeap* heap;
    private ID3D12Resource* vertexBuffer, indexBuffer, blas, blasScratch, tlas, tlasScratch, instanceBuffer;
    private bool blasBuilt, tlasDirty = true;
    private Dx12Bridge.SharedTexture? distanceTex, outputTex;
    private Vector3 cubePosition;

    // DX11 passes
    private readonly FullscreenPass distancePass, compositePass;

    [StructLayout(LayoutKind.Sequential)]
    private struct CameraConstants
    {
        public float P11, P22, Width, Height;
        public Vector4 Extra; // world check: (tolerance, max distance, 0, 0)
        public Vector4 InvView0, InvView1, InvView2, InvView3;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DistanceParams { public float P11, P22, Near, Pad; }

    internal const string DistanceHlsl = @"
Texture2D<float> Depth : register(t0);
SamplerState PointSamp : register(s0);
cbuffer Params : register(b0) { float P11; float P22; float Near; float Pad; };
float4 PSMain(VsOut i) : SV_Target
{
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    if (d <= 0) return 1e6;                                   // sky: nothing occludes
    float dist = Near / d;                                    // reversed-Z, infinite far
    float2 ndc = float2(i.uv.x * 2 - 1, 1 - i.uv.y * 2);
    return length(float3(ndc.x * dist / P11, ndc.y * dist / P22, -dist)).xxxx;   // distance along the ray
}";

    private const string CompositeHlsl = @"
Texture2D<float4> Traced : register(t0);
SamplerState PointSamp : register(s0);
float4 PSMain(VsOut i) : SV_Target { return Traced.SampleLevel(PointSamp, i.uv, 0); }";

    public RayTestEffect()
    {
        distancePass = new FullscreenPass("RT distance", DistanceHlsl, sizeof(DistanceParams), FullscreenPass.WriteAll());
        compositePass = new FullscreenPass("RT composite", CompositeHlsl, 16, FullscreenPass.AlphaBlendRgb());
    }

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (!Enabled || broken || appliedThisFrame || cmd->RenderTargetCount < 1) return;
        var dev = Device.Instance();
        if (dev == null || dev->SwapChain == null || cmd->RenderTargets[0].Value != dev->SwapChain->BackBuffer) return;
        appliedThisFrame = true;
        try { RunFrame(); }
        catch (Exception e)
        {
            broken = true;
            Status = "Stopped after an error: " + e.Message;
            Plugin.Log.Error(e, "Ray tracing test");
        }
    }

    public void OnPresent()
    {
        appliedThisFrame = false;
        preparedThisFrame = false;
        Characters.EndFrame();
    }

    /// <summary>
    /// Render thread, right after <see cref="Dx12Bridge.Begin"/> and before the caller sets its own root
    /// signature: once per frame, pose the character, rebuild its BLAS and a TLAS of world + character,
    /// and fold last frame's colour samples into the character's learned colours. Returns the TLAS
    /// address to trace this frame (the static world TLAS if there is no character), or 0 without a world.
    /// </summary>
    public ulong PrepareFrame(ID3D12GraphicsCommandList4* list)
    {
        if (world?.Tlas == null) return 0;
        if (preparedThisFrame) return sceneTlas;
        preparedThisFrame = true;
        CharacterInScene = false;
        sceneTlas = world.Tlas->GetGPUVirtualAddress();
        if (!IncludeCharacter) return sceneTlas;

        // Learned character colours: clear after a gear change, else average in last frame's samples.
        Span<ulong> addr = stackalloc ulong[4];
        Characters.GetAddresses(addr);
        var constants = stackalloc uint[4] { Characters.ConsumeAlbedoReset() ? 1u : 0u, 0, 0, 0 };
        list->SetComputeRootSignature(resolveRootSignature);
        list->SetPipelineState(resolvePipeline);
        list->SetComputeRoot32BitConstants(0, 4, constants, 0);
        list->SetComputeRootUnorderedAccessView(1, addr[3]);
        list->Dispatch((CharacterScene.MaxMeshes + 63) / 64, 1, 1);
        var all = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE.D3D12_RESOURCE_BARRIER_TYPE_UAV };
        list->ResourceBarrier(1, &all);

        if (!Characters.Record(list, out var character)) return sceneTlas;

        // TLAS = every world instance + the character, rebuilt every frame (cheap next to tracing).
        var count = world.Instances.Length + 1;
        if (frameWorld != world || frameInstanceCount != count) CreateFrameTlas(world, count);
        var dst = (D3D12_RAYTRACING_INSTANCE_DESC*)(frameInstancesMapped + (long)Characters.Slot * count * sizeof(D3D12_RAYTRACING_INSTANCE_DESC));
        fixed (D3D12_RAYTRACING_INSTANCE_DESC* src = world.Instances)
            Buffer.MemoryCopy(src, dst, (long)count * sizeof(D3D12_RAYTRACING_INSTANCE_DESC), (long)(count - 1) * sizeof(D3D12_RAYTRACING_INSTANCE_DESC));
        dst[count - 1] = character;
        var inputs = FrameTlasInputs(count);
        inputs.InstanceDescs = frameInstances->GetGPUVirtualAddress() + (ulong)((long)Characters.Slot * count * sizeof(D3D12_RAYTRACING_INSTANCE_DESC));
        var build = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
        {
            DestAccelerationStructureData = frameTlas->GetGPUVirtualAddress(),
            Inputs = inputs,
            ScratchAccelerationStructureData = frameScratch->GetGPUVirtualAddress(),
        };
        list->BuildRaytracingAccelerationStructure(&build, 0, null);
        list->ResourceBarrier(1, &all);
        sceneTlas = frameTlas->GetGPUVirtualAddress();
        CharacterInScene = true;
        return sceneTlas;
    }

    /// <summary>GPU addresses for the character buffers: t13, t14, t15 (root SRVs) and u11 (root UAV).</summary>
    public void GetCharacterAddresses(Span<ulong> a) => Characters.GetAddresses(a);

    private static D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS FrameTlasInputs(int count) => new()
    {
        Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL,
        Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE,
        NumDescs = (uint)count,
        DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY,
    };

    private void CreateFrameTlas(WorldAccel w, int count)
    {
        bridge!.WaitIdle();
        ReleaseFrameTlas();
        var inputs = FrameTlasInputs(count);
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info;
        bridge.Device->GetRaytracingAccelerationStructurePrebuildInfo(&inputs, &info);
        frameTlas = bridge.CreateBuffer(info.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT,
            D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE);
        frameScratch = bridge.CreateBuffer(Math.Max(info.ScratchDataSizeInBytes, 256), D3D12_HEAP_TYPE_DEFAULT,
            D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        frameInstances = bridge.CreateBuffer((ulong)((long)count * sizeof(D3D12_RAYTRACING_INSTANCE_DESC) * Dx12Bridge.SlotCount),
            D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mapped;
        Check(frameInstances->Map(0, null, &mapped), "Map(frame instances)");
        frameInstancesMapped = (byte*)mapped;
        frameWorld = w;
        frameInstanceCount = count;
    }

    private void ReleaseFrameTlas()
    {
        D3DUtil.Release(ref frameTlas);
        D3DUtil.Release(ref frameScratch);
        D3DUtil.Release(ref frameInstances); // releasing also unmaps
        frameInstancesMapped = null;
        frameWorld = null;
        frameInstanceCount = 0;
    }

    /// <summary>The DX12 device, shared with other ray-traced effects (null until first use).</summary>
    public Dx12Bridge? Bridge => bridge;
    /// <summary>The captured world's acceleration structures (null until captured and built).</summary>
    public WorldAccel? World => world;

    /// <summary>Render thread: create the DX12 bridge and test pipelines on first use. False if unavailable.</summary>
    public bool EnsureBridge()
    {
        if (broken) return false;
        if (bridge != null) return bridge.Ready;
        try
        {
            bridge = new Dx12Bridge();
            if (!bridge.Ready) { broken = true; Status = "DX12 bridge failed: " + bridge.Error; return false; }
            CreatePipeline();
            CreateGeometry();
            Characters.Init(bridge);
            return true;
        }
        catch (Exception e)
        {
            broken = true;
            Status = "DX12 setup failed: " + e.Message;
            Plugin.Log.Error(e, "DX12 setup");
            return false;
        }
    }

    /// <summary>Render thread: if a world capture finished (or a rebuild was asked for), build it now (one-time hitch).</summary>
    public void ProcessPendingWorld()
    {
        if (bridge == null || !bridge.Ready) return;
        if (Capture.Completed is { } captured)
        {
            Capture.Completed = null;
            lastCapture = captured;
            BuildWorld(captured);
        }
        else if (RebuildRequested && lastCapture != null)
        {
            RebuildRequested = false;
            BuildWorld(lastCapture);
        }
    }

    private void RunFrame()
    {
        if (!EnsureBridge()) return;
        var rtm = RenderTargetManager.Instance();
        var cam = RenderInfo.GetRenderCamera();
        if (rtm == null || cam == null || rtm->DepthStencil == null || rtm->ToneAdjustSource == null) return;
        var w = rtm->ToneAdjustSource->ActualWidth;
        var h = rtm->ToneAdjustSource->ActualHeight;
        EnsureTextures(w, h);

        // Camera: view -> world (row-vector convention; the view matrix's 4th column reads as 0).
        var v = (Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        if (!Matrix4x4.Invert(v, out var inv)) return;
        var camPos = new Vector3(inv.M41, inv.M42, inv.M43);
        var forward = -Vector3.Normalize(new Vector3(inv.M31, inv.M32, inv.M33)); // the camera looks down view -Z
        if (PlaceRequested)
        {
            PlaceRequested = false;
            cubePosition = camPos + forward * 6f;
            tlasDirty = true;
        }

        // 1. DX11: game distance into the shared texture, then signal.
        var dp = new DistanceParams { P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Near = cam->NearPlane };
        Span<nint> distIn = stackalloc nint[] { FullscreenPass.Srv(rtm->DepthStencil) };
        if (!distancePass.Draw(distanceTex!.View11, distIn, &dp)) { Status = "Distance pass: " + distancePass.Error; return; }
        var ready = bridge!.SignalFromDx11();

        ProcessPendingWorld();
        var useWorld = ShowWorldCheck && world?.Tlas != null;

        // 2. DX12: (re)build acceleration structures if needed, trace, signal.
        if (tlasDirty) { bridge.WaitIdle(); WriteInstance(); }
        var list = bridge.Begin();
        var scene = useWorld ? PrepareFrame(list) : 0;
        if (!blasBuilt) { BuildBlas(list); blasBuilt = true; }
        if (tlasDirty) { BuildTlas(list); tlasDirty = false; }

        var cc = new CameraConstants
        {
            P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Width = w, Height = h,
            Extra = new Vector4(Tolerance, 3000f, 0, 0),
            InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0),
            InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0),
            InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0),
            InvView3 = new Vector4(inv.M41, inv.M42, inv.M43, 1),
        };
        list->SetComputeRootSignature(useWorld ? worldRootSignature : rootSignature);
        list->SetPipelineState(useWorld ? worldPipeline : pipeline);
        var heaps = stackalloc ID3D12DescriptorHeap*[1] { heap };
        list->SetDescriptorHeaps(1, heaps);
        list->SetComputeRoot32BitConstants(0, 24, &cc, 0);
        list->SetComputeRootShaderResourceView(1, useWorld ? scene : tlas->GetGPUVirtualAddress());
        list->SetComputeRootDescriptorTable(2, heap->GetGPUDescriptorHandleForHeapStart());
        if (useWorld)
        {
            for (var i = 0; i < 6; i++) list->SetComputeRootShaderResourceView((uint)(3 + i), world!.PoolAddresses[i]);
            Span<ulong> chr = stackalloc ulong[4];
            Characters.GetAddresses(chr);
            for (var i = 0; i < 3; i++) list->SetComputeRootShaderResourceView((uint)(9 + i), chr[i]);
        }
        list->Dispatch((w + 7) / 8, (h + 7) / 8, 1);
        var done = bridge.Submit(ready);

        // 3. DX11: wait for DX12 on the GPU, then blend the traced image over the scene.
        bridge.WaitInDx11(done);
        Span<nint> compIn = stackalloc nint[] { (nint)outputTex!.View11.Srv };
        var unused = Vector4.Zero; // the pass has a 16-byte constant buffer it doesn't use
        if (!compositePass.Draw(rtm->ToneAdjustSource, compIn, &unused)) { Status = "Composite pass: " + compositePass.Error; return; }
        Status = useWorld
            ? $"Showing world depth check ({world!.InstanceCount} instances, {world.BlasCount} models)."
            : $"Running. Cube at ({cubePosition.X:0.0}, {cubePosition.Y:0.0}, {cubePosition.Z:0.0}).";
    }

    private void BuildWorld(WorldCapture.Result captured)
    {
        var start = DateTime.Now;
        bridge!.WaitIdle();
        // The old world's acceleration structures are about to be freed: anything prepared this frame
        // (the per-frame TLAS, the static TLAS address) refers to them. Prepare again for the new world
        // (tracing a freed TLAS crashes the GPU: "device removed").
        preparedThisFrame = false;
        frameWorld = null;
        world?.Dispose();
        world = new WorldAccel(bridge);
        var list = bridge.Begin();
        world.Build(list, captured, TerrainAtCellCentre);
        bridge.Submit(0);
        bridge.WaitIdle();
        world.FreeTemporaries();
        WorldStatus = $"Built {world.BlasCount} models / {world.InstanceCount} instances on the GPU in {(DateTime.Now - start).TotalSeconds:0.0} s " +
                      $"({captured.Triangles:N0} triangles; capture took {captured.Seconds:0.0} s, {captured.FailedModels} models failed).";
        Plugin.Log.Information("World: " + WorldStatus);
    }

    // ---------------------------------------------------------------- setup

    private void CreatePipeline()
    {
        var bytes = LoadShader("RayTest.cso");
        var device = bridge!.Device;
        fixed (byte* p = bytes)
        {
            ID3D12RootSignature* rs;
            Check(device->CreateRootSignature(0, p, (nuint)bytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rs), "CreateRootSignature");
            rootSignature = rs;
            var psoDesc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
            {
                pRootSignature = rootSignature,
                CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = p, BytecodeLength = (nuint)bytes.Length },
            };
            ID3D12PipelineState* pso;
            Check(device->CreateComputePipelineState(&psoDesc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "CreateComputePipelineState");
            pipeline = pso;
        }
        var worldBytes = LoadShader("WorldCheck.cso"); // its own root signature: adds the world buffers (t5..t10)
        fixed (byte* p = worldBytes)
        {
            ID3D12RootSignature* wrs;
            Check(device->CreateRootSignature(0, p, (nuint)worldBytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&wrs), "CreateRootSignature(world)");
            worldRootSignature = wrs;
            var psoDesc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
            {
                pRootSignature = worldRootSignature,
                CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = p, BytecodeLength = (nuint)worldBytes.Length },
            };
            ID3D12PipelineState* pso;
            Check(device->CreateComputePipelineState(&psoDesc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "CreateComputePipelineState(world)");
            worldPipeline = pso;
        }
        var resolveBytes = LoadShader("CharResolve.cso"); // folds samples into the character's learned colours
        fixed (byte* p = resolveBytes)
        {
            ID3D12RootSignature* rrs;
            Check(device->CreateRootSignature(0, p, (nuint)resolveBytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rrs), "CreateRootSignature(char resolve)");
            resolveRootSignature = rrs;
            var psoDesc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
            {
                pRootSignature = resolveRootSignature,
                CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = p, BytecodeLength = (nuint)resolveBytes.Length },
            };
            ID3D12PipelineState* pso;
            Check(device->CreateComputePipelineState(&psoDesc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "CreateComputePipelineState(char resolve)");
            resolvePipeline = pso;
        }
        var heapDesc = new D3D12_DESCRIPTOR_HEAP_DESC
        {
            Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, NumDescriptors = 2, Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
        };
        ID3D12DescriptorHeap* hp;
        Check(device->CreateDescriptorHeap(&heapDesc, __uuidof<ID3D12DescriptorHeap>(), (void**)&hp), "CreateDescriptorHeap");
        heap = hp;
    }

    private static byte[] LoadShader(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                      ?? throw new FileNotFoundException("Embedded shader missing: " + name);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>A 2 m cube (half-size 1) in its own space; placed in the world by the instance transform.</summary>
    private void CreateGeometry()
    {
        var verts = new float[]
        {
            -1, -1, -1,   1, -1, -1,   1, 1, -1,   -1, 1, -1,   // back (z-)
            -1, -1,  1,   1, -1,  1,   1, 1,  1,   -1, 1,  1,   // front (z+)
        };
        // Two triangles per face, faces in order: -z, +z, -x, +x, -y, +y (the shader colours by face).
        var idx = new ushort[]
        {
            0, 2, 1, 0, 3, 2,   4, 5, 6, 4, 6, 7,   0, 4, 7, 0, 7, 3,
            1, 2, 6, 1, 6, 5,   0, 1, 5, 0, 5, 4,   3, 7, 6, 3, 6, 2,
        };
        vertexBuffer = UploadBuffer(MemoryMarshal.AsBytes<float>(verts));
        indexBuffer = UploadBuffer(MemoryMarshal.AsBytes<ushort>(idx));
        instanceBuffer = bridge!.CreateBuffer((ulong)sizeof(D3D12_RAYTRACING_INSTANCE_DESC), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
    }

    private ID3D12Resource* UploadBuffer(ReadOnlySpan<byte> data)
    {
        var buf = bridge!.CreateBuffer((ulong)data.Length, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mapped;
        Check(buf->Map(0, null, &mapped), "Map");
        data.CopyTo(new Span<byte>(mapped, data.Length));
        buf->Unmap(0, null);
        return buf;
    }

    private D3D12_RAYTRACING_GEOMETRY_DESC CubeGeometry()
    {
        var g = new D3D12_RAYTRACING_GEOMETRY_DESC { Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES, Flags = D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE };
        g.Triangles.VertexBuffer.StartAddress = vertexBuffer->GetGPUVirtualAddress();
        g.Triangles.VertexBuffer.StrideInBytes = 12;
        g.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
        g.Triangles.VertexCount = 8;
        g.Triangles.IndexBuffer = indexBuffer->GetGPUVirtualAddress();
        g.Triangles.IndexFormat = DXGI_FORMAT_R16_UINT;
        g.Triangles.IndexCount = 36;
        return g;
    }

    private void BuildBlas(ID3D12GraphicsCommandList4* list)
    {
        var geometry = CubeGeometry();
        var inputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL,
            Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE,
            NumDescs = 1,
            DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY,
        };
        inputs.pGeometryDescs = &geometry;
        BuildAccelerationStructure(list, &inputs, ref blas, ref blasScratch);
    }

    private void WriteInstance()
    {
        var inst = new D3D12_RAYTRACING_INSTANCE_DESC();
        var t = (float*)&inst; // the 3x4 transform comes first: rows of (x, y, z, translation)
        t[0] = 1; t[3] = cubePosition.X;
        t[5] = 1; t[7] = cubePosition.Y;
        t[10] = 1; t[11] = cubePosition.Z;
        inst.InstanceMask = 0xFF;
        inst.AccelerationStructure = blas != null ? blas->GetGPUVirtualAddress() : 0;
        void* mapped;
        Check(instanceBuffer->Map(0, null, &mapped), "Map(instances)");
        *(D3D12_RAYTRACING_INSTANCE_DESC*)mapped = inst;
        instanceBuffer->Unmap(0, null);
    }

    private void BuildTlas(ID3D12GraphicsCommandList4* list)
    {
        WriteInstance(); // the BLAS address is known now even on the first frame
        var inputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL,
            Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE,
            NumDescs = 1,
            DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY,
        };
        inputs.InstanceDescs = instanceBuffer->GetGPUVirtualAddress();
        BuildAccelerationStructure(list, &inputs, ref tlas, ref tlasScratch);
    }

    private void BuildAccelerationStructure(ID3D12GraphicsCommandList4* list, D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS* inputs,
                                            ref ID3D12Resource* result, ref ID3D12Resource* scratch)
    {
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info;
        bridge!.Device->GetRaytracingAccelerationStructurePrebuildInfo(inputs, &info);
        if (result == null)
            result = bridge.CreateBuffer(info.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT,
                D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE);
        if (scratch == null)
            scratch = bridge.CreateBuffer(info.ScratchDataSizeInBytes, D3D12_HEAP_TYPE_DEFAULT,
                D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        var desc = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
        {
            DestAccelerationStructureData = result->GetGPUVirtualAddress(),
            Inputs = *inputs,
            ScratchAccelerationStructureData = scratch->GetGPUVirtualAddress(),
        };
        list->BuildRaytracingAccelerationStructure(&desc, 0, null);
        var barrier = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV };
        barrier.UAV.pResource = result;
        list->ResourceBarrier(1, &barrier);
    }

    private void EnsureTextures(uint w, uint h)
    {
        if (outputTex != null && outputTex.Width == w && outputTex.Height == h) return;
        bridge!.WaitIdle();
        distanceTex?.Dispose();
        outputTex?.Dispose();
        distanceTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R32_FLOAT, dx12Writes: false);
        outputTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: true);

        var device = bridge.Device;
        var step = device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        var cpu = heap->GetCPUDescriptorHandleForHeapStart();
        var srv = new D3D12_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT_R32_FLOAT, ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D,
            Shader4ComponentMapping = 0x1688, // D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING
        };
        srv.Texture2D.MipLevels = 1;
        device->CreateShaderResourceView(distanceTex.Resource12, &srv, cpu);
        cpu.ptr += step;
        var uav = new D3D12_UNORDERED_ACCESS_VIEW_DESC { Format = DXGI_FORMAT_R16G16B16A16_FLOAT, ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D };
        device->CreateUnorderedAccessView(outputTex.Resource12, null, &uav, cpu);
    }

    private static void Check(TerraFX.Interop.Windows.HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    public void Dispose()
    {
        bridge?.WaitIdle();
        distanceTex?.Dispose();
        outputTex?.Dispose();
        foreach (var r in new[] { (nint)vertexBuffer, (nint)indexBuffer, (nint)blas, (nint)blasScratch, (nint)tlas, (nint)tlasScratch, (nint)instanceBuffer })
            if (r != 0) ((ID3D12Resource*)r)->Release();
        D3DUtil.Release(ref heap);
        D3DUtil.Release(ref pipeline);
        D3DUtil.Release(ref worldPipeline);
        D3DUtil.Release(ref worldRootSignature);
        D3DUtil.Release(ref resolvePipeline);
        D3DUtil.Release(ref resolveRootSignature);
        ReleaseFrameTlas();
        Characters.Dispose();
        world?.Dispose();
        D3DUtil.Release(ref rootSignature);
        distancePass.Dispose();
        compositePass.Dispose();
        bridge?.Dispose();
    }
}
