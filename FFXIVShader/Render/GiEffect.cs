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
/// Effect #5: ray-traced global illumination (DX12, against the captured world), applied to the HDR
/// scene before reflections, the atmosphere and the game's bloom. Per frame:
///  1. DX11: camera distance (characters marked), sun direction, and copies of normals, albedo
///     (gBuffers[2]) and the HDR scene into shared textures; signal.
///  2. DX12: Gi.hlsl (one bounce ray per pixel: game colour + last frame's GI for on-screen hits = multi-
///     bounce; our shading for hidden hits; skylight for misses; plus AO) -> GiTemporal.hlsl (re-projected
///     history) -> GiFilter.hlsl x4 (edge-aware a-trous denoise); signal.
///  3. DX11: wait (GPU), then scene = scene * AO + albedo * GI.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class GiEffect : IDisposable
{
    public GiSettings Settings;
    public string Status { get; private set; } = "Off.";

    private readonly RayTestEffect rt;
    private readonly SunShadow sun;
    private readonly LightCapture lights;
    private readonly FullscreenPass distancePass, sunPass, compositePass;

    private ID3D12RootSignature* rootSignature;
    private ID3D12PipelineState* tracePipeline, temporalPipeline, filterPipeline;
    private ID3D12DescriptorHeap* heap;
    private ID3D12Resource* paramsRing, lightsRing, stats;
    private byte* paramsMapped, lightsMapped;
    private Dx12Bridge.SharedTexture? distanceTex, normalsTex, sceneTex, sunTex, albedoTex, outputTex;
    private readonly nint[] internalTex = new nint[7]; // raw, historyA, historyB, infoA, infoB, filterA, filterB
    private uint texWidth, texHeight;

    private bool broken, lightingSeen, transparentSeen, done, captureAsked;
    private uint frame;
    private bool historyValid;
    private WorldAccel? historyWorld;
    private Vector4 prevViewX, prevViewY, prevViewZ;
    private Vector3 prevCamPos;

    private const int ParamsSlotSize = 256;
    private static readonly int LightsSlotSize = LightCapture.MaxLights * sizeof(LightCapture.GpuLight);
    private static readonly int LightDiffuseOffset = RenderInfo.OffsetOf("LightDiffuse");
    private static readonly int UnkE0Offset = RenderInfo.OffsetOf("UnkE0");
    private static readonly int Unk260Offset = RenderInfo.OffsetOf("Unk260");
    private static readonly int Unk68Offset = RenderInfo.OffsetOf("Unk68");

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float P11, P22, Width, Height;
        public Vector4 InvView0, InvView1, InvView2, InvView3;
        public Vector4 ViewX, ViewY, ViewZ;
        public Vector4 PrevViewX, PrevViewY, PrevViewZ;
        public Vector3 PrevCamPos; public uint HistoryValid;
        public float SunStrength, AmbientStrength, SkyBrightness; public uint LightCount;
        public float LocalLightStrength, EmissiveStrength, Feedback; public uint Flags;
        public uint Frame; public float MaxHistory, AoRadius, MaxDistance;
        public Vector4 Unused;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DistanceParams { public float P11, P22, Near, Pad; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SunParams { public Vector4 InvView0, InvView1, InvView2, Valid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositeParams { public float Strength, AoStrength; public int Additive; public float Pad1; }

    // Two ways to apply GI:
    //  - Exposure-neutral (default): the game's image already contains its own ambient/fill light, so instead
    //    of adding bounced light we REDISTRIBUTE it: each pixel's GI relative to the scene's average GI
    //    brightens surfaces that receive more bounce than average, darkens occluded ones, and tints by the
    //    bounce colour (colour bleeding), while overall brightness stays where the game had it.
    //  - Additive (physical): scene + albedo * GI. Doubles up with the game's own ambient; keep it low.
    private const string CompositeHlsl = @"
Texture2D<float4> Gi : register(t0);
Texture2D<float4> SceneCopy : register(t1);
Texture2D<float4> AlbedoTex : register(t2);
Texture2D<float> Distance : register(t3);
SamplerState PointSamp : register(s0);
cbuffer Params : register(b0) { float Strength; float AoStrength; int Additive; float Pad; };

float Luma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

// Average GI over the visible surfaces (8x8 probe grid; cheap, the texture is cached).
float3 AverageGi()
{
    float3 sum = 0; float n = 0;
    [unroll] for (int y = 0; y < 8; y++)
    [unroll] for (int x = 0; x < 8; x++)
    {
        float2 uv = (float2(x, y) + 0.5) / 8;
        if (abs(Distance.SampleLevel(PointSamp, uv, 0)) > 1e5) continue;
        sum += Gi.SampleLevel(PointSamp, uv, 0).rgb;
        n += 1;
    }
    return n > 0 ? sum / n : 1;
}

float4 PSMain(VsOut i) : SV_Target
{
    float3 scene = SceneCopy.SampleLevel(PointSamp, i.uv, 0).rgb;
    if (abs(Distance.SampleLevel(PointSamp, i.uv, 0)) > 1e5) return float4(scene, 1);   // sky
    float4 gi = Gi.SampleLevel(PointSamp, i.uv, 0);
    float ao = lerp(1, gi.a, AoStrength);
    if (Additive != 0)
    {
        float3 albedo = pow(AlbedoTex.SampleLevel(PointSamp, i.uv, 0).rgb, 2.2);
        return float4(scene * ao + albedo * gi.rgb * Strength, 1);
    }
    float3 avg = AverageGi();
    float avgLuma = max(Luma(avg), 1e-4);
    // Brightness relative to average, and the bounce colour relative to the average colour (tint).
    float level = clamp(Luma(gi.rgb) / avgLuma, 0.3, 3.0);
    float3 tint = clamp((gi.rgb / max(Luma(gi.rgb), 1e-4)) / (avg / avgLuma), 0.5, 2.0);
    float3 relight = lerp(1, level * tint, Strength);
    return float4(scene * relight * ao, 1);
}";

    public GiEffect(GiSettings settings, RayTestEffect rt, SunShadow sun, LightCapture lights)
    {
        Settings = settings;
        this.rt = rt;
        this.sun = sun;
        this.lights = lights;
        distancePass = new FullscreenPass("GI distance", ReflectionEffect.DistanceHlsl, sizeof(DistanceParams), FullscreenPass.WriteAll());
        sunPass = new FullscreenPass("GI sun", ReflectionEffect.SunHlsl, sizeof(SunParams), FullscreenPass.WriteAll());
        compositePass = new FullscreenPass("GI composite", CompositeHlsl, sizeof(CompositeParams), FullscreenPass.OverwriteRgb());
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
            Plugin.Log.Error(e, "Ray-traced GI");
        }
    }

    public void OnPresent()
    {
        lightingSeen = transparentSeen = done = false;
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

        var cam = RenderInfo.GetRenderCamera();
        var depth = rtm->DepthStencil;
        var scene = RenderInfo.TextureAt(rtm, Unk68Offset);
        var normals = rtm->GBuffers[4].Value;
        var albedo = rtm->GBuffers[2].Value;
        var materialData = rtm->GBuffers[3].Value;
        if (cam == null || depth == null || scene == null || normals == null || albedo == null || materialData == null ||
            scene->D3D11Texture2D == null) { Status = "Skipped: a required texture is missing."; return; }
        var w = scene->ActualWidth;
        var h = scene->ActualHeight;
        EnsureTextures(bridge, w, h, Format(normals), Format(scene), Format(albedo));

        var v = (Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        if (!Matrix4x4.Invert(v, out var inv)) return;
        var camPos = new Vector3(inv.M41, inv.M42, inv.M43);
        var viewX = new Vector4(v.M11, v.M21, v.M31, v.M41);
        var viewY = new Vector4(v.M12, v.M22, v.M32, v.M42);
        var viewZ = new Vector4(v.M13, v.M23, v.M33, v.M43);

        // History can only be trusted for the same world copy and without a camera jump (teleport, zone).
        var valid = historyValid && historyWorld == world && Vector3.Distance(camPos, prevCamPos) < 10f;

        // 1. DX11 inputs.
        var dp = new DistanceParams { P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Near = cam->NearPlane };
        Span<nint> distIn = stackalloc nint[] { FullscreenPass.Srv(depth), FullscreenPass.Srv(materialData) };
        if (!distancePass.Draw(distanceTex!.View11, distIn, &dp)) { Status = "Distance pass: " + distancePass.Error; return; }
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
        CopyInto(normalsTex!, normals);
        CopyInto(sceneTex!, scene);
        CopyInto(albedoTex!, albedo);
        var ready = bridge.SignalFromDx11();

        // 2. DX12: trace, accumulate, denoise.
        var s = Settings;
        var p = new Params
        {
            P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Width = w, Height = h,
            InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0),
            InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0),
            InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0),
            InvView3 = new Vector4(inv.M41, inv.M42, inv.M43, 1),
            ViewX = viewX, ViewY = viewY, ViewZ = viewZ,
            PrevViewX = prevViewX, PrevViewY = prevViewY, PrevViewZ = prevViewZ,
            PrevCamPos = prevCamPos, HistoryValid = valid ? 1u : 0,
            SunStrength = Math.Max(0, s.SunStrength), AmbientStrength = Math.Max(0, s.AmbientStrength),
            SkyBrightness = Math.Max(0, s.SkyBrightness),
            LocalLightStrength = Math.Max(0, s.LocalLightStrength), EmissiveStrength = Math.Max(0, s.EmissiveStrength),
            Feedback = Math.Clamp(s.Feedback, 0, 0.95f),
            Flags = s.LightShadows ? 4u : 0,
            Frame = frame,
            MaxHistory = PhotoMode.History(Math.Clamp(s.MaxHistory, 1, 256), 1024),
            AoRadius = Math.Max(0.05f, s.AoRadius),
            MaxDistance = Math.Max(10, s.MaxDistance),
        };
        var list = bridge.Begin();
        var slot = bridge.CurrentSlot;
        var tlasAddress = rt.PrepareFrame(list); // world + posed character (once per frame)
        if (rt.CharacterInScene) p.Flags |= 8;
        var lightArr = lights.Lights;
        p.LightCount = (uint)Math.Min(lightArr.Length, LightCapture.MaxLights);
        fixed (LightCapture.GpuLight* src = lightArr)
            Buffer.MemoryCopy(src, lightsMapped + slot * LightsSlotSize, LightsSlotSize, p.LightCount * (long)sizeof(LightCapture.GpuLight));
        *(Params*)(paramsMapped + slot * ParamsSlotSize) = p;

        list->SetComputeRootSignature(rootSignature);
        var heaps = stackalloc ID3D12DescriptorHeap*[1] { heap };
        list->SetDescriptorHeaps(1, heaps);
        list->SetComputeRootConstantBufferView(0, paramsRing->GetGPUVirtualAddress() + (ulong)(slot * ParamsSlotSize));
        list->SetComputeRootShaderResourceView(2, tlasAddress);
        list->SetComputeRootDescriptorTable(3, heap->GetGPUDescriptorHandleForHeapStart());
        for (var i = 0; i < 6; i++) list->SetComputeRootShaderResourceView((uint)(4 + i), world.PoolAddresses[i]);
        list->SetComputeRootShaderResourceView(10, lightsRing->GetGPUVirtualAddress() + (ulong)(slot * LightsSlotSize));
        list->SetComputeRootUnorderedAccessView(11, stats->GetGPUVirtualAddress());
        Span<ulong> chr = stackalloc ulong[4];
        rt.GetCharacterAddresses(chr);
        for (var i = 0; i < 3; i++) list->SetComputeRootShaderResourceView((uint)(12 + i), chr[i]);
        list->SetComputeRootUnorderedAccessView(15, chr[3]);

        var groupsX = (w + 7) / 8;
        var groupsY = (h + 7) / 8;
        var barrier = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV }; // null = all UAV work
        var pass = stackalloc uint[4];
        pass[0] = 0; pass[1] = 1;
        list->SetComputeRoot32BitConstants(1, 4, pass, 0);
        list->SetPipelineState(tracePipeline);
        list->Dispatch(groupsX, groupsY, 1);
        list->ResourceBarrier(1, &barrier);
        list->SetPipelineState(temporalPipeline);
        list->Dispatch(groupsX, groupsY, 1);
        list->ResourceBarrier(1, &barrier);
        list->SetPipelineState(filterPipeline);
        for (uint it = 0; it < 4; it++)
        {
            pass[0] = it;
            pass[1] = PhotoMode.Converging ? 0u : 1u << (int)it;   // step 1, 2, 4, 8 pixels (photo mode: no blur)
            list->SetComputeRoot32BitConstants(1, 4, pass, 0);
            list->Dispatch(groupsX, groupsY, 1);
            list->ResourceBarrier(1, &barrier);
        }
        var finished = bridge.Submit(ready);

        // 3. DX11: wait for the GPU work, then light the scene.
        bridge.WaitInDx11(finished);
        var cp = new CompositeParams
        {
            Strength = Math.Max(0, s.Additive ? s.AdditiveStrength : s.Strength),
            AoStrength = Math.Clamp(s.AoStrength, 0, 1),
            Additive = s.Additive ? 1 : 0,
        };
        Span<nint> compIn = stackalloc nint[] { (nint)outputTex!.View11.Srv, (nint)sceneTex!.View11.Srv, FullscreenPass.Srv(albedo), (nint)distanceTex.View11.Srv };
        if (!compositePass.Draw(scene, compIn, &cp)) { Status = "Composite pass: " + compositePass.Error; return; }

        prevViewX = viewX; prevViewY = viewY; prevViewZ = viewZ;
        prevCamPos = camPos;
        historyValid = true;
        historyWorld = world;
        frame++;
        Status = $"Running ({world.InstanceCount} instances, {p.LightCount} local lights{(rt.CharacterInScene ? ", with your character" : "")}{(valid ? "" : ", history reset")}).";
    }

    private static DXGI_FORMAT Format(GameTexture* tex)
    {
        D3D11_TEXTURE2D_DESC d;
        ((ID3D11Texture2D*)tex->D3D11Texture2D)->GetDesc(&d);
        return d.Format;
    }

    private static void CopyInto(Dx12Bridge.SharedTexture dst, GameTexture* src)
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

    private void CreatePipelines(Dx12Bridge bridge)
    {
        var device = bridge.Device;
        var traceBytes = LoadShader("Gi.cso");
        fixed (byte* b = traceBytes)
        {
            ID3D12RootSignature* rs;
            Check(device->CreateRootSignature(0, b, (nuint)traceBytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rs), "CreateRootSignature(GI)");
            rootSignature = rs;
        }
        tracePipeline = CreatePipeline(device, traceBytes, "GI trace");
        temporalPipeline = CreatePipeline(device, LoadShader("GiTemporal.cso"), "GI temporal");
        filterPipeline = CreatePipeline(device, LoadShader("GiFilter.cso"), "GI filter");

        var heapDesc = new D3D12_DESCRIPTOR_HEAP_DESC
        {
            Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, NumDescriptors = 13, Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
        };
        ID3D12DescriptorHeap* hp;
        Check(device->CreateDescriptorHeap(&heapDesc, __uuidof<ID3D12DescriptorHeap>(), (void**)&hp), "CreateDescriptorHeap(GI)");
        heap = hp;

        paramsRing = bridge.CreateBuffer((ulong)(ParamsSlotSize * Dx12Bridge.SlotCount), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        lightsRing = bridge.CreateBuffer((ulong)(LightsSlotSize * Dx12Bridge.SlotCount), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mp, ml;
        Check(paramsRing->Map(0, null, &mp), "Map(GI params)");
        Check(lightsRing->Map(0, null, &ml), "Map(GI lights)");
        paramsMapped = (byte*)mp;
        lightsMapped = (byte*)ml;
        stats = bridge.CreateBuffer(256, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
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

    private void EnsureTextures(Dx12Bridge bridge, uint w, uint h, DXGI_FORMAT normalsFormat, DXGI_FORMAT sceneFormat, DXGI_FORMAT albedoFormat)
    {
        if (outputTex != null && texWidth == w && texHeight == h && normalsTex!.Format == normalsFormat &&
            sceneTex!.Format == sceneFormat && albedoTex!.Format == albedoFormat) return;
        bridge.WaitIdle();
        ReleaseTextures();
        historyValid = false;
        texWidth = w;
        texHeight = h;

        distanceTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R32_FLOAT, dx12Writes: false);
        normalsTex = bridge.CreateSharedTexture(w, h, normalsFormat, dx12Writes: false);
        sceneTex = bridge.CreateSharedTexture(w, h, sceneFormat, dx12Writes: false);
        sunTex = bridge.CreateSharedTexture(1, 1, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false);
        albedoTex = bridge.CreateSharedTexture(w, h, albedoFormat, dx12Writes: false);
        outputTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: true);
        var formats = new[]
        {
            DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT,
            DXGI_FORMAT_R32G32_FLOAT, DXGI_FORMAT_R32G32_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT,
        };
        for (var i = 0; i < internalTex.Length; i++) internalTex[i] = (nint)bridge.CreateTexture(w, h, formats[i]);

        // Descriptors: t1..t4, t12, then u0..u7 (u0..u6 internal, u7 the shared output).
        var device = bridge.Device;
        var step = device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        var cpu = heap->GetCPUDescriptorHandleForHeapStart();
        foreach (var t in new[] { distanceTex, normalsTex, sceneTex, sunTex, albedoTex })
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
        foreach (var t in new[] { distanceTex, normalsTex, sceneTex, sunTex, albedoTex, outputTex }) t?.Dispose();
        distanceTex = normalsTex = sceneTex = sunTex = albedoTex = outputTex = null;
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
        D3DUtil.Release(ref lightsRing);
        D3DUtil.Release(ref stats);
        distancePass.Dispose();
        sunPass.Dispose();
        compositePass.Dispose();
    }
}
