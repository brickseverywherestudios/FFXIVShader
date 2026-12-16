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
/// ray-traced global illumination (DX12, against the captured world), applied to the HDR
/// scene before reflections, the atmosphere and the game's bloom. Per frame:
///  1. DX11: the shared per-pixel inputs (RtScene.GetFrameInputs), the sun, and a copy of the HDR scene; signal.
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

    private readonly RtScene rt;
    private readonly SunShadow sun;
    private readonly LightCapture lights;
    private readonly FullscreenPass sunPass, compositePass;

    private ID3D12RootSignature* rootSignature;
    private ID3D12PipelineState* tracePipeline, temporalPipeline, filterPipeline;
    private ID3D12DescriptorHeap* heap;
    private ID3D12Resource* paramsRing, lightsRing, stats;
    private byte* paramsMapped, lightsMapped;
    private Dx12Bridge.SharedTexture? sceneTex, sunTex, outputTex, skyMapTex, lampVisTex;
    private int inputsGeneration = -1;
    /// <summary>The camera distances GI was traced with (last frame's, when the relight reads it).</summary>
    private readonly OwnTexture giDistance = new(DXGI_FORMAT_R32_FLOAT);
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
float3 Square(float3 c) { return c * c; }

float3 AverageGi() { return max(AverageTex.Load(int3(0, 0, 0)).rgb, 1e-4); }

float4 PSMain(VsOut i) : SV_Target
{
    float3 scene = SceneCopy.SampleLevel(PointSamp, i.uv, 0).rgb;
    if (abs(Distance.SampleLevel(PointSamp, i.uv, 0)) > 1e5) return float4(scene, 1);   // sky
    float4 gi = Gi.SampleLevel(PointSamp, i.uv, 0);
    float ao = lerp(1, gi.a, AoStrength);
    if (Additive != 0)
    {
        float3 albedo = Square(AlbedoTex.SampleLevel(PointSamp, i.uv, 0).rgb);   // stored as its square root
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
    // GI's 3x1 sun texture: [0] direction to the sun, [1] the remembered sky colour, [2] the sun's irradiance
    // from the sky model (w = 1 if there), so hidden surfaces get the same sunlight as everything else.
    private const string GiSunHlsl = @"
cbuffer Params : register(b0) { float4 Sun; float4 SunLightOn; };   // ReflectionEffect.SunConstants()
Texture2D<float4> SkyMemory : register(t0);
Texture2D<float4> SunLightTex : register(t1);
float4 PSMain(VsOut i) : SV_Target
{
    if (i.uv.x > 2.0 / 3) return SunLightOn.x > 0.5 ? float4(SunLightTex.Load(int3(0, 0, 0)).rgb, 1) : 0;
    if (i.uv.x > 1.0 / 3)
    {
        float3 sky = SkyMemory.Load(int3(0, 0, 0)).rgb;
        return float4(sky, dot(sky, 1) > 1e-6 ? 1 : 0);
    }
    return Sun.w > 0.5 ? Sun : float4(0, 1, 0, 0);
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
Texture2D<float4> NormalTex : register(t2);   // gBuffers[0]: the normal-mapped surface direction the game lights with
Texture2D<float> Mask : register(t3);         // Unk48: sun shadow mask (ours when RT shadows are on)
Texture2D<float> Depth : register(t4);
Texture2D<float4> SunTex : register(t5);      // 1x1: direction to the sun (world)
SamplerState PointSamp : register(s0);
SamplerState LinearSamp : register(s1);

float Luma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

float3 SurfaceColour(float2 uv, float hasAlbedo)
{
    float3 c = AlbedoTex.SampleLevel(PointSamp, uv, 0).rgb;     // stored as its square root
    return hasAlbedo > 0.5 ? max(c * c, 0.02) : 1;
}
";

    private const string RelightCalibHlsl = RelightProbeHlsl + @"
Texture2D<float4> GiTex : register(t6);       // last frame's GI: rgb = average incoming light, a = open sky
Texture2D<float2> LampVis : register(t7);     // last frame's lamp visibility (x) and our lamps' unshadowed luma (y)
Texture2D<float4> Gb4Tex : register(t8);      // gBuffers[4]: a > 0 on glowing scenery
cbuffer Params : register(b0) { float Reset; float GiValid; float HasAlbedo; float Pad; };

// One screen sample for the fit: E = the game's light on a white surface; x = what it should depend on:
// (1, n.y, sun mask x N.L, our lamps' light there, shadowed, by our formula). Glowing pixels are left out.
bool Probe(float2 uv, out float3 E, out float4 x)
{
    E = 0; x = 0;
    if (Depth.SampleLevel(PointSamp, uv, 0) <= 0) return false;                 // sky
    float3 a = SurfaceColour(uv, HasAlbedo);
    if (HasAlbedo > 0.5 && Luma(a) < 0.03) return false;                       // too dark to divide by
    float4 nt = NormalTex.SampleLevel(PointSamp, uv, 0);
    uint type = (uint)(nt.a * 255 + 0.5);
    if (type >= 128 && type < 255 && Gb4Tex.SampleLevel(PointSamp, uv, 0).a > 0.004) return false;   // glows
    float3 n = normalize(nt.rgb * 2 - 1);
    float ndl = saturate(dot(n, SunTex.Load(int3(0, 0, 0)).xyz));
    E = min(Lighting.SampleLevel(PointSamp, uv, 0).rgb / a, 50);
    float2 lv = GiValid > 0.5 ? LampVis.SampleLevel(PointSamp, uv, 0) : 0;
    x = float4(1, n.y, Mask.SampleLevel(PointSamp, uv, 0) * ndl, lv.x * lv.y);
    return true;
}

// Solves M c = b for the four rgb coefficients (Gauss-Jordan; M is symmetric positive definite here).
void Solve4(float4x4 M, float3 b[4], out float3 c[4])
{
    [unroll] for (int k = 0; k < 4; k++)
    {
        float p = M[k][k];
        p = abs(p) > 1e-12 ? p : 1e-12;
        M[k] /= p; b[k] /= p;
        [unroll] for (int r = 0; r < 4; r++)
        {
            if (r == k) continue;
            float f = M[r][k];
            M[r] -= f * M[k];
            b[r] -= f * b[k];
        }
    }
    c = b;
}

// Output 5x1, each blended over ~12 frames:
//  x=0 A0, x=1 Ay (the game's ambient = A0 + Ay * n.y), x=2 S (the game's sun),
//  x=3 the scene's average GI, x=4 open-sky light: GI on open, upward-facing surfaces (the sky's brightness),
//  x=5 lamp brightness match: r = the game's lamp light / our formula's (fitted with the rest), g = ours total.
float4 PSMain(VsOut i) : SV_Target
{
    int which = (int)(i.uv.x * 6);
    float blend = Reset > 0.5 ? 1 : 0.08;
    if (which >= 3 && which <= 4)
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

    // Least-squares fit of the game's light: E = A0 + Ay * n.y + S * (sun mask x N.L). (Fitting our lamps as a
    // 4th term was tried: the game's lamps fall off differently from our formula, so the fit put them all into the
    // ambient. The 4th row is kept empty.)
    float4x4 M = 0;
    float3 b[4] = { float3(0, 0, 0), float3(0, 0, 0), float3(0, 0, 0), float3(0, 0, 0) };
    float count = 0, ours = 0;
    [loop] for (int y = 0; y < 24; y++)
    [loop] for (int xx = 0; xx < 32; xx++)
    {
        float2 uv = (float2(xx, y) + 0.5) / float2(32, 24);
        float3 E; float4 x;
        if (!Probe(uv, E, x)) continue;
        float4 f = float4(x.xyz, 0);
        M += float4x4(f * f.x, f * f.y, f * f.z, f * f.w);
        b[0] += f.x * E; b[1] += f.y * E; b[2] += f.z * E;
        count += 1; ours += x.w;
    }
    if (count < 64) return 0;                                                  // too little to fit: keep the old
    M[1][1] += 0.02 * count;                                                   // a little regularisation
    M[2][2] += 0.02 * count;
    M[3][3] += 0.02 * M[3][3] + 1e-4;
    float3 c[4];
    Solve4(M, b, c);
    if (which == 5)
    {
        // The game's lamp light (what the fit leaves over) against our formula's (shadowed), as screen totals.
        if (GiValid < 0.5 || ours < 0.5) return 0;                             // hardly any lamp light: keep the old
        float game = 0;
        [loop] for (int y3 = 0; y3 < 24; y3++)
        [loop] for (int x3 = 0; x3 < 32; x3++)
        {
            float2 uv = (float2(x3, y3) + 0.5) / float2(32, 24);
            float3 E; float4 x;
            if (!Probe(uv, E, x)) continue;
            game += Luma(max(E - max(c[0] + c[1] * x.y, 0) - max(c[2], 0) * x.z, 0));
        }
        return float4(max(game / ours, 0.001), ours, 0, Reset > 0.5 ? 1 : 0.1);
    }
    if (which == 0) return float4(c[0], blend);
    if (which == 1) return float4(c[1], blend);
    return float4(max(c[2], 0), blend);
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
    float UsePt; float SeeThrough; float PtMoving; float PtPad;   // PtMoving: PtDiffuse is LAST frame's path-traced light (re-project)   // SeeThrough: lighting the see-through layer (hair edges, leaves)   // 1 = sun, sky and bounce light come from the path tracer (PtDiffuse)
    float PhysicalSun; float3 PhysPad;   // 1 = the sun's light from the sky model (SunLightTex), as the path tracer
    float4 CloudMap;             // the cloud shadow map: centre x, z, size, strength (0 = off)
    float OurLamps; float IndoorFill; float ContrastMatch; float LampPad;   // 1 = lamps are ours (GI / path tracer); the game's only on glowing pixels
};
Texture2D<float4> SunLightTex : register(t10);   // 1x1: the sun's irradiance (VolumetricEffect)
Texture2D<float> CloudMapTex : register(t11);    // cloud shadows seen from above (VolumetricEffect)

// How much sunlight the clouds let through at a world position (1 = none in the way). Four soft taps (the map
// is coarse: one value per 16 world units), and only CloudMap.w of the shadow (the weather's cloud shadow).
float CloudShade(float3 pw)
{
    if (CloudMap.w <= 0) return 1;
    float2 uv = (pw.xz - CloudMap.xy) / CloudMap.z + 0.5;
    if (any(uv < 0) || any(uv > 1)) return 1;
    float t = 1.0 / 512;
    float T = (CloudMapTex.SampleLevel(LinearSamp, uv + float2(-t, -t), 0) + CloudMapTex.SampleLevel(LinearSamp, uv + float2(t, -t), 0) +
               CloudMapTex.SampleLevel(LinearSamp, uv + float2(-t, t), 0) + CloudMapTex.SampleLevel(LinearSamp, uv + float2(t, t), 0)) * 0.25;
    return lerp(1, T, CloudMap.w);
}

// Our sun at full strength (unshadowed, facing it), in the same units as diffuse light: SunRatio times
// brighter than the open sky (clear day outdoors: about 5-8x). Colour from the game's time of day; dimmed
// when the game itself has little sun (overcast, indoors).
float3 OurSun()
{
    // Physical: the same sunlight as the path tracer and our sky (radiance of a white surface facing it = E / pi).
    if (PhysicalSun > 0.5) return SunGain * SunLightTex.Load(int3(0, 0, 0)).rgb / 3.14159265;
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
Texture2D<float4> PtDiffuse : register(t9);   // the path tracer's result (PathTracerEffect), same camera
Texture2D<float4> Gb4Tex : register(t12);     // gBuffers[4]: on scenery with glow, rgb = glow colour and a > 0
Texture2D<float2> LampVis : register(t13);    // last frame's lamp visibility (GI pass): x = 1 lamps unblocked

float4 PSMain(VsOut i) : SV_Target
{
    float3 game = Lighting.SampleLevel(PointSamp, i.uv, 0).rgb;
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    if (d <= 0) return float4(game, 1);
    float3 a = SurfaceColour(i.uv, HasAlbedo);
    float3 nRaw = NormalTex.SampleLevel(PointSamp, i.uv, 0).rgb * 2 - 1;
    if (dot(nRaw, nRaw) < 0.04) return float4(game, 1);                     // nothing drawn here (see-through layer: grey)
    float3 n = normalize(nRaw);
    float ndl = saturate(dot(n, SunTex.Load(int3(0, 0, 0)).xyz));
    float m = Mask.SampleLevel(PointSamp, i.uv, 0);                          // our ray-traced sun shadow (see-through: the game's)
    float3 A0 = Calib.Load(int3(0, 0, 0)).rgb;
    float3 Ay = Calib.Load(int3(1, 0, 0)).rgb;
    float3 S = Calib.Load(int3(2, 0, 0)).rgb;
    float3 giAvg = Calib.Load(int3(3, 0, 0)).rgb;

    // The game's light, taken apart: its ambient and its sun are thrown away; only its lamps are kept.
    float3 E = game / a;
    float3 gameAmbient = min(max(A0 + Ay * n.y, 0), E);
    float3 gameSun = min(S * (m * ndl), E - gameAmbient);
    float3 lamps = max(E - gameAmbient - gameSun, 0);
    // Our sky + bounce light and lamp visibility: last frame's ray-traced GI at this surface (re-projected).
    float3 pw = WorldPosition(i.uv, d);
    float4 p1 = float4(pw, 1);
    float3 pv = float3(dot(p1, PrevViewX), dot(p1, PrevViewY), dot(p1, PrevViewZ));
    float3 gi = giAvg;
    bool ok = false;
    float vis = 1;
    float3 ptm = 0;
    bool ptOk = false;
    float open = 0;     // open sky over this surface (GI); 0 until known: the game's ambient fill stays
    if (GiValid > 0.5 && pv.z < -0.05)
    {
        float2 pn = float2(pv.x * P11, pv.y * P22) / -pv.z;
        float2 puv0 = float2(pn.x * 0.5 + 0.5, 0.5 - pn.y * 0.5);
        float expected = length(pw - PrevCamPos);
        // Last frame's spot for this surface; if something else was there (it was just uncovered, e.g. behind a
        // moving character), a nearby spot of the same surface: no bright fallback halo around moving things.
        static const float2 offs[9] = { float2(0, 0), float2(1, 0), float2(-1, 0), float2(0, 1), float2(0, -1),
                                        float2(0.7, 0.7), float2(-0.7, 0.7), float2(0.7, -0.7), float2(-0.7, -0.7) };
        float2 texel = float2(ddx_fine(i.uv.x), ddy_fine(i.uv.y));
        [loop] for (int k = 0; k < 17 && !ok; k++)
        {
            float2 puv = puv0 + offs[k == 0 ? 0 : (k - 1) % 8 + 1] * texel * (k == 0 ? 0 : (k <= 8 ? 6 : 14));
            if (!(all(puv > 0) && all(puv < 1))) continue;
            float prev = abs(GiDist.SampleLevel(PointSamp, puv, 0));
            // (The see-through layer has no GI of its own: it takes the solid surface's behind it, usually the
            // same hair or leaves.)
            if (SeeThrough > 0.5 || abs(prev - expected) < 0.04 * expected + 0.3)
            {
                float4 g4 = GiTex.SampleLevel(PointSamp, puv, 0);
                gi = g4.rgb;
                open = saturate(g4.a);
                vis = LampVis.SampleLevel(LinearSamp, puv, 0).x;
                ok = true;
                if (PtMoving > 0.5) { ptm = PtDiffuse.SampleLevel(PointSamp, puv, 0).rgb; ptOk = true; }
            }
        }
    }
    if (OurLamps > 0.5)
    {
        // The game's lamp light, darkened where our rays find the lamps blocked (shadows). Glowing surfaces
        // (scenery writes its glow colour into gBuffers[4] with a > 0: findings.md) keep it unchanged.
        uint type = (uint)(NormalTex.SampleLevel(PointSamp, i.uv, 0).a * 255 + 0.5);
        bool glows = type >= 128 && type < 255 && Gb4Tex.SampleLevel(PointSamp, i.uv, 0).a > 0.004;
        if (!glows) lamps *= saturate(vis);
    }

    // Under a roof (little open sky) the game's ambient is its stand-in for lamp light bounced around the room,
    // which our lamp formula gets wrong (findings.md): keep it there as a floor under our sky + bounce light.
    float3 gameFill = gameAmbient * (1 - smoothstep(0.05, 0.5, open)) * IndoorFill;

    if (UsePt > 0.5)
    {
        // Path traced: sun, sky and every bounce, from the path tracer; the game's lamps on top (this phase).
        float3 pt = PtDiffuse.SampleLevel(PointSamp, i.uv, 0).rgb;
        float3 litPt = max(pt, gameFill) + LampGain * lamps;
        if (Debug > 3.5) return float4(0, 0, 0.6, 1) * float4(a, 1);                  // blue: path traced
        if (Debug > 2.5) litPt = LampGain * lamps;
        else if (Debug > 0.5) litPt = pt;
        return float4(lerp(game, a * litPt, Strength), 1);
    }

    float3 sun = OurSun() * (m * ndl) * CloudShade(pw);
    // Contrast like the game's: its sun is several times stronger against its shade than our physical sky makes
    // it (owner, 2026-12-15: 'flat' next to the game). Compare the two ratios (the calibration measures the game's
    // sun S and its ambient on upward surfaces; ours: our sun and the sky light on open upward surfaces) and dim
    // our sky + bounce light by the difference. Never brightens; no effect without sun (night, overcast).
    float gameRatio = Luma(S) / max(Luma(max(A0 + Ay, 0)), 1e-4);
    float ourRatio = Luma(OurSun()) / max(Luma(Calib.Load(int3(4, 0, 0)).rgb), 1e-4);
    float contrastK = lerp(1, clamp(ourRatio / max(gameRatio, 1e-4), 0.25, 1), ContrastMatch);
    float3 ambient = max(AmbientGain * contrastK * max(lerp(Luma(gi).xxx, gi, AmbientColour), 0), gameFill);

    float3 lit = sun + ambient + LampGain * lamps;
    // Moving camera with the path tracer on: its light from last frame, followed to here (Phase 3). Where there is
    // none (just uncovered), the light above.
    if (ptOk && Debug < 0.5) lit = max(ptm, gameFill) + LampGain * lamps;
    if (Debug > 3.5) return float4(ptOk ? float3(0, 0, 0.6) : ok ? float3(0, 0.6, 0) : float3(0.9, 0, 0), 1) * float4(a, 1);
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
    float3 pw = WorldPosition(i.uv, d);
    float3 V = normalize(InvView3.xyz - pw);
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
    float3 spec = OurSun() * (3.14159265 * D * vis * F * nl * m * ShineGain) * CloudShade(pw);
    spec = min(spec, Luma(OurSun()) * 16);                                     // no fireflies on tiny highlights
    if (Debug > 0.5 && Debug < 4.5 && Debug != 2) return 0;                     // debug views other than the sun
    return float4(spec * Strength, 0);
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct CalibParams { public float Reset, GiValid, HasAlbedo, Pad; }

    /// <summary>How much brighter the game's lamps are than our lamp formula (measured on screen, see the relight
    /// calibration's 6th texel): multiplies our lamps in bounced light (GI, path tracer) and their highlights, so
    /// they match the game's. 1 until measured; kept while no lamp light is on screen.</summary>
    public static float LampScale { get; private set; } = 0.12f;   // measured at a torch-lit camp at night
    private ID3D11Texture2D* lampStaging;
    private bool lampReadPending;
    private bool lampMeasured;
    private int lampReadCountdown;

    private void ReadLampMatch()
    {
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try
        {
            if (lampReadPending && lampStaging != null)
            {
                D3D11_MAPPED_SUBRESOURCE m;
                if (ctx->Map((ID3D11Resource*)lampStaging, 0, D3D11_MAP.D3D11_MAP_READ, 0x100000 /* DO_NOT_WAIT */, &m).SUCCEEDED)
                {
                    var h = (Half*)m.pData;
                    var ratio = (float)h[0];
                    ctx->Unmap((ID3D11Resource*)lampStaging, 0);
                    lampReadPending = false;
                    // Only where lamps matter: in sunlight, what the game's fit leaves over is mostly fitting error,
                    // which once pushed this to 4x (the moving picture went yellow). Measured values: 0.02-0.15.
                    if ((float)h[1] > 0 && float.IsFinite(ratio) && ratio > 0 && SunState.Daylight < 0.3f)   // (alpha is not written: blend factor)
                    {
                        // Smoothed (the measurement wobbles ~20% between reads); the first one is taken as it is.
                        var measured = Math.Clamp(ratio, 0.01f, 0.5f);
                        var next = lampMeasured ? LampScale + (measured - LampScale) * 0.25f : measured;
                        lampMeasured = true;
                        if (Math.Abs(next - LampScale) > 0.25f * LampScale)
                            Plugin.Log.Information($"Lamp brightness match: ours x{next:0.000} (our lamps' total {(float)h[1]:0.0})");
                        LampScale = next;
                    }
                }
                return;
            }
            if (--lampReadCountdown > 0) return;
            lampReadCountdown = 20;
            if (lampStaging == null)
            {
                var d = new D3D11_TEXTURE2D_DESC
                {
                    Width = 1, Height = 1, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_R16G16B16A16_FLOAT,
                    SampleDesc = new DXGI_SAMPLE_DESC(1, 0), Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                    CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
                };
                ID3D11Texture2D* t;
                if (dev->CreateTexture2D(&d, null, &t).FAILED) return;
                lampStaging = t;
            }
            var box = new D3D11_BOX { left = 5, right = 6, top = 0, bottom = 1, front = 0, back = 1 };
            ctx->CopySubresourceRegion((ID3D11Resource*)lampStaging, 0, 0, 0, 0, (ID3D11Resource*)calibTex.Texture, 0, &box);
            lampReadPending = true;
        }
        finally { ctx->Release(); dev->Release(); }
    }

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
        public float UsePt, SeeThrough, PtMoving, PtPad;
        public float PhysicalSun; public Vector3 PhysPad;
        public Vector4 CloudMap;
        public float OurLamps, IndoorFill, ContrastMatch, LampPad;
    }

    private readonly FullscreenPass relightSunPass, calibPass, relightPass, shinePass, ptSpecularPass;
    /// <summary>The atmosphere: the sun's light, the sky map and the cloud shadow map (one sun for every effect).</summary>
    public VolumetricEffect? Atmosphere;
    /// <summary>The path tracer (Phase 1); its result replaces our sun, sky and bounce light when ready.</summary>
    public PathTracerEffect? PathTraced;

    // The path tracer's shine replaces the game's specular light (which includes its sun highlight).
    private const string PtSpecularHlsl = @"
Texture2D<float4> Src : register(t0);
SamplerState PointSamp : register(s0);
float4 PSMain(VsOut i) : SV_Target { return float4(Src.SampleLevel(PointSamp, i.uv, 0).rgb, 1); }";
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

    // ---------------- The see-through layer (hair edges, tail fur, leaf cards) ----------------
    // The game lights it separately (#52-56 into SemitransparentLightDiffuse, with its own shadow mask UnkC0) and
    // composites it at #67, after the solid layer's composite (#57, the switch to Unk68). Relit right before #57 with
    // the same constants as the solid layer this frame, its own G-buffers and depth, and the game's shadow mask.
    private static readonly int SemiLightOffset = RenderInfo.OffsetOf("SemitransparentLightDiffuse");
    private static readonly int SemiDepthOffset = RenderInfo.OffsetOf("UnkE8");
    private static readonly int SemiMaskOffset = RenderInfo.OffsetOf("UnkC0");
    private static readonly int[] SemiGb = { RenderInfo.OffsetOf("semitransparentGBuffers[0]"), RenderInfo.OffsetOf("semitransparentGBuffers[2]"), RenderInfo.OffsetOf("semitransparentGBuffers[4]") };
    private readonly OwnTexture seeThroughCopy = new(DXGI_FORMAT_R11G11B10_FLOAT);
    private RelightParams seeThroughParams;
    private bool seeThroughPending;
    public string SeeThroughStatus { get; private set; } = "Off.";

    private void RelightSeeThrough(RenderTargetManager* rtm)
    {
        seeThroughPending = false;
        if (!Settings.RelightSeeThrough) { SeeThroughStatus = "Off: the game's own light."; return; }
        var light = RenderInfo.TextureAt(rtm, SemiLightOffset);
        var depth = RenderInfo.TextureAt(rtm, SemiDepthOffset);
        var mask = RenderInfo.TextureAt(rtm, SemiMaskOffset);
        var normals = RenderInfo.TextureAt(rtm, SemiGb[0]);
        var albedo = RenderInfo.TextureAt(rtm, SemiGb[1]);
        var gb4 = RenderInfo.TextureAt(rtm, SemiGb[2]);
        if (light == null || depth == null || mask == null || normals == null || albedo == null || light->D3D11Texture2D == null)
        { SeeThroughStatus = "Skipped: a required texture is missing."; return; }
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try
        {
            if (!seeThroughCopy.Ensure(dev, light->ActualWidth, light->ActualHeight)) { SeeThroughStatus = "Could not create its texture."; return; }
            ctx->CopyResource((ID3D11Resource*)seeThroughCopy.Texture, (ID3D11Resource*)light->D3D11Texture2D);
        }
        finally { ctx->Release(); dev->Release(); }

        var rp = seeThroughParams;
        rp.SeeThrough = 1;
        rp.PtMoving = 0;          // (t9 is not bound for this layer)
        rp.UsePt = 0;             // the path tracer has no see-through layer: GI light from the surface behind
        var giOk = rp.GiValid > 0.5f && outputTex != null && giDistance.Srv != null;
        var fallback = (nint)seeThroughCopy.Srv;
        var sunLight = rp.PhysicalSun > 0.5f ? Atmosphere?.SunLight : null;
        var cloudMap = sunLight != null ? Atmosphere!.CloudShadowMap : null;
        Span<nint> inputs = stackalloc nint[]
        {
            fallback, FullscreenPass.Srv(albedo), FullscreenPass.Srv(normals), FullscreenPass.Srv(mask),
            FullscreenPass.Srv(depth), (nint)relightSunTex.Srv, (nint)calibTex.Srv,
            giOk ? (nint)outputTex!.View11.Srv : fallback, giOk ? (nint)giDistance.Srv : fallback,
            fallback, sunLight != null ? (nint)sunLight.Srv : fallback,
            cloudMap != null ? (nint)cloudMap.Srv : fallback,
            gb4 != null ? FullscreenPass.Srv(gb4) : fallback,
            giOk && lampVisTex != null ? (nint)lampVisTex.View11.Srv : fallback,
        };
        if (!giOk)
        {
            // No GI this frame (e.g. the path tracer is holding a still): keep the game's light on this layer.
            SeeThroughStatus = "Waiting for GI (the game's light on hair edges until then).";
            return;
        }
        if (!relightPass.Draw(light, inputs, &rp)) { SeeThroughStatus = "Relight pass: " + relightPass.Error; return; }
        SeeThroughStatus = "Running: hair edges and leaves lit by our light.";
    }

    private void Relight(RenderTargetManager* rtm)
    {
        var cam = RenderInfo.GetRenderCamera();
        var depth = rtm->DepthStencil;
        var lighting = RenderInfo.TextureAt(rtm, LightDiffuseOffset);
        var mask = RenderInfo.TextureAt(rtm, Unk48Offset);
        var normals = rtm->GBuffers[0].Value;   // with bumps: what the game's own sun lighting uses
        var albedo = rtm->GBuffers[2].Value;
        if (cam == null || depth == null || lighting == null || mask == null || normals == null || albedo == null ||
            lighting->D3D11Texture2D == null) { RelightStatus = "Skipped: a required texture is missing."; return; }

        var v = (Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        if (!Matrix4x4.Invert(v, out var inv)) return;
        if (!SunState.Valid || !SunState.Outdoors) { RelightStatus = "No outdoor sun (indoors?): the game's lighting."; return; }

        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try
        {
            if (!lightingCopy.Ensure(dev, lighting->ActualWidth, lighting->ActualHeight) ||
                !calibTex.Ensure(dev, 6, 1) || !relightSunTex.Ensure(dev, 1, 1))
            { RelightStatus = "Could not create the relight textures."; return; }
            ctx->CopyResource((ID3D11Resource*)lightingCopy.Texture, (ID3D11Resource*)lighting->D3D11Texture2D);
        }
        finally { ctx->Release(); dev->Release(); }

        var sp = ReflectionEffect.SunConstants();
        if (!relightSunPass.Draw(relightSunTex, ReadOnlySpan<nint>.Empty, &sp)) { RelightStatus = "Sun pass: " + relightSunPass.Error; return; }

        var s = Settings;
        // Our GI from last frame is usable if it ran then, for the same world and without a camera jump.
        var giValid = Settings.Enabled && framesSinceGi <= 1 && historyValid && outputTex != null && giDistance.Srv != null &&
                      Vector3.Distance(new Vector3(inv.M41, inv.M42, inv.M43), prevCamPos) < 10f;
        var usePt = PathTraced != null && PathTraced.ReadyFor(PathTracerEffect.ViewOf(cam)) && PathTraced.DiffuseSrv != 0;
        var ptMoving = !usePt && giValid && PathTraced != null && PathTraced.MovingResultValid && PathTraced.DiffuseSrv != 0;
        if (!giValid && !usePt)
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
            FullscreenPass.Srv(depth), (nint)relightSunTex.Srv, giValid ? (nint)outputTex!.View11.Srv : (nint)lightingCopy.Srv,
            giValid && lampVisTex != null ? (nint)lampVisTex.View11.Srv : (nint)lightingCopy.Srv,
            rtm->GBuffers[4].Value != null ? FullscreenPass.Srv(rtm->GBuffers[4].Value) : (nint)lightingCopy.Srv,
        };
        if (!calibPass.Draw(calibTex, calIn, &cp)) { RelightStatus = "Calibration pass: " + calibPass.Error; return; }
        calibValid = true;
        ReadLampMatch();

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
            UsePt = usePt ? 1 : 0, PtMoving = ptMoving ? 1 : 0,
        };
        var sunLight = s.PhysicalSun ? Atmosphere?.SunLight : null;
        var cloudMap = sunLight != null ? Atmosphere!.CloudShadowMap : null;
        rp.PhysicalSun = sunLight != null ? 1 : 0;
        rp.OurLamps = s.OurLamps ? 1 : 0;
        rp.IndoorFill = Math.Max(0, s.IndoorFill);
        rp.ContrastMatch = Math.Clamp(s.MatchGameContrast, 0, 1);
        if (cloudMap != null) rp.CloudMap = Atmosphere!.CloudMapParams;   // w = shadow strength, 0 when clouds are off
        var sunLightSrv = sunLight != null ? (nint)sunLight.Srv : (nint)lightingCopy.Srv;
        var cloudMapSrv = cloudMap != null ? (nint)cloudMap.Srv : (nint)lightingCopy.Srv;
        Span<nint> relIn = stackalloc nint[]
        {
            (nint)lightingCopy.Srv, FullscreenPass.Srv(albedo), FullscreenPass.Srv(normals), FullscreenPass.Srv(mask),
            FullscreenPass.Srv(depth), (nint)relightSunTex.Srv, (nint)calibTex.Srv,
            giValid ? (nint)outputTex!.View11.Srv : (nint)lightingCopy.Srv, giValid ? (nint)giDistance.Srv : (nint)lightingCopy.Srv,
            usePt || ptMoving ? PathTraced!.DiffuseSrv : (nint)lightingCopy.Srv, sunLightSrv, cloudMapSrv,
            rtm->GBuffers[4].Value != null ? FullscreenPass.Srv(rtm->GBuffers[4].Value) : (nint)lightingCopy.Srv,
            giValid && lampVisTex != null ? (nint)lampVisTex.View11.Srv : (nint)lightingCopy.Srv,
        };
        if (!relightPass.Draw(lighting, relIn, &rp)) { RelightStatus = "Relight pass: " + relightPass.Error; return; }
        seeThroughParams = rp;
        seeThroughPending = true;
        var specular = RenderInfo.TextureAt(rtm, LightSpecularOffset);
        var material = rtm->GBuffers[1].Value;
        if (usePt && specular != null)
        {
            Span<nint> ptIn = stackalloc nint[] { PathTraced!.SpecularSrv };
            var unused = Vector4.Zero;
            if (!ptSpecularPass.Draw(specular, ptIn, &unused)) { RelightStatus = "Path traced shine: " + ptSpecularPass.Error; return; }
            PathTraced.AppliedThisFrame = true;
            RelightStatus = s.OurLamps ? $"Path traced (sun, sky, bounces) + the game's lamps with our shadows (ours x{LampScale:0.00} to match)." : "Path traced (sun, sky, bounces) + the game's lamps.";
            return;
        }
        if (s.Shine > 0 && specular != null && material != null)
        {
            Span<nint> shineIn = stackalloc nint[]
            {
                (nint)lightingCopy.Srv, FullscreenPass.Srv(albedo), FullscreenPass.Srv(normals), FullscreenPass.Srv(mask), FullscreenPass.Srv(depth),
                (nint)relightSunTex.Srv, (nint)calibTex.Srv, FullscreenPass.Srv(material),
                (nint)lightingCopy.Srv, (nint)lightingCopy.Srv, sunLightSrv, cloudMapSrv,   // t8, t9 unused
            };
            if (!shinePass.Draw(specular, shineIn, &rp)) { RelightStatus = "Shine pass: " + shinePass.Error; return; }
        }
        RelightStatus = giValid
            ? ptMoving ? $"Running: path traced while moving (sun, sky, bounces) + the game's lamps with our shadows."
              : $"Running: lit by our sun, ray-traced sky + bounce light, and the game's lamps (ours x{LampScale:0.00} to match)."
            : "Starting: waiting for the first GI frame.";
    }


    public GiEffect(GiSettings settings, RtScene rt, SunShadow sun, LightCapture lights)
    {
        Settings = settings;
        this.rt = rt;
        this.sun = sun;
        this.lights = lights;
        sunPass = new FullscreenPass("GI sun", GiSunHlsl, 32, FullscreenPass.WriteAll());
        compositePass = new FullscreenPass("GI composite", CompositeHlsl, sizeof(CompositeParams), FullscreenPass.OverwriteRgb());
        averagePass = new FullscreenPass("GI average", AverageHlsl, 16, FullscreenPass.AlphaBlendRgb());
        skyMemoryPass = new FullscreenPass("GI sky memory", SkyMemoryHlsl, 16, FullscreenPass.AlphaBlendRgb());
        relightSunPass = new FullscreenPass("Relight sun", ReflectionEffect.SunHlsl, 16, FullscreenPass.WriteAll());
        calibPass = new FullscreenPass("Relight calibration", RelightCalibHlsl, sizeof(CalibParams), FullscreenPass.AlphaBlendRgb());
        relightPass = new FullscreenPass("Relight", RelightHlsl, sizeof(RelightParams), FullscreenPass.OverwriteRgb());
        shinePass = new FullscreenPass("Relight sun shine", ShineHlsl, sizeof(RelightParams), FullscreenPass.Add());
        ptSpecularPass = new FullscreenPass("Path traced shine", PtSpecularHlsl, 16, FullscreenPass.OverwriteRgb());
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
        if (transparentSeen && seeThroughPending && target == (nint)RenderInfo.TextureAt(rtm, Unk68Offset))
        {
            try { RelightSeeThrough(rtm); }
            catch (Exception e)
            {
                seeThroughPending = false;
                Settings.RelightSeeThrough = false;
                SeeThroughStatus = "Stopped after an error (switched off): " + e.Message;
                Plugin.Log.Error(e, "See-through relight");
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
        lightingSeen = transparentSeen = done = relightDone = seeThroughPending = false;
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
        var albedo = rtm->GBuffers[2].Value;
        var fi = rt.GetFrameInputs(rtm);
        if (cam == null || depth == null || scene == null || albedo == null || fi == null || scene->D3D11Texture2D == null)
        { Status = "Skipped: a required texture is missing."; return; }
        var w = scene->ActualWidth;
        var h = scene->ActualHeight;
        EnsureTextures(bridge, w, h, Format(scene), fi);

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
        var sp = ReflectionEffect.SunConstants();
        D3DUtil.GetGameDevice(out var skyCtx, out var skyDev);
        try
        {
            if (!skyMemory.Ensure(skyDev, 1, 1) || !giDistance.Ensure(skyDev, w, h)) { Status = "Could not create the sky memory texture."; return; }
            if (!skyMemoryValid)
            {
                var zero = stackalloc float[4];
                skyCtx->ClearRenderTargetView(skyMemory.Rtv, zero);
            }
        }
        finally { skyCtx->Release(); skyDev->Release(); }
        var skyReset = new Vector4(skyMemoryValid ? 0 : 1, 0, 0, 0);
        Span<nint> skyIn = stackalloc nint[] { FullscreenPass.Srv(scene), (nint)fi.Distance.View11.Srv };
        if (!skyMemoryPass.Draw(skyMemory, skyIn, &skyReset)) { Status = "Sky memory pass: " + skyMemoryPass.Error; return; }
        skyMemoryValid = true;
        var physicalSun = Settings.PhysicalSun ? Atmosphere?.SunLight : null;
        var skyMap = Settings.PhysicalSun ? Atmosphere?.SkyEnvironment : null;
        var sunPair = stackalloc Vector4[2] { sp, new Vector4(physicalSun != null ? 1 : 0, 0, 0, 0) };
        Span<nint> sunIn = stackalloc nint[] { (nint)skyMemory.Srv, physicalSun != null ? (nint)physicalSun.Srv : (nint)skyMemory.Srv };
        if (!sunPass.Draw(sunTex!.View11, sunIn, sunPair)) { Status = "Sun pass: " + sunPass.Error; return; }
        if (skyMap != null)
        {
            D3DUtil.GetGameDevice(out var mctx, out var mdev);
            try { mctx->CopyResource((ID3D11Resource*)skyMapTex!.View11.Texture, (ID3D11Resource*)skyMap.Texture); }
            finally { mctx->Release(); mdev->Release(); }
        }
        CopyInto(sceneTex!, scene);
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
            LocalLightStrength = Math.Max(0, s.LocalLightStrength) * LampScale, EmissiveStrength = Math.Max(0, s.EmissiveStrength),
            // With the relight, the game's colour at a hit already contains our bounce light (multi-bounce for free).
            Feedback = RelightOn ? 0 : Math.Clamp(s.Feedback, 0, 0.95f),
            Flags = (s.LightShadows ? 4u : 0) | (skyMap != null ? 16u : 0) | (RelightOn && s.OurLamps ? 32u : 0),
            Frame = frame,
            MaxHistory = PhotoMode.History(Math.Clamp(s.MaxHistory, 1, 256), 1024),
            AoRadius = Math.Max(0.05f, s.AoRadius),
            MaxDistance = Math.Max(10, s.MaxDistance),
            Unused = new Vector4(PathTraced?.MovingResultValid == true ? 1 : Math.Clamp(s.RaysPerPixel, 1, 8), 0, 0, 0),   // rays per pixel (1 while the path tracer lights the picture: GI is then only the fallback)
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
        CopyDistance(fi);   // the next frame's relight re-projects with these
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
        Span<nint> avgIn = stackalloc nint[] { (nint)outputTex!.View11.Srv, (nint)fi.Distance.View11.Srv };
        if (!averagePass.Draw(averageTex, avgIn, &reset)) { Status = "Average pass: " + averagePass.Error; return; }
        averageValid = true;
        Span<nint> compIn = stackalloc nint[] { (nint)outputTex!.View11.Srv, (nint)sceneTex!.View11.Srv, FullscreenPass.Srv(albedo), (nint)fi.Distance.View11.Srv, (nint)averageTex.Srv };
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

    private void CopyDistance(RtScene.FrameInputs fi)
    {
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try { ctx->CopyResource((ID3D11Resource*)giDistance.Texture, (ID3D11Resource*)fi.Distance.View11.Texture); }
        finally { ctx->Release(); dev->Release(); }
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
            Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, NumDescriptors = 15, Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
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

    private void EnsureTextures(Dx12Bridge bridge, uint w, uint h, DXGI_FORMAT sceneFormat, RtScene.FrameInputs fi)
    {
        if (outputTex != null && texWidth == w && texHeight == h && sceneTex!.Format == sceneFormat &&
            inputsGeneration == fi.Generation) return;
        bridge.WaitIdle();
        ReleaseTextures();
        historyValid = false;
        texWidth = w;
        texHeight = h;
        inputsGeneration = fi.Generation;

        sceneTex = bridge.CreateSharedTexture(w, h, sceneFormat, dx12Writes: false);
        sunTex = bridge.CreateSharedTexture(3, 1, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false);
        skyMapTex = bridge.CreateSharedTexture(128, 64, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false);
        outputTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: true);
        lampVisTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16_FLOAT, dx12Writes: true);
        var formats = new[]
        {
            DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT,
            DXGI_FORMAT_R32G32B32A32_FLOAT, DXGI_FORMAT_R32G32B32A32_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT,
        };
        for (var i = 0; i < internalTex.Length; i++) internalTex[i] = (nint)bridge.CreateTexture(w, h, formats[i]);

        // Descriptors: t1..t4, t12, t16 (sky map), then u0..u7 (u0..u6 internal, u7 the shared output).
        var device = bridge.Device;
        var step = device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        var cpu = heap->GetCPUDescriptorHandleForHeapStart();
        foreach (var t in new[] { fi.Distance, fi.Normals, sceneTex, sunTex, fi.Albedo, skyMapTex })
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
        cpu.ptr += step;
        var visUav = new D3D12_UNORDERED_ACCESS_VIEW_DESC { Format = DXGI_FORMAT_R16G16_FLOAT, ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D };
        device->CreateUnorderedAccessView(lampVisTex.Resource12, null, &visUav, cpu);
    }

    private void ReleaseTextures()
    {
        foreach (var t in new[] { sceneTex, sunTex, outputTex, skyMapTex, lampVisTex }) t?.Dispose();
        sceneTex = sunTex = outputTex = skyMapTex = lampVisTex = null;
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
        giDistance.Dispose();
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
        ptSpecularPass.Dispose();
        lightingCopy.Dispose();
        calibTex.Dispose();
        seeThroughCopy.Dispose();
        D3DUtil.Release(ref lampStaging);
        relightSunTex.Dispose();
    }
}
