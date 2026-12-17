using System;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.DirectX.D3D12_ELEMENTS_LAYOUT;
using static TerraFX.Interop.DirectX.D3D12_HEAP_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_STATES;
using static TerraFX.Interop.Windows.Windows;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// The ray-traced scene every DX12 effect shares: the DX12 bridge, our copy of the world
/// (<see cref="WorldCapture"/> -> <see cref="WorldAccel"/>), and the player's posed character
/// (<see cref="CharacterScene"/>), joined into one acceleration structure per frame by PrepareFrame.
/// Also the per-pixel data every DX12 effect reads (<see cref="FrameInputs"/>), copied once per frame.
/// Draws nothing itself. Must be disposed after every effect that uses its bridge.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class RtScene : IDisposable
{
    public volatile bool TerrainAtCellCentre;
    private WorldCapture.Result? lastCapture;
    public volatile bool RebuildRequested;
    public WorldCapture Capture { get; } = new();
    public string WorldStatus { get; private set; } = "";
    private WorldAccel? world;
    public string Status { get; private set; } = "Not started.";
    public string BridgeInfo => bridge == null ? "not started" : bridge.Ready ? $"{bridge.AdapterName}, ray tracing tier {bridge.RaytracingTier}" : "failed: " + bridge.Error;

    private Dx12Bridge? bridge;
    private bool broken;

    // ---- Per-frame scene: the captured world plus the posed character (see PrepareFrame).
    /// <summary>Put the local player's character into the ray-traced scene.</summary>
    public volatile bool IncludeCharacter = true;
    public CharacterScene Characters { get; } = new();
    /// <summary>Everyone else.</summary>
    public CrowdScene Crowd { get; } = new();
    private readonly D3D12_RAYTRACING_INSTANCE_DESC[] crowd = new D3D12_RAYTRACING_INSTANCE_DESC[CrowdScene.MaxBodies];
    /// <summary>Trees, bushes and flags near the camera, swaying like the game's.</summary>
    public SwayScene Sway { get; } = new();
    private readonly (int Instance, ulong Blas)[] swaying = new (int, ulong)[128];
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

    // ---- Per-pixel inputs, shared by every DX12 effect (copied from the game once per frame).
    /// <summary>The game's per-pixel data as DX12 textures. Generation changes whenever they are recreated.</summary>
    public sealed class FrameInputs
    {
        /// <summary>R32F: distance from the camera along the view ray; sky = 1e6; NEGATIVE on characters.</summary>
        public Dx12Bridge.SharedTexture Distance = null!;
        /// <summary>gBuffers[4]: smooth world normal * 0.5 + 0.5 (no normal map). Used to start rays off surfaces.</summary>
        public Dx12Bridge.SharedTexture Normals = null!;
        /// <summary>gBuffers[0]: normal WITH the normal map * 0.5 + 0.5 (rgb); material type / 255 (a).</summary>
        public Dx12Bridge.SharedTexture NormalsDetail = null!;
        /// <summary>gBuffers[2]: surface colour, stored as its square root.</summary>
        public Dx12Bridge.SharedTexture Albedo = null!;
        /// <summary>gBuffers[1]: g = roughness, b = metal.</summary>
        public Dx12Bridge.SharedTexture Material = null!;
        public int Generation;
        public void Dispose() { Distance?.Dispose(); Normals?.Dispose(); NormalsDetail?.Dispose(); Albedo?.Dispose(); Material?.Dispose(); }
    }

    // ---- What the reflections effect used to look after: a fresh copy of the world per zone, and the lamps.
    /// <summary>The game's lamps near the camera. Not used yet: milestone 4 of docs/renderer-plan.md.</summary>
    public LightCapture Lamps { get; } = new();
    private uint lastTerritory;
    private DateTime recaptureAt = DateTime.MaxValue;

    /// <summary>Game thread: copy the world again a few seconds after every zone change.</summary>
    public void OnFrameworkUpdate(uint territory, bool wanted)
    {
        Lamps.OnFrameworkUpdate(wanted);
        if (!wanted) return;
        if (territory != lastTerritory)
        {
            lastTerritory = territory;
            recaptureAt = DateTime.Now.AddSeconds(4);   // let the zone finish loading
        }
        if (DateTime.Now < recaptureAt) return;
        recaptureAt = DateTime.MaxValue;
        Capture.Requested = true;
    }

    private FrameInputs? inputs;
    private bool inputsThisFrame;
    private int inputsGeneration;
    private readonly FullscreenPass distancePass = new("Scene distance", DistanceHlsl, 16, FullscreenPass.WriteAll());

    [StructLayout(LayoutKind.Sequential)]
    private struct DistanceParams { public float P11, P22, Near, Pad; }

    /// <summary>
    /// Camera distance per pixel. Characters get a NEGATIVE distance: they aren't in the world copy, so rays
    /// from them must skip it. A character is a pixel whose material type (gBuffers[0].a * 255) is 32..127:
    /// the game's skin, hair and gear shaders write 32 + material, scenery 128 + material (docs/findings.md).
    /// </summary>
    internal const string DistanceHlsl = @"
Texture2D<float> Depth : register(t0);
Texture2D<float4> GBuffer0 : register(t1);
SamplerState PointSamp : register(s0);
cbuffer Params : register(b0) { float P11; float P22; float Near; float Pad; };
float4 PSMain(VsOut i) : SV_Target
{
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    if (d <= 0) return 1e6;                                   // sky
    float dist = Near / d;                                    // reversed-Z, infinite far
    float2 ndc = float2(i.uv.x * 2 - 1, 1 - i.uv.y * 2);
    float len = length(float3(ndc.x * dist / P11, ndc.y * dist / P22, -dist));
    uint type = (uint)(GBuffer0.SampleLevel(PointSamp, i.uv, 0).a * 255 + 0.5);
    return (type >= 32 && type < 128 ? -len : len).xxxx;
}";

    /// <summary>
    /// Render thread: this frame's per-pixel inputs, copied from the game on the first call of the frame (the
    /// G-buffer is complete from the start of lighting on). Call before <see cref="Dx12Bridge.SignalFromDx11"/>.
    /// Null if something is missing.
    /// </summary>
    public FrameInputs? GetFrameInputs(RenderTargetManager* rtm)
    {
        if (inputsThisFrame) return inputs;
        if (!EnsureBridge()) return null;
        var cam = RenderInfo.GetRenderCamera();
        var depth = rtm->DepthStencil;
        var g0 = rtm->GBuffers[0].Value;
        var g1 = rtm->GBuffers[1].Value;
        var g2 = rtm->GBuffers[2].Value;
        var g4 = rtm->GBuffers[4].Value;
        if (cam == null || depth == null || g0 == null || g1 == null || g2 == null || g4 == null ||
            g0->D3D11Texture2D == null || g1->D3D11Texture2D == null || g2->D3D11Texture2D == null || g4->D3D11Texture2D == null) return null;
        uint w = depth->ActualWidth, h = depth->ActualHeight;
        if (inputs == null || inputs.Distance.Width != w || inputs.Distance.Height != h || inputs.Normals.Format != Format(g4) || inputs.NormalsDetail.Format != Format(g0) ||
            inputs.Albedo.Format != Format(g2) || inputs.Material.Format != Format(g1))
        {
            bridge!.WaitIdle();
            inputs?.Dispose();
            inputs = new FrameInputs
            {
                Distance = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R32_FLOAT, dx12Writes: false),
                Normals = bridge.CreateSharedTexture(w, h, Format(g4), dx12Writes: false),
                NormalsDetail = bridge.CreateSharedTexture(w, h, Format(g0), dx12Writes: false),
                Albedo = bridge.CreateSharedTexture(w, h, Format(g2), dx12Writes: false),
                Material = bridge.CreateSharedTexture(w, h, Format(g1), dx12Writes: false),
                Generation = ++inputsGeneration,
            };
        }
        var dp = new DistanceParams { P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Near = cam->NearPlane };
        Span<nint> distIn = stackalloc nint[] { FullscreenPass.Srv(depth), FullscreenPass.Srv(g0) };
        if (!distancePass.Draw(inputs.Distance.View11, distIn, &dp)) { Status = "Distance pass: " + distancePass.Error; return null; }
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try
        {
            ctx->CopyResource((ID3D11Resource*)inputs.Normals.View11.Texture, (ID3D11Resource*)g4->D3D11Texture2D);
            ctx->CopyResource((ID3D11Resource*)inputs.NormalsDetail.View11.Texture, (ID3D11Resource*)g0->D3D11Texture2D);
            ctx->CopyResource((ID3D11Resource*)inputs.Albedo.View11.Texture, (ID3D11Resource*)g2->D3D11Texture2D);
            ctx->CopyResource((ID3D11Resource*)inputs.Material.View11.Texture, (ID3D11Resource*)g1->D3D11Texture2D);
        }
        finally { ctx->Release(); dev->Release(); }
        inputsThisFrame = true;
        return inputs;
    }

    private static DXGI_FORMAT Format(GameTexture* tex)
    {
        D3D11_TEXTURE2D_DESC d;
        ((ID3D11Texture2D*)tex->D3D11Texture2D)->GetDesc(&d);
        return d.Format;
    }

    /// <summary>A shader view description for one of the shared inputs.</summary>
    public static D3D12_SHADER_RESOURCE_VIEW_DESC SrvDesc(Dx12Bridge.SharedTexture t)
    {
        var srv = new D3D12_SHADER_RESOURCE_VIEW_DESC
        {
            Format = t.Format, ViewDimension = D3D12_SRV_DIMENSION.D3D12_SRV_DIMENSION_TEXTURE2D,
            Shader4ComponentMapping = 0x1688, // D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING
        };
        srv.Texture2D.MipLevels = 1;
        return srv;
    }

    public void OnPresent()
    {
        inputsThisFrame = false;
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

        bool hasPlayer;
        int others, swayed;
        D3D12_RAYTRACING_INSTANCE_DESC character;
        using (FrameProfiler.Scope("my character and hair")) hasPlayer = Characters.Record(list, out character);
        using (FrameProfiler.Scope("others")) others = Crowd.Record(list, crowd);
        using (FrameProfiler.Scope("swaying trees")) swayed = Sway.Record(list, world, swaying);
        if (!hasPlayer && others == 0 && swayed == 0) return sceneTlas;

        using var tree = FrameProfiler.Scope("scene tree (copy + build)");
        // TLAS = every world instance + the character, rebuilt every frame (cheap next to tracing).
        var worldCount = world.Instances.Length;
        var room = worldCount + 2 + CrowdScene.MaxBodies;
        if (frameWorld != world || frameInstanceCount != room) CreateFrameTlas(world, room);
        var slotAt = (long)bridge!.CurrentSlot * room * sizeof(D3D12_RAYTRACING_INSTANCE_DESC);
        var dst = (D3D12_RAYTRACING_INSTANCE_DESC*)(frameInstancesMapped + slotAt);
        fixed (D3D12_RAYTRACING_INSTANCE_DESC* src = world.Instances)
            Buffer.MemoryCopy(src, dst, (long)room * sizeof(D3D12_RAYTRACING_INSTANCE_DESC), (long)worldCount * sizeof(D3D12_RAYTRACING_INSTANCE_DESC));
        for (var i = 0; i < swayed; i++) dst[swaying[i].Instance].AccelerationStructure = swaying[i].Blas;
        var count = worldCount;
        if (hasPlayer) dst[count++] = character;
        if (hasPlayer && Characters.StrandsInScene) dst[count++] = Characters.StrandInstance;
        for (var i = 0; i < others; i++) dst[count++] = crowd[i];
        var inputs = FrameTlasInputs(count);
        inputs.InstanceDescs = frameInstances->GetGPUVirtualAddress() + (ulong)slotAt;
        var build = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
        {
            DestAccelerationStructureData = frameTlas->GetGPUVirtualAddress(),
            Inputs = inputs,
            ScratchAccelerationStructureData = frameScratch->GetGPUVirtualAddress(),
        };
        list->BuildRaytracingAccelerationStructure(&build, 0, null);
        list->ResourceBarrier(1, &all);
        GpuTimes.Mark(list, "scene tree");
        sceneTlas = frameTlas->GetGPUVirtualAddress();
        CharacterInScene = hasPlayer;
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

    /// <summary>Render thread: create the DX12 bridge on first use. False if unavailable.</summary>
    public bool EnsureBridge()
    {
        if (broken) return false;
        if (bridge != null) return bridge.Ready;
        try
        {
            bridge = new Dx12Bridge();
            if (!bridge.Ready) { broken = true; Status = "DX12 bridge failed: " + bridge.Error; return false; }
            CreatePipeline();
            Characters.Init(bridge);
            Crowd.Init(bridge);
            Sway.Init(bridge);
            Status = "Ready.";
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
        var device = bridge!.Device;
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
    }

    internal static byte[] LoadShader(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                      ?? throw new FileNotFoundException("Embedded shader missing: " + name);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static void Check(TerraFX.Interop.Windows.HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    public void Dispose()
    {
        bridge?.WaitIdle();
        D3DUtil.Release(ref resolvePipeline);
        D3DUtil.Release(ref resolveRootSignature);
        ReleaseFrameTlas();
        inputs?.Dispose();
        distancePass.Dispose();
        Characters.Dispose();
        Crowd.Dispose();
        Sway.Dispose();
        Lamps.Dispose();
        world?.Dispose();
        bridge?.Dispose();
    }
}
