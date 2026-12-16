using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D12_DESCRIPTOR_HEAP_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_DESCRIPTOR_HEAP_TYPE;
using static TerraFX.Interop.DirectX.D3D12_SRV_DIMENSION;
using static TerraFX.Interop.DirectX.D3D12_UAV_DIMENSION;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Diagnostic view: does our copy of the world line up with what the game drew? Traces one camera ray per
/// pixel into <see cref="RtScene"/> and colours it by whether it lands at the game's own distance
/// (Shaders/WorldCheck.hlsl has the colour key). Drawn over the finished scene, just before the UI.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class WorldCheckView : IDisposable
{
    public volatile bool Enabled;
    public volatile float Tolerance = 0.02f;
    public string Status { get; private set; } = "Off.";

    private readonly RtScene rt;
    private readonly FullscreenPass distancePass, compositePass;
    private ID3D12RootSignature* rootSignature;
    private ID3D12PipelineState* pipeline;
    private ID3D12DescriptorHeap* heap;
    private Dx12Bridge.SharedTexture? distanceTex, outputTex;
    private bool broken, appliedThisFrame;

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

    public WorldCheckView(RtScene rt)
    {
        this.rt = rt;
        distancePass = new FullscreenPass("World check distance", DistanceHlsl, sizeof(DistanceParams), FullscreenPass.WriteAll());
        compositePass = new FullscreenPass("World check composite", CompositeHlsl, 16, FullscreenPass.AlphaBlendRgb());
    }

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (!Enabled || broken || appliedThisFrame || cmd->RenderTargetCount < 1) return;
        var dev = Device.Instance();
        if (dev == null || dev->SwapChain == null || cmd->RenderTargets[0].Value != dev->SwapChain->BackBuffer) return;
        appliedThisFrame = true;
        try { Run(); }
        catch (Exception e)
        {
            broken = true;
            Status = "Stopped after an error: " + e.Message;
            Plugin.Log.Error(e, "World check");
        }
    }

    public void OnPresent()
    {
        appliedThisFrame = false;
        if (!Enabled && !broken) Status = "Off.";
    }

    private void Run()
    {
        if (!rt.EnsureBridge()) { Status = "DX12 unavailable: " + rt.Status; return; }
        var bridge = rt.Bridge!;
        rt.ProcessPendingWorld();
        var world = rt.World;
        if (world?.Tlas == null) { Status = "Capture the world first."; return; }
        var rtm = RenderTargetManager.Instance();
        var cam = RenderInfo.GetRenderCamera();
        if (rtm == null || cam == null || rtm->DepthStencil == null || rtm->ToneAdjustSource == null) return;
        if (pipeline == null) CreatePipeline(bridge);
        var w = rtm->ToneAdjustSource->ActualWidth;
        var h = rtm->ToneAdjustSource->ActualHeight;
        EnsureTextures(bridge, w, h);

        // Camera: view -> world (row-vector convention; the view matrix's 4th column reads as 0).
        var v = (Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        if (!Matrix4x4.Invert(v, out var inv)) return;

        // 1. DX11: the game's distance into the shared texture, then signal.
        var dp = new DistanceParams { P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Near = cam->NearPlane };
        Span<nint> distIn = stackalloc nint[] { FullscreenPass.Srv(rtm->DepthStencil) };
        if (!distancePass.Draw(distanceTex!.View11, distIn, &dp)) { Status = "Distance pass: " + distancePass.Error; return; }
        var ready = bridge.SignalFromDx11();

        // 2. DX12: trace and compare.
        var list = bridge.Begin();
        var tlas = rt.PrepareFrame(list);
        var cc = new CameraConstants
        {
            P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Width = w, Height = h,
            Extra = new Vector4(Tolerance, 3000f, 0, 0),
            InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0),
            InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0),
            InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0),
            InvView3 = new Vector4(inv.M41, inv.M42, inv.M43, 1),
        };
        list->SetComputeRootSignature(rootSignature);
        list->SetPipelineState(pipeline);
        var heaps = stackalloc ID3D12DescriptorHeap*[1] { heap };
        list->SetDescriptorHeaps(1, heaps);
        list->SetComputeRoot32BitConstants(0, 24, &cc, 0);
        list->SetComputeRootShaderResourceView(1, tlas);
        list->SetComputeRootDescriptorTable(2, heap->GetGPUDescriptorHandleForHeapStart());
        for (var i = 0; i < 6; i++) list->SetComputeRootShaderResourceView((uint)(3 + i), world.PoolAddresses[i]);
        Span<ulong> chr = stackalloc ulong[4];
        rt.GetCharacterAddresses(chr);
        for (var i = 0; i < 3; i++) list->SetComputeRootShaderResourceView((uint)(9 + i), chr[i]);
        list->SetComputeRootShaderResourceView(12, rt.Characters.CornersAddress);
        list->SetComputeRootShaderResourceView(13, rt.Characters.TexturesAddress);
        Span<ulong> crowd = stackalloc ulong[5];
        rt.Crowd.GetAddresses(crowd);
        for (var i = 0; i < 5; i++) list->SetComputeRootShaderResourceView((uint)(14 + i), crowd[i]);
        list->Dispatch((w + 7) / 8, (h + 7) / 8, 1);
        var done = bridge.Submit(ready);

        // 3. DX11: wait for DX12 on the GPU, then blend the result over the scene.
        bridge.WaitInDx11(done);
        Span<nint> compIn = stackalloc nint[] { (nint)outputTex!.View11.Srv };
        var unused = Vector4.Zero; // the pass has a 16-byte constant buffer it doesn't use
        if (!compositePass.Draw(rtm->ToneAdjustSource, compIn, &unused)) { Status = "Composite pass: " + compositePass.Error; return; }
        Status = $"Showing ({world.InstanceCount} instances, {world.BlasCount} models).";
    }

    private void CreatePipeline(Dx12Bridge bridge)
    {
        var device = bridge.Device;
        var bytes = RtScene.LoadShader("WorldCheck.cso");
        fixed (byte* p = bytes)
        {
            ID3D12RootSignature* rs;
            Check(device->CreateRootSignature(0, p, (nuint)bytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rs), "CreateRootSignature(world check)");
            rootSignature = rs;
            var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
            {
                pRootSignature = rootSignature,
                CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = p, BytecodeLength = (nuint)bytes.Length },
            };
            ID3D12PipelineState* pso;
            Check(device->CreateComputePipelineState(&desc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "CreateComputePipelineState(world check)");
            pipeline = pso;
        }
        var heapDesc = new D3D12_DESCRIPTOR_HEAP_DESC
        {
            Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, NumDescriptors = 2, Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
        };
        ID3D12DescriptorHeap* hp;
        Check(device->CreateDescriptorHeap(&heapDesc, __uuidof<ID3D12DescriptorHeap>(), (void**)&hp), "CreateDescriptorHeap(world check)");
        heap = hp;
    }

    private void EnsureTextures(Dx12Bridge bridge, uint w, uint h)
    {
        if (outputTex != null && outputTex.Width == w && outputTex.Height == h) return;
        bridge.WaitIdle();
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
        rt.Bridge?.WaitIdle();
        distanceTex?.Dispose();
        outputTex?.Dispose();
        D3DUtil.Release(ref heap);
        D3DUtil.Release(ref pipeline);
        D3DUtil.Release(ref rootSignature);
        distancePass.Dispose();
        compositePass.Dispose();
    }
}
