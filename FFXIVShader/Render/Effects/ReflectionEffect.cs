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
using static TerraFX.Interop.DirectX.D3D12_SRV_DIMENSION;
using static TerraFX.Interop.DirectX.D3D12_UAV_DIMENSION;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// ray-traced reflections (DX12, against the captured world). Runs where the HDR scene is
/// complete and the game's bloom/exposure is about to start (same moment as the atmosphere, and
/// before it, so the haze also covers reflections):
///  1. DX11: per-pixel camera distance, plus copies of the game's normals (gBuffers[4]) and HDR scene
///     (Unk68), into shared textures; signal.
///  2. DX12: Reflect.hlsl traces one mirror ray per pixel against the world; signal.
///  3. DX11: wait (on the GPU), then blend the reflections into the HDR scene by their Fresnel weight.
/// Uses the DX12 bridge and captured world owned by <see cref="RtScene"/>; asks for a world
/// capture on first use and after zone changes.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class ReflectionEffect : IDisposable
{
    public ReflectionSettings Settings;
    public string Status { get; private set; } = "Off.";
    public LightCapture Lights { get; } = new();
    /// <summary>When its result lit this frame, ordinary reflections are skipped (its shine has them); water and rain stay.</summary>
    public PathTracerEffect? PathTraced;

    private readonly RtScene rt;
    private readonly FullscreenPass compositePass;
    private ID3D12RootSignature* rootSignature;
    private ID3D12PipelineState* pipeline;
    private ID3D12PipelineState* resolvePipeline;
    // Per-frame upload rings (one slot per bridge frame slot, so the GPU is never still reading what we overwrite).
    private ID3D12Resource* paramsRing;
    private ID3D12Resource* lightsRing;
    private byte* paramsMapped;
    private byte* lightsMapped;
    private ID3D12Resource* stats; // GPU-only: brightness-match sums and scale
    private const int ParamsSlotSize = 512;
    private static readonly int LightsSlotSize = LightCapture.MaxLights * sizeof(LightCapture.GpuLight);
    private ID3D12DescriptorHeap* heap;
    private Dx12Bridge.SharedTexture? sceneTex, sunTex, outputTex;
    private int inputsGeneration = -1;
    private readonly FullscreenPass sunPass;
    private readonly SunShadow sun;
    private bool broken, lightingSeen, transparentSeen, done;
    private bool captureAsked;
    private uint lastTerritory;
    private DateTime recaptureAt = DateTime.MaxValue;

    private static readonly int LightDiffuseOffset = RenderInfo.OffsetOf("LightDiffuse");
    private static readonly int UnkE0Offset = RenderInfo.OffsetOf("UnkE0");
    private static readonly int Unk260Offset = RenderInfo.OffsetOf("Unk260");
    private static readonly int Unk68Offset = RenderInfo.OffsetOf("Unk68");

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float P11, P22, Width, Height;
        public float Strength, F0, FloorsOnly, MaxDistance;
        public Vector4 InvView0, InvView1, InvView2, InvView3;
        public Vector4 ViewX, ViewY, ViewZ;
        public float SunStrength, AmbientStrength, SkyBrightness; public uint LightCount;
        public float LocalLightStrength, EmissiveStrength, SeamWidth; public uint Flags;
        public float Wetness, Time, PuddleAmount, WaterStrength;
        public float Rain; public uint Frame, RoughChannel; public float RoughScale;
        public Vector4 PrevViewX, PrevViewY, PrevViewZ;
        public Vector3 PrevCamPos; public uint HistoryValid; // 0 = no history, else the longest history in frames
    }

    // Glossy reflections: temporal history (re-projected by surface) and per-frame randomness.
    private uint frame;
    private bool historyValid;
    private WorldAccel? historyWorld;
    private Vector4 prevViewX, prevViewY, prevViewZ;
    private Vector3 prevCamPos;
    private ID3D12PipelineState* temporalPipeline, filterPipeline;
    private readonly nint[] internalTex = new nint[6]; // raw, historyA, historyB, infoA, infoB, roughness

    // Rain wetness, eased in and out (ground soaks in ~20 s, dries in ~90 s).
    private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    private double lastTime;
    private float wetness;
    public float Wetness => wetness;
    public float RainNow { get; private set; }

    private float UpdateWetness()
    {
        var now = clock.Elapsed.TotalSeconds;
        var dt = (float)Math.Clamp(now - lastTime, 0, 1);
        lastTime = now;
        RainNow = WeatherClouds.ReadRain();
        var target = Math.Max(Settings.WetWhenRaining && RainNow > 0.01f ? Math.Max(RainNow, 0.6f) : 0, Math.Clamp(Settings.ManualWetness, 0, 1));
        wetness = target > wetness ? Math.Min(target, wetness + dt / 20f) : Math.Max(target, wetness - dt / 90f);
        if (Settings.ManualWetness > 0 && target >= wetness) wetness = Math.Max(wetness, Math.Clamp(Settings.ManualWetness, 0, 1));
        return wetness;
    }

    // Writes the sun into a 1x1 texture for the DX12 side: xyz = direction towards it (world space; the sun as
    // drawn, the moon at night: SunState.ToVisibleBody), w = 1 when there is an outdoor sun.
    internal const string SunHlsl = @"
cbuffer Params : register(b0) { float4 Sun; };
float4 PSMain(VsOut i) : SV_Target { return Sun.w > 0.5 ? Sun : float4(0, 1, 0, 0); }";

    /// <summary>The constants for <see cref="SunHlsl"/> (16 bytes).</summary>
    internal static Vector4 SunConstants() => new(SunState.ToVisibleBody, SunState.Valid && SunState.Outdoors ? 1 : 0);

    private const string CompositeHlsl = @"
Texture2D<float4> Reflection : register(t0);
SamplerState PointSamp : register(s0);
float4 PSMain(VsOut i) : SV_Target { return Reflection.SampleLevel(PointSamp, i.uv, 0); }";

    public ReflectionEffect(ReflectionSettings settings, RtScene rt, SunShadow sun)
    {
        Settings = settings;
        this.rt = rt;
        this.sun = sun;
        sunPass = new FullscreenPass("Reflection sun", SunHlsl, 16, FullscreenPass.WriteAll());
        compositePass = new FullscreenPass("Reflection composite", CompositeHlsl, 16, FullscreenPass.AlphaBlendRgb());
    }

    /// <summary>Game thread: refresh the local lights; re-capture the world a few seconds after a zone change.</summary>
    /// <param name="anyRayTracing">True if any ray-traced effect (reflections, GI) is on: lights and the world must stay current.</param>
    public void OnFrameworkUpdate(uint territory, bool anyRayTracing)
    {
        Lights.OnFrameworkUpdate(anyRayTracing);
        if (!anyRayTracing) return;
        if (territory != lastTerritory)
        {
            lastTerritory = territory;
            recaptureAt = DateTime.Now.AddSeconds(4); // let the zone finish loading
        }
        if (DateTime.Now >= recaptureAt)
        {
            recaptureAt = DateTime.MaxValue;
            rt.Capture.Requested = true;
        }
    }

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (!Settings.Enabled || broken || done || cmd->RenderTargetCount < 1) return;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var target = (nint)cmd->RenderTargets[0].Value;
        if (target == (nint)RenderInfo.TextureAt(rtm, LightDiffuseOffset)) lightingSeen = true;
        if (lightingSeen && target == (nint)RenderInfo.TextureAt(rtm, UnkE0Offset)) transparentSeen = true;
        if (!transparentSeen || target != (nint)RenderInfo.TextureAt(rtm, Unk260Offset)) return;

        done = true;
        try { Run(rtm); }
        catch (Exception e)
        {
            broken = true;
            Status = "Stopped after an error: " + e.Message;
            Plugin.Log.Error(e, "Ray-traced reflections");
        }
    }

    public void OnPresent()
    {
        lightingSeen = transparentSeen = done = false;
        if (!Settings.Enabled && !broken) Status = "Off.";
    }

    private void Run(RenderTargetManager* rtm)
    {
        if (!rt.EnsureBridge()) { Status = "DX12 unavailable: " + rt.Status; return; }
        var bridge = rt.Bridge!;
        if (pipeline == null) CreatePipeline(bridge);
        rt.ProcessPendingWorld();
        if (rt.World?.Tlas == null)
        {
            if (!captureAsked) { captureAsked = true; rt.Capture.Requested = true; }
            Status = "Waiting for the world capture: " + rt.Capture.Status;
            return;
        }

        var cam = RenderInfo.GetRenderCamera();
        var depth = rtm->DepthStencil;
        var scene = RenderInfo.TextureAt(rtm, Unk68Offset);
        var fi = rt.GetFrameInputs(rtm);
        if (cam == null || depth == null || scene == null || fi == null || scene->D3D11Texture2D == null)
        { Status = "Skipped: a required texture is missing."; return; }
        var w = scene->ActualWidth;
        var h = scene->ActualHeight;
        EnsureTextures(bridge, w, h, Format(scene), fi);

        // Camera matrices: view (world -> view) and its inverse, row-vector convention.
        var v = (Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        if (!Matrix4x4.Invert(v, out var inv)) return;

        // 1. DX11 inputs.
        CopyInto(sceneTex!, scene);
        var sp = SunConstants();
        if (!sunPass.Draw(sunTex!.View11, ReadOnlySpan<nint>.Empty, &sp)) { Status = "Sun pass: " + sunPass.Error; return; }
        var ready = bridge.SignalFromDx11();

        // 2. DX12 trace.
        var s = Settings;
        var p = new Params
        {
            P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Width = w, Height = h,
            Strength = PathTraced?.AppliedThisFrame == true ? 0 : Math.Max(0, s.Strength), F0 = Math.Clamp(s.F0, 0, 1), FloorsOnly = s.FloorsOnly ? 1 : 0,
            MaxDistance = Math.Max(10, s.MaxDistance),
            InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0),
            InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0),
            InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0),
            InvView3 = new Vector4(inv.M41, inv.M42, inv.M43, 1),
            ViewX = new Vector4(v.M11, v.M21, v.M31, v.M41),
            ViewY = new Vector4(v.M12, v.M22, v.M32, v.M42),
            ViewZ = new Vector4(v.M13, v.M23, v.M33, v.M43),
            SunStrength = Math.Max(0, s.SunStrength),
            AmbientStrength = Math.Max(0, s.AmbientStrength),
            SkyBrightness = Math.Max(0, s.SkyBrightness),
            LocalLightStrength = Math.Max(0, s.LocalLightStrength),
            EmissiveStrength = Math.Max(0, s.EmissiveStrength),
            SeamWidth = Math.Clamp(s.SeamWidth, 0, 0.5f),
            Flags = (s.ForceTraced ? 1u : 0) | (s.AutoMatch ? 2u : 0) | (s.LightShadows ? 4u : 0) |
                    (s.Glossy ? 16u : 0) | (s.DebugWater ? 32u : 0) | (s.DebugRoughness ? 64u : 0) | (s.InvertRoughness ? 128u : 0),
            Wetness = UpdateWetness(),
            Time = (float)clock.Elapsed.TotalSeconds,
            PuddleAmount = Math.Clamp(s.PuddleAmount, 0, 1),
            WaterStrength = Math.Max(0, s.WaterStrength),
        };
        p.Rain = RainNow;
        var camPos = new Vector3(inv.M41, inv.M42, inv.M43);
        var valid = historyValid && historyWorld == rt.World && Vector3.Distance(camPos, prevCamPos) < 10f;
        p.Frame = frame;
        p.RoughChannel = (uint)Math.Clamp(s.RoughnessChannel, 0, 3);
        p.RoughScale = Math.Max(0, s.RoughnessScale);
        p.PrevViewX = prevViewX; p.PrevViewY = prevViewY; p.PrevViewZ = prevViewZ;
        p.PrevCamPos = prevCamPos;
        p.HistoryValid = valid ? (uint)PhotoMode.History(24, 512) : 0;
        var list = bridge.Begin();
        var slot = bridge.CurrentSlot; // its previous GPU work is finished: safe to overwrite this slot
        var tlasAddress = rt.PrepareFrame(list); // world + posed character (once per frame)
        if (rt.CharacterInScene) p.Flags |= 8;

        var lights = Lights.Lights;
        p.LightCount = (uint)Math.Min(lights.Length, LightCapture.MaxLights);
        fixed (LightCapture.GpuLight* src = lights)
            Buffer.MemoryCopy(src, lightsMapped + slot * LightsSlotSize, LightsSlotSize, p.LightCount * (long)sizeof(LightCapture.GpuLight));
        *(Params*)(paramsMapped + slot * ParamsSlotSize) = p;

        list->SetComputeRootSignature(rootSignature);
        var heaps = stackalloc ID3D12DescriptorHeap*[1] { heap };
        list->SetDescriptorHeaps(1, heaps);
        list->SetComputeRootConstantBufferView(0, paramsRing->GetGPUVirtualAddress() + (ulong)(slot * ParamsSlotSize));
        list->SetComputeRootShaderResourceView(1, tlasAddress);
        list->SetComputeRootDescriptorTable(2, heap->GetGPUDescriptorHandleForHeapStart());
        for (var i = 0; i < 6; i++) list->SetComputeRootShaderResourceView((uint)(3 + i), rt.World.PoolAddresses[i]);
        list->SetComputeRootShaderResourceView(9, lightsRing->GetGPUVirtualAddress() + (ulong)(slot * LightsSlotSize));
        list->SetComputeRootUnorderedAccessView(10, stats->GetGPUVirtualAddress());
        Span<ulong> chr = stackalloc ulong[4];
        rt.GetCharacterAddresses(chr);
        for (var i = 0; i < 3; i++) list->SetComputeRootShaderResourceView((uint)(11 + i), chr[i]);
        list->SetComputeRootUnorderedAccessView(14, chr[3]);

        // Brightness match: turn last frame's sums into this frame's scale, then trace.
        list->SetPipelineState(resolvePipeline);
        list->Dispatch(1, 1, 1);
        var statsBarrier = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE.D3D12_RESOURCE_BARRIER_TYPE_UAV };
        statsBarrier.UAV.pResource = stats;
        list->ResourceBarrier(1, &statsBarrier);
        var all = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE.D3D12_RESOURCE_BARRIER_TYPE_UAV };
        list->SetPipelineState(pipeline);
        list->Dispatch((w + 7) / 8, (h + 7) / 8, 1);
        list->ResourceBarrier(1, &all);
        list->SetPipelineState(temporalPipeline);
        list->Dispatch((w + 7) / 8, (h + 7) / 8, 1);
        list->ResourceBarrier(1, &all);
        list->SetPipelineState(filterPipeline);
        list->Dispatch((w + 7) / 8, (h + 7) / 8, 1);
        var finished = bridge.Submit(ready);
        prevViewX = p.ViewX; prevViewY = p.ViewY; prevViewZ = p.ViewZ;
        prevCamPos = camPos;
        historyValid = true;
        historyWorld = rt.World;
        frame++;

        // 3. DX11: wait for the trace, blend into the HDR scene.
        bridge.WaitInDx11(finished);
        Span<nint> compIn = stackalloc nint[] { (nint)outputTex!.View11.Srv };
        var unused = Vector4.Zero;
        if (!compositePass.Draw(scene, compIn, &unused)) { Status = "Composite pass: " + compositePass.Error; return; }
        Status = $"Running ({rt.World.InstanceCount} instances, {p.LightCount} local lights{(rt.CharacterInScene ? ", with your character" : "")}).";
    }

    private static DXGI_FORMAT Format(GameTexture* tex)
    {
        D3D11_TEXTURE2D_DESC d;
        ((ID3D11Texture2D*)tex->D3D11Texture2D)->GetDesc(&d);
        return d.Format;
    }

    private void CopyInto(Dx12Bridge.SharedTexture dst, GameTexture* src)
    {
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try { ctx->CopyResource((ID3D11Resource*)dst.View11.Texture, (ID3D11Resource*)src->D3D11Texture2D); }
        finally { ctx->Release(); dev->Release(); }
    }

    private static byte[] LoadShader(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                           ?? throw new FileNotFoundException("Embedded shader missing: " + name);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private void CreatePipeline(Dx12Bridge bridge)
    {
        var bytes = LoadShader("Reflect.cso");
        var device = bridge.Device;
        fixed (byte* b = bytes)
        {
            ID3D12RootSignature* rs;
            Check(device->CreateRootSignature(0, b, (nuint)bytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rs), "CreateRootSignature(reflect)");
            rootSignature = rs;
            var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
            {
                pRootSignature = rootSignature,
                CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = b, BytecodeLength = (nuint)bytes.Length },
            };
            ID3D12PipelineState* pso;
            Check(device->CreateComputePipelineState(&desc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "CreateComputePipelineState(reflect)");
            pipeline = pso;
        }
        temporalPipeline = CreateExtraPipeline(device, LoadShader("ReflectTemporal.cso"), "reflect temporal");
        filterPipeline = CreateExtraPipeline(device, LoadShader("ReflectFilter.cso"), "reflect filter");
        var resolveBytes = LoadShader("ReflectResolve.cso"); // same root signature
        fixed (byte* b = resolveBytes)
        {
            var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
            {
                pRootSignature = rootSignature,
                CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = b, BytecodeLength = (nuint)resolveBytes.Length },
            };
            ID3D12PipelineState* pso;
            Check(device->CreateComputePipelineState(&desc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "CreateComputePipelineState(resolve)");
            resolvePipeline = pso;
        }

        // Per-frame upload rings, mapped for good; the stats buffer lives in GPU memory.
        paramsRing = bridge.CreateBuffer((ulong)(ParamsSlotSize * Dx12Bridge.SlotCount), D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_UPLOAD,
            D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_GENERIC_READ);
        lightsRing = bridge.CreateBuffer((ulong)(LightsSlotSize * Dx12Bridge.SlotCount), D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_UPLOAD,
            D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mp, ml;
        Check(paramsRing->Map(0, null, &mp), "Map(params)");
        Check(lightsRing->Map(0, null, &ml), "Map(lights)");
        paramsMapped = (byte*)mp;
        lightsMapped = (byte*)ml;
        stats = bridge.CreateBuffer(256, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_DEFAULT,
            D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        var heapDesc = new D3D12_DESCRIPTOR_HEAP_DESC
        {
            Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, NumDescriptors = 13, Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
        };
        ID3D12DescriptorHeap* hp;
        Check(device->CreateDescriptorHeap(&heapDesc, __uuidof<ID3D12DescriptorHeap>(), (void**)&hp), "CreateDescriptorHeap(reflect)");
        heap = hp;
    }

    private ID3D12PipelineState* CreateExtraPipeline(ID3D12Device5* device, byte[] bytes, string what)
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

    private void ReleaseInternal()
    {
        for (var i = 0; i < internalTex.Length; i++)
        {
            if (internalTex[i] != 0) ((ID3D12Resource*)internalTex[i])->Release();
            internalTex[i] = 0;
        }
    }

    private void EnsureTextures(Dx12Bridge bridge, uint w, uint h, DXGI_FORMAT sceneFormat, RtScene.FrameInputs fi)
    {
        if (outputTex != null && outputTex.Width == w && outputTex.Height == h && sceneTex!.Format == sceneFormat &&
            inputsGeneration == fi.Generation) return;
        bridge.WaitIdle();
        foreach (var t in new[] { sceneTex, sunTex, outputTex }) t?.Dispose();
        ReleaseInternal();
        historyValid = false;
        inputsGeneration = fi.Generation;
        sunTex = bridge.CreateSharedTexture(1, 1, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false); // DX12-created RGBA32F fails to open in DX11 (0x80070057), tested
        sceneTex = bridge.CreateSharedTexture(w, h, sceneFormat, dx12Writes: false);
        outputTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: true);

        var device = bridge.Device;
        var step = device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        var cpu = heap->GetCPUDescriptorHandleForHeapStart();
        foreach (var t in new[] { fi.Distance, fi.Normals, sceneTex, sunTex })
        {
            var srv = RtScene.SrvDesc(t);
            device->CreateShaderResourceView(t.Resource12, &srv, cpu);
            cpu.ptr += step;
        }
        var uav = new D3D12_UNORDERED_ACCESS_VIEW_DESC { Format = DXGI_FORMAT_R16G16B16A16_FLOAT, ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D };
        device->CreateUnorderedAccessView(outputTex.Resource12, null, &uav, cpu);
        cpu.ptr += step;
        var albedoSrv = RtScene.SrvDesc(fi.Albedo);
        device->CreateShaderResourceView(fi.Albedo.Resource12, &albedoSrv, cpu);     // t12, after the UAV in the table
        cpu.ptr += step;
        var materialSrv = RtScene.SrvDesc(fi.Material);
        device->CreateShaderResourceView(fi.Material.Resource12, &materialSrv, cpu); // t16
        cpu.ptr += step;
        // u2..u7: raw, history A/B, info A/B, roughness.
        var formats = new[]
        {
            DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT,
            DXGI_FORMAT_R32G32_FLOAT, DXGI_FORMAT_R32G32_FLOAT, DXGI_FORMAT_R32_FLOAT,
        };
        for (var i = 0; i < internalTex.Length; i++)
        {
            internalTex[i] = (nint)bridge.CreateTexture(w, h, formats[i]);
            var u = new D3D12_UNORDERED_ACCESS_VIEW_DESC { Format = formats[i], ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D };
            device->CreateUnorderedAccessView((ID3D12Resource*)internalTex[i], null, &u, cpu);
            cpu.ptr += step;
        }
    }

    private static void Check(TerraFX.Interop.Windows.HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    public void Dispose()
    {
        rt.Bridge?.WaitIdle();
        foreach (var t in new[] { sceneTex, sunTex, outputTex }) t?.Dispose();
        ReleaseInternal();
        D3DUtil.Release(ref temporalPipeline);
        D3DUtil.Release(ref filterPipeline);
        sunPass.Dispose();
        D3DUtil.Release(ref heap);
        D3DUtil.Release(ref pipeline);
        D3DUtil.Release(ref resolvePipeline);
        D3DUtil.Release(ref paramsRing);   // releasing also unmaps
        D3DUtil.Release(ref lightsRing);
        D3DUtil.Release(ref stats);
        D3DUtil.Release(ref rootSignature);
        compositePass.Dispose();
    }
}
