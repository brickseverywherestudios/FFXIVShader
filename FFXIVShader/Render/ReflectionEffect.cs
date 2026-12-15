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
/// Effect #4: ray-traced reflections (DX12, against the captured world). Runs where the HDR scene is
/// complete and the game's bloom/exposure is about to start (same moment as the atmosphere, and
/// before it, so the haze also covers reflections):
///  1. DX11: per-pixel camera distance, plus copies of the game's normals (gBuffers[4]) and HDR scene
///     (Unk68), into shared textures; signal.
///  2. DX12: Reflect.hlsl traces one mirror ray per pixel against the world; signal.
///  3. DX11: wait (on the GPU), then blend the reflections into the HDR scene by their Fresnel weight.
/// Uses the DX12 bridge and captured world owned by <see cref="RayTestEffect"/>; asks for a world
/// capture on first use and after zone changes.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class ReflectionEffect : IDisposable
{
    public ReflectionSettings Settings;
    public string Status { get; private set; } = "Off.";
    public LightCapture Lights { get; } = new();

    private readonly RayTestEffect rt;
    private readonly FullscreenPass distancePass, compositePass;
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
    private Dx12Bridge.SharedTexture? distanceTex, normalsTex, sceneTex, sunTex, outputTex, albedoTex;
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
    private Dx12Bridge.SharedTexture? materialTex;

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
        var env = FFXIVClientStructs.FFXIV.Client.Graphics.Environment.EnvManager.Instance();
        RainNow = env != null ? Math.Clamp(env->EnvState.Rain, 0, 1) : 0;
        var target = Math.Max(Settings.WetWhenRaining && RainNow > 0.01f ? Math.Max(RainNow, 0.6f) : 0, Math.Clamp(Settings.ManualWetness, 0, 1));
        wetness = target > wetness ? Math.Min(target, wetness + dt / 20f) : Math.Max(target, wetness - dt / 90f);
        if (Settings.ManualWetness > 0 && target >= wetness) wetness = Math.Max(wetness, Math.Clamp(Settings.ManualWetness, 0, 1));
        return wetness;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SunParams { public Vector4 InvView0, InvView1, InvView2, Valid; }

    // Writes the sun direction (world space) into a 1x1 texture for the DX12 side. The direction only
    // exists on the GPU: in the game's shadow constants, copied every frame by SunShadow (bound as b6).
    internal const string SunHlsl = @"
cbuffer Params : register(b0) { float4 InvView0; float4 InvView1; float4 InvView2; float4 Valid; };
cbuffer SunData : register(b6) { float4 SunRows[32]; };
float4 PSMain(VsOut i) : SV_Target
{
    if (Valid.x < 0.5) return float4(0, 1, 0, 0);
    float3 v = normalize(SunRows[1].xyz);
    return float4(normalize(v.x * InvView0.xyz + v.y * InvView1.xyz + v.z * InvView2.xyz), 1);
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct DistanceParams { public float P11, P22, Near, Pad; }

    // Like RayTestEffect.DistanceHlsl, but character pixels get a NEGATIVE distance so they don't reflect:
    // characters aren't in the world copy, and gBuffers[3] is black exactly on characters.
    internal const string DistanceHlsl = @"
Texture2D<float> Depth : register(t0);
Texture2D<float4> MaterialData : register(t1);    // gBuffers[3]
SamplerState PointSamp : register(s0);
cbuffer Params : register(b0) { float P11; float P22; float Near; float Pad; };
float4 PSMain(VsOut i) : SV_Target
{
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    if (d <= 0) return 1e6;                                   // sky
    float dist = Near / d;
    float2 ndc = float2(i.uv.x * 2 - 1, 1 - i.uv.y * 2);
    float len = length(float3(ndc.x * dist / P11, ndc.y * dist / P22, -dist));
    float3 m = MaterialData.SampleLevel(PointSamp, i.uv, 0).rgb;
    return (max(m.r, max(m.g, m.b)) < 1e-4 ? -len : len).xxxx;
}";

    private const string CompositeHlsl = @"
Texture2D<float4> Reflection : register(t0);
SamplerState PointSamp : register(s0);
float4 PSMain(VsOut i) : SV_Target { return Reflection.SampleLevel(PointSamp, i.uv, 0); }";

    public ReflectionEffect(ReflectionSettings settings, RayTestEffect rt, SunShadow sun)
    {
        Settings = settings;
        this.rt = rt;
        this.sun = sun;
        sunPass = new FullscreenPass("Reflection sun", SunHlsl, sizeof(SunParams), FullscreenPass.WriteAll());
        distancePass = new FullscreenPass("Reflection distance", DistanceHlsl, sizeof(DistanceParams), FullscreenPass.WriteAll());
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
        var normals = rtm->GBuffers[4].Value;
        var albedo = rtm->GBuffers[2].Value;
        var material = rtm->GBuffers[1].Value;
        if (cam == null || depth == null || scene == null || normals == null || albedo == null || material == null ||
            scene->D3D11Texture2D == null || normals->D3D11Texture2D == null || albedo->D3D11Texture2D == null || material->D3D11Texture2D == null)
        { Status = "Skipped: a required texture is missing."; return; }
        var w = scene->ActualWidth;
        var h = scene->ActualHeight;
        EnsureTextures(bridge, w, h, Format(normals), Format(scene), Format(albedo), Format(material));

        // Camera matrices: view (world -> view) and its inverse, row-vector convention.
        var v = (Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        if (!Matrix4x4.Invert(v, out var inv)) return;

        // 1. DX11 inputs.
        var dp = new DistanceParams { P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Near = cam->NearPlane };
        Span<nint> distIn = stackalloc nint[] { FullscreenPass.Srv(depth), FullscreenPass.Srv(rtm->GBuffers[3].Value) };
        if (!distancePass.Draw(distanceTex!.View11, distIn, &dp)) { Status = "Distance pass: " + distancePass.Error; return; }
        CopyInto(normalsTex!, normals);
        CopyInto(sceneTex!, scene);
        CopyInto(albedoTex!, albedo);
        CopyInto(materialTex!, material);
        Span<nint> sunCbs = stackalloc nint[6];
        var sp = new SunParams
        {
            InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0),
            InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0),
            InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0),
            Valid = new Vector4(sun.TryGetBuffers(sunCbs) ? 1 : 0, 0, 0, 0),
        };
        if (!sunPass.Draw(sunTex!.View11, ReadOnlySpan<nint>.Empty, &sp, sp.Valid.X > 0 ? sunCbs : ReadOnlySpan<nint>.Empty))
        { Status = "Sun pass: " + sunPass.Error; return; }
        var ready = bridge.SignalFromDx11();

        // 2. DX12 trace.
        var s = Settings;
        var p = new Params
        {
            P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Width = w, Height = h,
            Strength = Math.Max(0, s.Strength), F0 = Math.Clamp(s.F0, 0, 1), FloorsOnly = s.FloorsOnly ? 1 : 0,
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

    private void EnsureTextures(Dx12Bridge bridge, uint w, uint h, DXGI_FORMAT normalsFormat, DXGI_FORMAT sceneFormat, DXGI_FORMAT albedoFormat, DXGI_FORMAT materialFormat)
    {
        if (outputTex != null && outputTex.Width == w && outputTex.Height == h && normalsTex!.Format == normalsFormat &&
            sceneTex!.Format == sceneFormat && albedoTex!.Format == albedoFormat && materialTex!.Format == materialFormat) return;
        bridge.WaitIdle();
        foreach (var t in new[] { distanceTex, normalsTex, sceneTex, sunTex, outputTex, albedoTex, materialTex }) t?.Dispose();
        ReleaseInternal();
        historyValid = false;
        albedoTex = bridge.CreateSharedTexture(w, h, albedoFormat, dx12Writes: false);
        materialTex = bridge.CreateSharedTexture(w, h, materialFormat, dx12Writes: false);
        distanceTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R32_FLOAT, dx12Writes: false);
        sunTex = bridge.CreateSharedTexture(1, 1, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false); // DX12-created RGBA32F fails to open in DX11 (0x80070057), tested
        normalsTex = bridge.CreateSharedTexture(w, h, normalsFormat, dx12Writes: false);
        sceneTex = bridge.CreateSharedTexture(w, h, sceneFormat, dx12Writes: false);
        outputTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: true);

        var device = bridge.Device;
        var step = device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        var cpu = heap->GetCPUDescriptorHandleForHeapStart();
        foreach (var t in new[] { distanceTex, normalsTex, sceneTex, sunTex })
        {
            var srv = new D3D12_SHADER_RESOURCE_VIEW_DESC
            {
                Format = t.Format, ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D,
                Shader4ComponentMapping = 0x1688, // D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING
            };
            srv.Texture2D.MipLevels = 1;
            device->CreateShaderResourceView(t.Resource12, &srv, cpu);
            cpu.ptr += step;
        }
        var uav = new D3D12_UNORDERED_ACCESS_VIEW_DESC { Format = DXGI_FORMAT_R16G16B16A16_FLOAT, ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D };
        device->CreateUnorderedAccessView(outputTex.Resource12, null, &uav, cpu);
        cpu.ptr += step;
        var albedoSrv = new D3D12_SHADER_RESOURCE_VIEW_DESC
        {
            Format = albedoTex.Format, ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D,
            Shader4ComponentMapping = 0x1688,
        };
        albedoSrv.Texture2D.MipLevels = 1;
        device->CreateShaderResourceView(albedoTex.Resource12, &albedoSrv, cpu); // t12, after the UAV in the table
        cpu.ptr += step;
        var materialSrv = new D3D12_SHADER_RESOURCE_VIEW_DESC
        {
            Format = materialTex.Format, ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D, Shader4ComponentMapping = 0x1688,
        };
        materialSrv.Texture2D.MipLevels = 1;
        device->CreateShaderResourceView(materialTex.Resource12, &materialSrv, cpu);           // t16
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
        foreach (var t in new[] { distanceTex, normalsTex, sceneTex, sunTex, outputTex, albedoTex, materialTex }) t?.Dispose();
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
        distancePass.Dispose();
        compositePass.Dispose();
    }
}
