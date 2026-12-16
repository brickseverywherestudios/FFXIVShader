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
using static TerraFX.Interop.DirectX.D3D12_HEAP_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_BARRIER_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_STATES;
using static TerraFX.Interop.DirectX.D3D12_SRV_DIMENSION;
using static TerraFX.Interop.DirectX.D3D12_UAV_DIMENSION;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// ray-traced sun shadows. The game builds a screen-space sun shadow mask (Unk48) from its
/// shadow cascades and its lighting pass then reads it. At the moment lighting starts (switch to
/// LightDiffuse) the mask is complete and not yet read: we trace our own shadows and write them into it,
/// so the game's own lighting (diffuse and specular) uses them. Per frame:
///  1. DX11: camera distance (characters marked), normals, and a copy of the game's mask; signal.
///  2. DX12 (RtShadow*.hlsl): one ray per pixel towards a random point on the sun's disk -> temporal
///     accumulation -> edge-aware blur -> combine with the game's mask where needed; signal.
///  3. DX11: wait, write the result into Unk48.
/// The sun is where it is drawn (<see cref="SunState.ToVisibleBody"/>; the moon at night), the same as every other
/// effect, not the game's raised shadow light (decided 2026-12-15: low evening sun, long shadows).
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class RtShadowEffect : IDisposable
{
    public RtShadowSettings Settings;
    public string Status { get; private set; } = "Off.";

    private readonly RtScene rt;
    private readonly FullscreenPass maskCopyPass, applyPass;
    private ID3D12RootSignature* rootSignature;
    private ID3D12PipelineState* tracePipeline, temporalPipeline, filterPipeline;
    private ID3D12DescriptorHeap* heap;
    private ID3D12Resource* paramsRing;
    private byte* paramsMapped;
    private Dx12Bridge.SharedTexture? maskTex, outputTex;
    private int inputsGeneration;
    private readonly nint[] internalTex = new nint[5]; // raw, historyA, historyB, filterA, filterB
    private uint texWidth, texHeight;
    private bool broken, done, captureAsked, historyValid;
    private uint frame;
    private WorldAccel? historyWorld;
    private Vector4 prevViewX, prevViewY, prevViewZ;
    private Vector3 prevCamPos;

    private const int ParamsSlotSize = 256;
    private static readonly int LightDiffuseOffset = RenderInfo.OffsetOf("LightDiffuse");
    private static readonly int Unk48Offset = RenderInfo.OffsetOf("Unk48");

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float P11, P22, Width, Height;
        public Vector4 InvView0, InvView1, InvView2, InvView3;
        public Vector4 PrevViewX, PrevViewY, PrevViewZ;
        public Vector3 PrevCamPos; public uint HistoryValid;
        public Vector3 SunDir; public float ConeTan;
        public float MaxDistance; public uint Frame; public float MaxHistory; public uint Flags;
        public float Strength, Samples; public Vector2 Pad;
    }

    private const string CopyHlsl = @"
Texture2D<float4> Src : register(t0);
SamplerState LinearSamp : register(s1);
float4 PSMain(VsOut i) : SV_Target { return Src.SampleLevel(LinearSamp, i.uv, 0).rrrr; }";

    public RtShadowEffect(RtShadowSettings settings, RtScene rt)
    {
        Settings = settings;
        this.rt = rt;
        maskCopyPass = new FullscreenPass("RT shadow mask copy", CopyHlsl, 16, FullscreenPass.WriteAll());
        applyPass = new FullscreenPass("RT shadow apply", CopyHlsl, 16, FullscreenPass.WriteAll());
    }

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (!Settings.Enabled || broken || done || cmd->RenderTargetCount < 1) return;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null || (nint)cmd->RenderTargets[0].Value != (nint)RenderInfo.TextureAt(rtm, LightDiffuseOffset)) return;
        done = true;
        try { Run(rtm); }
        catch (Exception e)
        {
            broken = true;
            Status = "Stopped after an error: " + e.Message;
            Plugin.Log.Error(e, "Ray-traced shadows");
        }
    }

    /// <summary>This frame's copy of the game's own sun-shadow mask (.r, 1 = lit), taken before ours replaces it.
    /// The path tracer uses it for the shadows of characters that aren't in our 3D copy.</summary>
    public Dx12Bridge.SharedTexture? GameMask => GameMaskFresh ? maskTex : null;
    public bool GameMaskFresh { get; private set; }
    /// <summary>Set by the plugin.</summary>
    public PathTracerEffect? PathTraced;

    public void OnPresent()
    {
        done = false;
        GameMaskFresh = false;
        if (!Settings.Enabled && !broken) { Status = "Off."; historyValid = false; }
    }

    private void Run(RenderTargetManager* rtm)
    {
        if (!rt.EnsureBridge()) { Status = "DX12 unavailable: " + rt.Status; return; }
        var bridge = rt.Bridge!;
        if (tracePipeline == null) CreatePipelines(bridge);
        rt.ProcessPendingWorld();
        var world = rt.World;
        if (world?.Tlas == null)
        {
            if (!captureAsked) { captureAsked = true; rt.Capture.Requested = true; }
            Status = "Waiting for the world capture: " + rt.Capture.Status;
            return;
        }
        if (!SunState.Valid) { Status = "No sun direction this frame."; return; }
        var sun = SunState.ToVisibleBody;
        if (sun.Y < -0.05f) { Status = "Sun below the horizon: using the game's shadows."; return; }

        var cam = RenderInfo.GetRenderCamera();
        var depth = rtm->DepthStencil;
        var mask = RenderInfo.TextureAt(rtm, Unk48Offset);
        var fi = rt.GetFrameInputs(rtm);
        if (cam == null || depth == null || mask == null || fi == null || mask->D3D11Texture2D == null)
        { Status = "Skipped: a required texture is missing."; return; }
        var w = depth->ActualWidth;
        var h = depth->ActualHeight;
        EnsureTextures(bridge, w, h, fi);

        var v = (Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        if (!Matrix4x4.Invert(v, out var inv)) return;
        var camPos = new Vector3(inv.M41, inv.M42, inv.M43);
        var viewX = new Vector4(v.M11, v.M21, v.M31, v.M41);
        var viewY = new Vector4(v.M12, v.M22, v.M32, v.M42);
        var viewZ = new Vector4(v.M13, v.M23, v.M33, v.M43);
        var valid = historyValid && historyWorld == world && Vector3.Distance(camPos, prevCamPos) < 10f;

        // 1. DX11 inputs.
        var unused = Vector4.Zero;
        Span<nint> maskIn = stackalloc nint[] { FullscreenPass.Srv(mask) };
        if (!maskCopyPass.Draw(maskTex!.View11, maskIn, &unused)) { Status = "Mask copy: " + maskCopyPass.Error; return; }
        GameMaskFresh = true;
        if (PathTraced?.LightsThePicture == true)
        {
            // The path tracer traces the sun's shadows itself: skip ours (the game's mask stays for its lighting).
            historyValid = false;
            Status = "Skipped: the path tracer casts the sun's shadows.";
            return;
        }
        var ready = bridge.SignalFromDx11();

        // 2. DX12: trace, accumulate, filter.
        var s = Settings;
        var p = new Params
        {
            P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Width = w, Height = h,
            InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0),
            InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0),
            InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0),
            InvView3 = new Vector4(inv.M41, inv.M42, inv.M43, 1),
            PrevViewX = prevViewX, PrevViewY = prevViewY, PrevViewZ = prevViewZ,
            PrevCamPos = prevCamPos, HistoryValid = valid ? 1u : 0,
            SunDir = sun, ConeTan = MathF.Tan(Math.Clamp(s.Softness, 0.01f, 10f) * MathF.PI / 180),
            MaxDistance = Math.Max(10, s.MaxDistance), Frame = frame,
            MaxHistory = PhotoMode.History(Math.Clamp(s.Smoothing, 1, 64), 512), Flags = s.KeepGameShadows ? 1u : 0,
            Strength = Math.Clamp(s.Strength, 0, 1),
            Samples = Math.Clamp(s.RaysPerPixel, 1, 16),
        };
        var list = bridge.Begin();
        var slot = bridge.CurrentSlot;
        var tlasAddress = rt.PrepareFrame(list); // world + posed character (once per frame)
        *(Params*)(paramsMapped + slot * ParamsSlotSize) = p;

        list->SetComputeRootSignature(rootSignature);
        var heaps = stackalloc ID3D12DescriptorHeap*[1] { heap };
        list->SetDescriptorHeaps(1, heaps);
        list->SetComputeRootConstantBufferView(0, paramsRing->GetGPUVirtualAddress() + (ulong)(slot * ParamsSlotSize));
        list->SetComputeRootShaderResourceView(2, tlasAddress);
        list->SetComputeRootDescriptorTable(3, heap->GetGPUDescriptorHandleForHeapStart());
        for (var i = 0; i < 6; i++) list->SetComputeRootShaderResourceView((uint)(4 + i), world.PoolAddresses[i]);
        Span<ulong> chr = stackalloc ulong[4];
        rt.GetCharacterAddresses(chr);
        for (var i = 0; i < 3; i++) list->SetComputeRootShaderResourceView((uint)(10 + i), chr[i]);

        var gx = (w + 7) / 8;
        var gy = (h + 7) / 8;
        var barrier = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV };
        var pass = stackalloc uint[4];
        pass[0] = 0; pass[1] = 1;
        list->SetComputeRoot32BitConstants(1, 4, pass, 0);
        list->SetPipelineState(tracePipeline);
        list->Dispatch(gx, gy, 1);
        list->ResourceBarrier(1, &barrier);
        list->SetPipelineState(temporalPipeline);
        list->Dispatch(gx, gy, 1);
        list->ResourceBarrier(1, &barrier);
        list->SetPipelineState(filterPipeline);
        for (uint it = 0; it < 2; it++)
        {
            pass[0] = it;
            pass[1] = PhotoMode.Converging ? 0u : 1u << (int)it; // photo mode: no blur once converged
            list->SetComputeRoot32BitConstants(1, 4, pass, 0);
            list->Dispatch(gx, gy, 1);
            list->ResourceBarrier(1, &barrier);
        }
        var finished = bridge.Submit(ready);

        // 3. DX11: wait, then our shadows become the game's shadow mask.
        bridge.WaitInDx11(finished);
        Span<nint> applyIn = stackalloc nint[] { (nint)outputTex!.View11.Srv };
        if (!applyPass.Draw(mask, applyIn, &unused)) { Status = "Apply pass: " + applyPass.Error; return; }

        prevViewX = viewX; prevViewY = viewY; prevViewZ = viewZ;
        prevCamPos = camPos;
        historyValid = true;
        historyWorld = world;
        frame++;
        Status = $"Running ({world.InstanceCount} instances{(rt.CharacterInScene ? ", with your character" : "")}{(valid ? "" : ", history reset")}).";
    }

    private static byte[] LoadShader(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                           ?? throw new FileNotFoundException("Embedded shader missing: " + name);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private void CreatePipelines(Dx12Bridge bridge)
    {
        var device = bridge.Device;
        var traceBytes = LoadShader("RtShadow.cso");
        fixed (byte* b = traceBytes)
        {
            ID3D12RootSignature* rs;
            Check(device->CreateRootSignature(0, b, (nuint)traceBytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rs), "CreateRootSignature(RT shadows)");
            rootSignature = rs;
        }
        tracePipeline = CreatePipeline(device, traceBytes, "RT shadow trace");
        temporalPipeline = CreatePipeline(device, LoadShader("RtShadowTemporal.cso"), "RT shadow temporal");
        filterPipeline = CreatePipeline(device, LoadShader("RtShadowFilter.cso"), "RT shadow filter");
        var heapDesc = new D3D12_DESCRIPTOR_HEAP_DESC
        {
            Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, NumDescriptors = 9, Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
        };
        ID3D12DescriptorHeap* hp;
        Check(device->CreateDescriptorHeap(&heapDesc, __uuidof<ID3D12DescriptorHeap>(), (void**)&hp), "CreateDescriptorHeap(RT shadows)");
        heap = hp;
        paramsRing = bridge.CreateBuffer((ulong)(ParamsSlotSize * Dx12Bridge.SlotCount), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mp;
        Check(paramsRing->Map(0, null, &mp), "Map(RT shadow params)");
        paramsMapped = (byte*)mp;
    }

    private ID3D12PipelineState* CreatePipeline(ID3D12Device5* device, byte[] bytes, string what)
    {
        fixed (byte* b = bytes)
        {
            var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
            {
                pRootSignature = rootSignature,
                CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = b, BytecodeLength = (nuint)bytes.Length },
            };
            ID3D12PipelineState* pso;
            Check(device->CreateComputePipelineState(&desc, __uuidof<ID3D12PipelineState>(), (void**)&pso), $"CreateComputePipelineState({what})");
            return pso;
        }
    }

    private void EnsureTextures(Dx12Bridge bridge, uint w, uint h, RtScene.FrameInputs fi)
    {
        if (outputTex != null && texWidth == w && texHeight == h && inputsGeneration == fi.Generation) return;
        bridge.WaitIdle();
        ReleaseTextures();
        historyValid = false;
        texWidth = w;
        texHeight = h;
        inputsGeneration = fi.Generation;
        maskTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false);
        outputTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: true);
        var formats = new[] { DXGI_FORMAT_R32_FLOAT, DXGI_FORMAT_R32G32_FLOAT, DXGI_FORMAT_R32G32_FLOAT, DXGI_FORMAT_R32_FLOAT, DXGI_FORMAT_R32_FLOAT };
        for (var i = 0; i < internalTex.Length; i++) internalTex[i] = (nint)bridge.CreateTexture(w, h, formats[i]);

        // Descriptors: t1..t3, then u0..u5 (u0..u4 internal, u5 the shared output).
        var device = bridge.Device;
        var step = device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        var cpu = heap->GetCPUDescriptorHandleForHeapStart();
        foreach (var t in new[] { fi.Distance, fi.Normals, maskTex })
        {
            var srv = RtScene.SrvDesc(t);
            device->CreateShaderResourceView(t.Resource12, &srv, cpu);
            cpu.ptr += step;
        }
        for (var i = 0; i < internalTex.Length; i++)
        {
            var uav = new D3D12_UNORDERED_ACCESS_VIEW_DESC { Format = formats[i], ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D };
            device->CreateUnorderedAccessView((ID3D12Resource*)internalTex[i], null, &uav, cpu);
            cpu.ptr += step;
        }
        var outUav = new D3D12_UNORDERED_ACCESS_VIEW_DESC { Format = DXGI_FORMAT_R16G16B16A16_FLOAT, ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D };
        device->CreateUnorderedAccessView(outputTex.Resource12, null, &outUav, cpu);
    }

    private void ReleaseTextures()
    {
        foreach (var t in new[] { maskTex, outputTex }) t?.Dispose();
        maskTex = outputTex = null;
        for (var i = 0; i < internalTex.Length; i++)
        {
            if (internalTex[i] != 0) ((ID3D12Resource*)internalTex[i])->Release();
            internalTex[i] = 0;
        }
    }

    private static void Check(TerraFX.Interop.Windows.HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    public void Dispose()
    {
        rt.Bridge?.WaitIdle();
        ReleaseTextures();
        D3DUtil.Release(ref heap);
        D3DUtil.Release(ref tracePipeline);
        D3DUtil.Release(ref temporalPipeline);
        D3DUtil.Release(ref filterPipeline);
        D3DUtil.Release(ref rootSignature);
        D3DUtil.Release(ref paramsRing);
        maskCopyPass.Dispose();
        applyPass.Dispose();
    }
}
