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
Texture2D<float4> AverageTex : register(t4);   // 1x1: the scene's average GI, smoothed over ~20 frames
SamplerState PointSamp : register(s0);
cbuffer Params : register(b0) { float Strength; float AoStrength; int Additive; float Pad; };

float Luma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

float3 AverageGi() { return max(AverageTex.Load(int3(0, 0, 0)).rgb, 1e-4); }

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
    float level = clamp(Luma(gi.rgb) / avgLuma, 0.5, 2.0);
    float3 tint = clamp((gi.rgb / max(Luma(gi.rgb), 1e-4)) / (avg / avgLuma), 0.6, 1.6);
    float3 relight = lerp(1, level * tint, Strength);
    return float4(scene * relight * ao, 1);
}";

    // The scene's average GI, measured over 16x16 surface probes and blended into a 1x1 texture at 5% per
    // frame: a stable reference for the exposure-neutral composite (measuring it fresh every frame from a
    // noisy signal made the whole screen pump brighter/darker).
    private const string AverageHlsl = @"
Texture2D<float4> Gi : register(t0);
Texture2D<float> Distance : register(t1);
SamplerState PointSamp : register(s0);
cbuffer Params : register(b0) { float Reset; float3 Pad; };
float4 PSMain(VsOut i) : SV_Target
{
    float3 sum = 0; float n = 0;
    [loop] for (int y = 0; y < 16; y++)
    [loop] for (int x = 0; x < 16; x++)
    {
        float2 uv = (float2(x, y) + 0.5) / 16;
        if (abs(Distance.SampleLevel(PointSamp, uv, 0)) > 1e5) continue;
        sum += Gi.SampleLevel(PointSamp, uv, 0).rgb;
        n += 1;
    }
    if (n < 1) return float4(0, 0, 0, 0);
    return float4(sum / n, Reset > 0.5 ? 1 : 0.05);
}";
    private readonly FullscreenPass averagePass;

    // The sky's colour, remembered: averaged from sky pixels whenever some are on screen (blended over ~10
    // frames). GI's rays that escape to the sky use it, so with no sky in view (under trees, indoors) the sky
    // light stays sky-coloured instead of taking the average scene colour (orange torch light at night).
    private const string SkyMemoryHlsl = @"
Texture2D<float4> Scene : register(t0);
Texture2D<float> Distance : register(t1);
SamplerState PointSamp : register(s0);
cbuffer Params : register(b0) { float Reset; float3 Pad; };
float4 PSMain(VsOut i) : SV_Target
{
    float3 sum = 0; float n = 0;
    [loop] for (int y = 0; y < 16; y++)
    [loop] for (int x = 0; x < 16; x++)
    {
        float2 uv = (float2(x, y) + 0.5) / 16;
        if (Distance.SampleLevel(PointSamp, uv, 0) < 1e5) continue;
        sum += min(Scene.SampleLevel(PointSamp, uv, 0).rgb, 64);
        n += 1;
    }
    if (n < 4) return 0;                                         // no sky in view: keep what we remember
    return float4(sum / n, Reset > 0.5 ? 1 : 0.1);
}";

    // GI's 2x1 sun texture: x=0 direction to the sun (world), x=1 the remembered sky colour (w = 1 if known).
    private const string GiSunHlsl = @"
cbuffer Params : register(b0) { float4 InvView0; float4 InvView1; float4 InvView2; float4 Valid; };
cbuffer SunData : register(b6) { float4 SunRows[32]; };
Texture2D<float4> SkyMemory : register(t0);
float4 PSMain(VsOut i) : SV_Target
{
    if (i.uv.x > 0.5)
    {
        float3 sky = SkyMemory.Load(int3(0, 0, 0)).rgb;
        return float4(sky, dot(sky, 1) > 1e-6 ? 1 : 0);
    }
    if (Valid.x < 0.5) return float4(0, 1, 0, 0);
    float3 v = normalize(SunRows[1].xyz);
    return float4(normalize(v.x * InvView0.xyz + v.y * InvView1.xyz + v.z * InvView2.xyz), 1);
}";
    private readonly FullscreenPass skyMemoryPass;
    private readonly OwnTexture skyMemory = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private bool skyMemoryValid;
    private readonly OwnTexture averageTex = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private bool averageValid;

    // ---------------- Full relight ----------------
    // Runs when the game's lighting buffer (LightDiffuse) is finished but not yet used: right before the first
    // switch to UnkE0 after lighting (pass captures: lighting #26-37, UnkE0 #38, the composite reads it at #57).
    // The buffer holds diffuse light x surface colour. Each frame a calibration fits the game's lighting as
    //   E = A0 + Ay * normal.y  (its ambient)  +  S * shadowMask * max(0, N.L)  (its sun)
    // over ~770 probe pixels, only to take it apart. The game's ambient and sun are then thrown away; what's
    // left above them (its lamps, torches, crystals) is kept. The surface is lit by OUR light instead:
    //  - sun: our ray-traced shadow mask x N.L x (SunRatio x the open sky's brightness), coloured like the
    //    game's sun for the time of day (realistic contrast: sunlit surfaces several times brighter than shade);
    //  - sky + bounce light: last frame's ray-traced GI at this surface, re-projected (absolute, not relative);
    //  - the game's lamps.
    // Light is in the scene's own units (GI's sky misses are the game's sky colour), so it stays consistent
    // with the sky and the game's auto-exposure adapts to the new contrast.

    private const string RelightProbeHlsl = @"
Texture2D<float4> Lighting : register(t0);    // copy of LightDiffuse
Texture2D<float4> AlbedoTex : register(t1);   // gBuffers[2]
Texture2D<float4> NormalTex : register(t2);   // gBuffers[4]
Texture2D<float> Mask : register(t3);         // Unk48: sun shadow mask (ours when RT shadows are on)
Texture2D<float> Depth : register(t4);
Texture2D<float4> SunTex : register(t5);      // 1x1: direction to the sun (world)
SamplerState PointSamp : register(s0);
SamplerState LinearSamp : register(s1);

float Luma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

float3 SurfaceColour(float2 uv, float hasAlbedo)
{
    return hasAlbedo > 0.5 ? max(pow(AlbedoTex.SampleLevel(PointSamp, uv, 0).rgb, 2.2), 0.02) : 1;
}
";

    private const string RelightCalibHlsl = RelightProbeHlsl + @"
Texture2D<float4> GiTex : register(t6);       // last frame's GI: rgb = average incoming light, a = open sky
cbuffer Params : register(b0) { float Reset; float GiValid; float HasAlbedo; float Pad; };

bool Probe(float2 uv, out float3 E, out float3 x)
{
    E = 0; x = 0;
    if (Depth.SampleLevel(PointSamp, uv, 0) <= 0) return false;                 // sky
    float3 a = SurfaceColour(uv, HasAlbedo);
    if (HasAlbedo > 0.5 && Luma(a) < 0.03) return false;                       // too dark to divide by
    float3 n = normalize(NormalTex.SampleLevel(PointSamp, uv, 0).rgb * 2 - 1);
    float ndl = saturate(dot(n, SunTex.Load(int3(0, 0, 0)).xyz));
    E = min(Lighting.SampleLevel(PointSamp, uv, 0).rgb / a, 50);
    x = float3(1, n.y, Mask.SampleLevel(PointSamp, uv, 0) * ndl);
    return true;
}

float3x3 Inverse(float3x3 m)
{
    float3 c0 = cross(m[1], m[2]), c1 = cross(m[2], m[0]), c2 = cross(m[0], m[1]);
    float det = dot(m[0], c0);
    return transpose(float3x3(c0, c1, c2)) / (abs(det) > 1e-12 ? det : 1e-12);
}

// Output 5x1, each blended over ~12 frames:
//  x=0 A0, x=1 Ay (the game's ambient = A0 + Ay * n.y), x=2 S (the game's sun),
//  x=3 the scene's average GI, x=4 open-sky light: GI on open, upward-facing surfaces (the sky's brightness).
float4 PSMain(VsOut i) : SV_Target
{
    int which = (int)(i.uv.x * 5);
    float blend = Reset > 0.5 ? 1 : 0.08;
    if (which >= 3)
    {
        if (GiValid < 0.5) return 0;
        float3 all = 0, open = 0; float n = 0, nOpen = 0;
        [loop] for (int y2 = 0; y2 < 24; y2++)
        [loop] for (int x2 = 0; x2 < 32; x2++)
        {
            float2 uv = (float2(x2, y2) + 0.5) / float2(32, 24);
            if (Depth.SampleLevel(PointSamp, uv, 0) <= 0) continue;
            float4 gi = GiTex.SampleLevel(PointSamp, uv, 0);
            all += gi.rgb; n += 1;
            float up = NormalTex.SampleLevel(PointSamp, uv, 0).g * 2 - 1;
            if (up > 0.8 && gi.a > 0.85) { open += gi.rgb; nOpen += 1; }
        }
        if (which == 3) return n > 0 ? float4(all / n, blend) : 0;
        if (nOpen >= 4) return float4(open / nOpen, Reset > 0.5 ? 1 : 0.05);
        return Reset > 0.5 && n > 0 ? float4(all / n, 1) : 0;                   // no open sky in view: keep
    }

    float3x3 M = 0;
    float3 b0 = 0, b1 = 0, b2 = 0;
    float count = 0;
    [loop] for (int y = 0; y < 24; y++)
    [loop] for (int xx = 0; xx < 32; xx++)
    {
        float2 uv = (float2(xx, y) + 0.5) / float2(32, 24);
        float3 E, x;
        if (!Probe(uv, E, x)) continue;
        M += float3x3(x * x.x, x * x.y, x * x.z);
        b0 += x.x * E; b1 += x.y * E; b2 += x.z * E;
        count += 1;
    }
    if (count < 64) return 0;                                                  // too little to fit: keep the old
    M[1][1] += 0.02 * count;                                                   // a little regularisation
    M[2][2] += 0.02 * count;
    float3x3 inv = Inverse(M);
    if (which == 0) return float4(inv[0][0] * b0 + inv[0][1] * b1 + inv[0][2] * b2, blend);
    if (which == 1) return float4(inv[1][0] * b0 + inv[1][1] * b1 + inv[1][2] * b2, blend);
    return float4(max(inv[2][0] * b0 + inv[2][1] * b1 + inv[2][2] * b2, 0), blend);
}";

    // Shared by the relight and the sun-shine pass: constants, calibration, our sun, world position.
    private const string RelightCommonHlsl = RelightProbeHlsl + @"
Texture2D<float4> Calib : register(t6);       // 5x1 from the calibration
cbuffer Params : register(b0)
{
    float P11; float P22; float Near; float Strength;
    float4 InvView0; float4 InvView1; float4 InvView2; float4 InvView3;   // view -> world (this frame)
    float4 PrevViewX; float4 PrevViewY; float4 PrevViewZ;                 // world -> view (GI's frame)
    float3 PrevCamPos; float GiValid;
    float SunGain; float AmbientGain; float AmbientColour; float HasAlbedo;
    float SunRatio; float LampGain; float Debug; float SunTint;
    float ShineGain; float RoughScale; float RoughChannel; float InvertRough;
};

// Our sun at full strength (unshadowed, facing it), in the same units as diffuse light: SunRatio times
// brighter than the open sky (clear day outdoors: about 5-8x). Colour from the game's time of day; dimmed
// when the game itself has little sun (overcast, indoors).
float3 OurSun()
{
    float3 A0 = Calib.Load(int3(0, 0, 0)).rgb;
    float3 Ay = Calib.Load(int3(1, 0, 0)).rgb;
    float3 S = Calib.Load(int3(2, 0, 0)).rgb;
    float3 skyLight = Calib.Load(int3(4, 0, 0)).rgb;
    float sunLuma = Luma(S);
    float3 sunColour = sunLuma > 1e-5 ? S / sunLuma : float3(1, 0.95, 0.88);
    sunColour = max(lerp(1, sunColour, SunTint), 0);
    float sunVisible = saturate(sunLuma / max(Luma(max(A0 + Ay, 0)), 1e-4) / 1.5);
    return SunGain * SunRatio * Luma(skyLight) * sunVisible * sunColour;
}

float3 WorldPosition(float2 uv, float d)
{
    float viewZ = Near / d;
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    float3 vp = float3(ndc.x * viewZ / P11, ndc.y * viewZ / P22, -viewZ);
    return vp.x * InvView0.xyz + vp.y * InvView1.xyz + vp.z * InvView2.xyz + InvView3.xyz;
}
";

    private const string RelightHlsl = RelightCommonHlsl + @"
Texture2D<float4> GiTex : register(t7);       // last frame's GI (rgb = average incoming light, a = open sky)
Texture2D<float> GiDist : register(t8);       // last frame's camera distance per pixel (characters negative)

float4 PSMain(VsOut i) : SV_Target
{
    float3 game = Lighting.SampleLevel(PointSamp, i.uv, 0).rgb;
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    if (d <= 0) return float4(game, 1);
    float3 a = SurfaceColour(i.uv, HasAlbedo);
    float3 n = normalize(NormalTex.SampleLevel(PointSamp, i.uv, 0).rgb * 2 - 1);
    float ndl = saturate(dot(n, SunTex.Load(int3(0, 0, 0)).xyz));
    float m = Mask.SampleLevel(PointSamp, i.uv, 0);                          // our ray-traced sun shadow
    float3 A0 = Calib.Load(int3(0, 0, 0)).rgb;
    float3 Ay = Calib.Load(int3(1, 0, 0)).rgb;
    float3 S = Calib.Load(int3(2, 0, 0)).rgb;
    float3 giAvg = Calib.Load(int3(3, 0, 0)).rgb;

    // The game's light, taken apart: its ambient and its sun are thrown away; only its lamps are kept.
    float3 E = game / a;
    float3 gameAmbient = min(max(A0 + Ay * n.y, 0), E);
    float3 gameSun = min(S * (m * ndl), E - gameAmbient);
    float3 lamps = max(E - gameAmbient - gameSun, 0);

    float3 sun = OurSun() * (m * ndl);

    // Our sky + bounce light: last frame's ray-traced GI at this surface (re-projected).
    float3 pw = WorldPosition(i.uv, d);
    float4 p1 = float4(pw, 1);
    float3 pv = float3(dot(p1, PrevViewX), dot(p1, PrevViewY), dot(p1, PrevViewZ));
    float3 gi = giAvg;
    bool ok = false;
    if (GiValid > 0.5 && pv.z < -0.05)
    {
        float2 pn = float2(pv.x * P11, pv.y * P22) / -pv.z;
        float2 puv = float2(pn.x * 0.5 + 0.5, 0.5 - pn.y * 0.5);
        if (all(puv > 0) && all(puv < 1))
        {
            float expected = length(pw - PrevCamPos);
            float prev = abs(GiDist.SampleLevel(PointSamp, puv, 0));
            if (abs(prev - expected) < 0.04 * expected + 0.3)
            {
                gi = GiTex.SampleLevel(PointSamp, puv, 0).rgb;
                ok = true;
            }
        }
    }
    float3 ambient = AmbientGain * max(lerp(Luma(gi).xxx, gi, AmbientColour), 0);

    float3 lit = sun + ambient + LampGain * lamps;
    if (Debug > 3.5) return float4(ok ? float3(0, 0.6, 0) : float3(0.9, 0, 0), 1) * float4(a, 1);
    if (Debug > 2.5) lit = LampGain * lamps;
    else if (Debug > 1.5) lit = sun;
    else if (Debug > 0.5) lit = ambient;
    return float4(lerp(game, a * lit, Strength), 1);
}";

    // Our sun's shine (specular), ADDED to the game's specular buffer (LightSpecular, read by the same composite).
    // GGX microfacet highlight with the game's roughness (gBuffers[1], same channel/scale as reflections) and
    // Schlick Fresnel (4% head-on, rising to 100% at grazing angles: the bright rim on surfaces facing away
    // from you towards the sun). Physically scaled to our sun, so it matches the new brightness.
    private const string ShineHlsl = RelightCommonHlsl + @"
Texture2D<float4> MaterialParams : register(t7);   // gBuffers[1]

float4 PSMain(VsOut i) : SV_Target
{
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    if (d <= 0) return 0;
    float m = Mask.SampleLevel(PointSamp, i.uv, 0);
    float3 n = normalize(NormalTex.SampleLevel(PointSamp, i.uv, 0).rgb * 2 - 1);
    float3 L = SunTex.Load(int3(0, 0, 0)).xyz;
    float nl = saturate(dot(n, L));
    if (m <= 0 || nl <= 0) return 0;
    float3 V = normalize(InvView3.xyz - WorldPosition(i.uv, d));
    float nv = saturate(dot(n, V)) + 1e-4;

    float4 mp = MaterialParams.SampleLevel(PointSamp, i.uv, 0);
    int ch = (int)RoughChannel;
    float r = ch == 0 ? mp.r : ch == 1 ? mp.g : ch == 2 ? mp.b : mp.a;
    if (InvertRough > 0.5) r = 1 - r;
    float rough = clamp(r * RoughScale, 0.06, 1);
    float a2 = rough * rough * rough * rough;                                // alpha = roughness^2

    float3 H = normalize(L + V);
    float nh = saturate(dot(n, H)), vh = saturate(dot(V, H));
    float dd = nh * nh * (a2 - 1) + 1;
    float D = a2 / (3.14159265 * dd * dd);
    float vis = 0.5 / (nl * sqrt(nv * nv * (1 - a2) + a2) + nv * sqrt(nl * nl * (1 - a2) + a2));
    float F = 0.04 + 0.96 * pow(1 - vh, 5);
    float3 spec = OurSun() * (3.14159265 * D * vis * F * nl * m * ShineGain);
    spec = min(spec, Luma(OurSun()) * 16);                                     // no fireflies on tiny highlights
    if (Debug > 0.5 && Debug < 4.5 && Debug != 2) return 0;                     // debug views other than the sun
    return float4(spec * Strength, 0);
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct CalibParams { public float Reset, GiValid, HasAlbedo, Pad; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RelightParams
    {
        public float P11, P22, Near, Strength;
        public Vector4 InvView0, InvView1, InvView2, InvView3;
        public Vector4 PrevViewX, PrevViewY, PrevViewZ;
        public Vector3 PrevCamPos; public float GiValid;
        public float SunGain, AmbientGain, AmbientColour, HasAlbedo;
        public float SunRatio, LampGain, Debug, SunTint;
        public float ShineGain, RoughScale, RoughChannel, InvertRough;
    }

    private readonly FullscreenPass relightSunPass, calibPass, relightPass, shinePass;
    private static readonly int LightSpecularOffset = RenderInfo.OffsetOf("LightSpecular");
    /// <summary>Roughness channel/scale, shared with the reflections (set by the plugin).</summary>
    public ReflectionSettings? Roughness;
    private readonly OwnTexture lightingCopy = new(DXGI_FORMAT_R11G11B10_FLOAT);
    private readonly OwnTexture calibTex = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private readonly OwnTexture relightSunTex = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private bool relightDone, calibValid;
    private int framesSinceGi = 99;
    private static readonly int Unk48Offset = RenderInfo.OffsetOf("Unk48");
    public string RelightStatus { get; private set; } = "Off.";

    /// <summary>True while the relight replaces the GI composite (GI then only feeds it).</summary>
    private bool RelightOn => Settings.Relight;

    private void Relight(RenderTargetManager* rtm)
    {
        var cam = RenderInfo.GetRenderCamera();
        var depth = rtm->DepthStencil;
        var lighting = RenderInfo.TextureAt(rtm, LightDiffuseOffset);
        var mask = RenderInfo.TextureAt(rtm, Unk48Offset);
        var normals = rtm->GBuffers[4].Value;
        var albedo = rtm->GBuffers[2].Value;
        if (cam == null || depth == null || lighting == null || mask == null || normals == null || albedo == null ||
            lighting->D3D11Texture2D == null) { RelightStatus = "Skipped: a required texture is missing."; return; }

        var v = (Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        if (!Matrix4x4.Invert(v, out var inv)) return;
        Span<nint> sunCbs = stackalloc nint[6];
        if (!sun.TryGetBuffers(sunCbs)) { RelightStatus = "Waiting for the sun data."; return; }

        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try
        {
            if (!lightingCopy.Ensure(dev, lighting->ActualWidth, lighting->ActualHeight) ||
                !calibTex.Ensure(dev, 5, 1) || !relightSunTex.Ensure(dev, 1, 1))
            { RelightStatus = "Could not create the relight textures."; return; }
            ctx->CopyResource((ID3D11Resource*)lightingCopy.Texture, (ID3D11Resource*)lighting->D3D11Texture2D);
        }
        finally { ctx->Release(); dev->Release(); }

        var sp = new SunParams
        {
            InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0),
            InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0),
            InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0),
            Valid = new Vector4(1, 0, 0, 0),
        };
        if (!relightSunPass.Draw(relightSunTex, ReadOnlySpan<nint>.Empty, &sp, sunCbs)) { RelightStatus = "Sun pass: " + relightSunPass.Error; return; }

        var s = Settings;
        // Our GI from last frame is usable if it ran then, for the same world and without a camera jump.
        var giValid = Settings.Enabled && framesSinceGi <= 1 && historyValid && outputTex != null && distanceTex != null &&
                      Vector3.Distance(new Vector3(inv.M41, inv.M42, inv.M43), prevCamPos) < 10f;
        if (!giValid)
        {
            // Our sky + bounce light comes from GI: until it has a frame, the game's lighting stays.
            calibValid = false;
            RelightStatus = "Starting: waiting for the first GI frame (the game's lighting until then).";
            return;
        }
        var hasAlbedo = s.LightingHasAlbedo ? 1f : 0f;
        var cp = new CalibParams { Reset = calibValid ? 0 : 1, GiValid = giValid ? 1 : 0, HasAlbedo = hasAlbedo };
        Span<nint> calIn = stackalloc nint[]
        {
            (nint)lightingCopy.Srv, FullscreenPass.Srv(albedo), FullscreenPass.Srv(normals), FullscreenPass.Srv(mask),
            FullscreenPass.Srv(depth), (nint)relightSunTex.Srv, giValid ? (nint)outputTex!.View11.Srv : 0,
        };
        if (!calibPass.Draw(calibTex, calIn, &cp)) { RelightStatus = "Calibration pass: " + calibPass.Error; return; }
        calibValid = true;

        var rp = new RelightParams
        {
            P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Near = cam->NearPlane,
            Strength = Math.Clamp(s.RelightStrength, 0, 1),
            InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0),
            InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0),
            InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0),
            InvView3 = new Vector4(inv.M41, inv.M42, inv.M43, 1),
            PrevViewX = prevViewX, PrevViewY = prevViewY, PrevViewZ = prevViewZ,
            PrevCamPos = prevCamPos, GiValid = giValid ? 1 : 0,
            SunGain = Math.Max(0, s.RelightSun), AmbientGain = Math.Max(0, s.RelightAmbient),
            AmbientColour = Math.Clamp(s.RelightAmbientColour, 0, 3), HasAlbedo = hasAlbedo,
            SunRatio = Math.Max(0, s.SunToSky), LampGain = Math.Max(0, s.RelightLamps),
            Debug = s.RelightDebug, SunTint = Math.Clamp(s.SunTint, 0, 1.5f),
            ShineGain = Math.Max(0, s.Shine),
            RoughScale = Roughness?.RoughnessScale ?? 1, RoughChannel = Roughness?.RoughnessChannel ?? 1,
            InvertRough = Roughness?.InvertRoughness == true ? 1 : 0,
        };
        Span<nint> relIn = stackalloc nint[]
        {
            (nint)lightingCopy.Srv, FullscreenPass.Srv(albedo), FullscreenPass.Srv(normals), FullscreenPass.Srv(mask),
            FullscreenPass.Srv(depth), (nint)relightSunTex.Srv, (nint)calibTex.Srv,
            giValid ? (nint)outputTex!.View11.Srv : 0, giValid ? (nint)distanceTex!.View11.Srv : 0,
        };
        if (!relightPass.Draw(lighting, relIn, &rp)) { RelightStatus = "Relight pass: " + relightPass.Error; return; }
        var specular = RenderInfo.TextureAt(rtm, LightSpecularOffset);
        var material = rtm->GBuffers[1].Value;
        if (s.Shine > 0 && specular != null && material != null)
        {
            Span<nint> shineIn = stackalloc nint[]
            {
                (nint)lightingCopy.Srv, FullscreenPass.Srv(albedo), FullscreenPass.Srv(normals), FullscreenPass.Srv(mask), FullscreenPass.Srv(depth),
                (nint)relightSunTex.Srv, (nint)calibTex.Srv, FullscreenPass.Srv(material),
            };
            if (!shinePass.Draw(specular, shineIn, &rp)) { RelightStatus = "Shine pass: " + shinePass.Error; return; }
        }
        RelightStatus = giValid
            ? "Running: lit by our sun, ray-traced sky + bounce light, and the game's lamps."
            : "Starting: waiting for the first GI frame.";
    }


    public GiEffect(GiSettings settings, RayTestEffect rt, SunShadow sun, LightCapture lights)
    {
        Settings = settings;
        this.rt = rt;
        this.sun = sun;
        this.lights = lights;
        distancePass = new FullscreenPass("GI distance", ReflectionEffect.DistanceHlsl, sizeof(DistanceParams), FullscreenPass.WriteAll());
        sunPass = new FullscreenPass("GI sun", GiSunHlsl, sizeof(SunParams), FullscreenPass.WriteAll());
        compositePass = new FullscreenPass("GI composite", CompositeHlsl, sizeof(CompositeParams), FullscreenPass.OverwriteRgb());
        averagePass = new FullscreenPass("GI average", AverageHlsl, 16, FullscreenPass.AlphaBlendRgb());
        skyMemoryPass = new FullscreenPass("GI sky memory", SkyMemoryHlsl, 16, FullscreenPass.AlphaBlendRgb());
        relightSunPass = new FullscreenPass("Relight sun", ReflectionEffect.SunHlsl, sizeof(SunParams), FullscreenPass.WriteAll());
        calibPass = new FullscreenPass("Relight calibration", RelightCalibHlsl, sizeof(CalibParams), FullscreenPass.AlphaBlendRgb());
        relightPass = new FullscreenPass("Relight", RelightHlsl, sizeof(RelightParams), FullscreenPass.OverwriteRgb());
        shinePass = new FullscreenPass("Relight sun shine", ShineHlsl, sizeof(RelightParams), FullscreenPass.Add());
    }

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (!Settings.Enabled || broken || done || cmd->RenderTargetCount < 1) return;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var target = (nint)cmd->RenderTargets[0].Value;
        if (target == (nint)RenderInfo.TextureAt(rtm, LightDiffuseOffset)) lightingSeen = true;
        if (lightingSeen && !transparentSeen && target == (nint)RenderInfo.TextureAt(rtm, UnkE0Offset))
        {
            transparentSeen = true;
            // The game's lighting buffer is complete here and not yet used: relight it.
            if (RelightOn && !relightDone)
            {
                relightDone = true;
                try { Relight(rtm); }
                catch (Exception e)
                {
                    broken = true;
                    Status = RelightStatus = "Stopped after an error: " + e.Message;
                    Plugin.Log.Error(e, "Relight");
                    return;
                }
            }
        }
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
        lightingSeen = transparentSeen = done = relightDone = false;
        if (framesSinceGi < 99) framesSinceGi++;
        if (!Settings.Enabled && !broken) { Status = "Off."; historyValid = false; }
        if ((!Settings.Enabled || !RelightOn) && !broken) { RelightStatus = "Off."; calibValid = false; }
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
        D3DUtil.GetGameDevice(out var skyCtx, out var skyDev);
        try
        {
            if (!skyMemory.Ensure(skyDev, 1, 1)) { Status = "Could not create the sky memory texture."; return; }
            if (!skyMemoryValid)
            {
                var zero = stackalloc float[4];
                skyCtx->ClearRenderTargetView(skyMemory.Rtv, zero);
            }
        }
        finally { skyCtx->Release(); skyDev->Release(); }
        var skyReset = new Vector4(skyMemoryValid ? 0 : 1, 0, 0, 0);
        Span<nint> skyIn = stackalloc nint[] { FullscreenPass.Srv(scene), (nint)distanceTex.View11.Srv };
        if (!skyMemoryPass.Draw(skyMemory, skyIn, &skyReset)) { Status = "Sky memory pass: " + skyMemoryPass.Error; return; }
        skyMemoryValid = true;
        Span<nint> sunIn = stackalloc nint[] { (nint)skyMemory.Srv };
        if (!sunPass.Draw(sunTex!.View11, sunIn, &sp, sp.Valid.X > 0 ? sunCbs : ReadOnlySpan<nint>.Empty))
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
            // With the relight, the game's colour at a hit already contains our bounce light (multi-bounce for free).
            Feedback = RelightOn ? 0 : Math.Clamp(s.Feedback, 0, 0.95f),
            Flags = s.LightShadows ? 4u : 0,
            Frame = frame,
            MaxHistory = PhotoMode.History(Math.Clamp(s.MaxHistory, 1, 256), 1024),
            AoRadius = Math.Max(0.05f, s.AoRadius),
            MaxDistance = Math.Max(10, s.MaxDistance),
            Unused = new Vector4(Math.Clamp(s.RaysPerPixel, 1, 8), 0, 0, 0),   // rays per pixel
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
        if (RelightOn)
        {
            // GI only feeds the relight (next frame, inside the game's lighting): no composite here.
            FinishFrame(world, viewX, viewY, viewZ, camPos);
            Status = $"Running for the relight ({world.InstanceCount} instances, {p.LightCount} local lights{(rt.CharacterInScene ? ", with your character" : "")}{(valid ? "" : ", history reset")}).";
            return;
        }
        var cp = new CompositeParams
        {
            Strength = Math.Max(0, s.Additive ? s.AdditiveStrength : s.Strength),
            AoStrength = Math.Clamp(s.AoStrength, 0, 1),
            Additive = s.Additive ? 1 : 0,
        };
        D3DUtil.GetGameDevice(out var actx, out var adev);
        try
        {
            if (!averageTex.Ensure(adev, 1, 1)) { Status = "Could not create the GI average texture."; return; }
        }
        finally { actx->Release(); adev->Release(); }
        var reset = new Vector4(averageValid && valid ? 0 : 1, 0, 0, 0);
        Span<nint> avgIn = stackalloc nint[] { (nint)outputTex!.View11.Srv, (nint)distanceTex!.View11.Srv };
        if (!averagePass.Draw(averageTex, avgIn, &reset)) { Status = "Average pass: " + averagePass.Error; return; }
        averageValid = true;
        Span<nint> compIn = stackalloc nint[] { (nint)outputTex!.View11.Srv, (nint)sceneTex!.View11.Srv, FullscreenPass.Srv(albedo), (nint)distanceTex.View11.Srv, (nint)averageTex.Srv };
        if (!compositePass.Draw(scene, compIn, &cp)) { Status = "Composite pass: " + compositePass.Error; return; }

        FinishFrame(world, viewX, viewY, viewZ, camPos);
        Status = $"Running ({world.InstanceCount} instances, {p.LightCount} local lights{(rt.CharacterInScene ? ", with your character" : "")}{(valid ? "" : ", history reset")}).";
    }

    private void FinishFrame(WorldAccel world, Vector4 viewX, Vector4 viewY, Vector4 viewZ, Vector3 camPos)
    {
        prevViewX = viewX; prevViewY = viewY; prevViewZ = viewZ;
        prevCamPos = camPos;
        historyValid = true;
        historyWorld = world;
        frame++;
        framesSinceGi = 0;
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
        sunTex = bridge.CreateSharedTexture(2, 1, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false);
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
        averagePass.Dispose();
        averageTex.Dispose();
        skyMemoryPass.Dispose();
        skyMemory.Dispose();
        relightSunPass.Dispose();
        calibPass.Dispose();
        relightPass.Dispose();
        shinePass.Dispose();
        lightingCopy.Dispose();
        calibTex.Dispose();
        relightSunTex.Dispose();
    }
}
