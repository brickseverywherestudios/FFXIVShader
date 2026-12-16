using System;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Effect #2a: screen-space ambient occlusion (horizon-based, HBAO/GTAO family).
///
/// Passes:
///  1. AO: for each pixel, rebuild its view-space position from the depth buffer (reversed-Z,
///     infinite far: distance = near / depth), rebuild a normal from neighbouring depths, then
///     sample the surroundings in several directions and measure how much nearby geometry rises
///     above the surface. Output: occlusion 0..1 (1 = open).
///  2. Blur: depth-aware 4x4 blur that removes the per-pixel noise pattern without bleeding
///     across edges.
///  3. Apply: multiply the game's lighting by the AO.
///
/// Where it is applied (see docs/findings.md):
///  - Diffuse: into LightDiffuse once all opaque lights are done (first switch to the semi-transparent
///    colour target UnkE0 after LightDiffuse was used). Only lighting darkens; reflections,
///    glowing objects, glass, fog and UI are untouched.
///  - Scene: into the HDR scene (Unk68) at the start of the bloom/exposure chain (first switch to
///    Unk260 after the transparent pass). Darkens everything; fallback if Diffuse shows nothing.
/// </summary>
public sealed unsafe class AoEffect : IDisposable
{
    public AoSettings Settings;
    /// <summary>Debug: replace the final image with the AO buffer (white = open, dark = occluded).</summary>
    public volatile bool ShowAoOnly;

    public string Status { get; private set; } = "Off.";
    public bool AppliedLastFrame { get; private set; }

    private readonly FullscreenPass aoPass, blurPass, applyPass, debugPass;
    private readonly OwnTexture aoRaw = new(DXGI_FORMAT_R8_UNORM);
    private readonly OwnTexture aoBlurred = new(DXGI_FORMAT_R8_UNORM);
    private ID3D11DeviceContext* ctx;
    private ID3D11Device* device;

    private bool lightingSeen, transparentSeen, done, appliedThisFrame, debugDrawn;
    private uint frame;

    private static readonly int LightDiffuseOffset = RenderInfo.OffsetOf("LightDiffuse");
    private static readonly int UnkE0Offset = RenderInfo.OffsetOf("UnkE0");
    private static readonly int Unk260Offset = RenderInfo.OffsetOf("Unk260");
    private static readonly int Unk68Offset = RenderInfo.OffsetOf("Unk68");

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float P11, P22, Near, Radius;          // projection scale x/y, near plane, world radius
        public float Width, Height, Strength, Pad0;   // target size in pixels
        public int Directions, Steps; public uint Frame; public float Pad1;
    }

    private const string Common = @"
Texture2D<float> Depth : register(t0);
SamplerState PointSamp : register(s0);
SamplerState LinearSamp : register(s1);
cbuffer Params : register(b0)
{
    float P11; float P22; float Near; float Radius;
    float Width; float Height; float Strength; float Pad0;
    int Directions; int Steps; uint Frame; float Pad1;
};

// Reversed-Z with an infinite far plane: depth = near / distance. Sky = 0.
float LinearDistance(float d) { return d > 0 ? Near / d : 1e6; }

// View-space position (camera looks down -Z) for a screen uv.
float3 ViewPos(float2 uv)
{
    float dist = LinearDistance(Depth.SampleLevel(PointSamp, uv, 0));
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    return float3(ndc.x * dist / P11, ndc.y * dist / P22, -dist);
}
";

    private const string AoHlsl = Common + @"
// 4x4 ordered pattern: every 4x4 block holds each value once, so the 4x4 blur averages it out exactly.
static const float Bayer[16] = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };

float4 PSMain(VsOut i) : SV_Target
{
    float2 texel = float2(1 / Width, 1 / Height);
    float d0 = Depth.SampleLevel(PointSamp, i.uv, 0);
    if (d0 <= 0) return float4(1, 1, 1, 1);                 // sky
    float3 P = ViewPos(i.uv);
    float dist = -P.z;

    // Normal from depth: on each axis use the neighbour closer in depth, to avoid edge artefacts.
    float3 pl = ViewPos(i.uv - float2(texel.x, 0)), pr = ViewPos(i.uv + float2(texel.x, 0));
    float3 pu = ViewPos(i.uv - float2(0, texel.y)), pd = ViewPos(i.uv + float2(0, texel.y));
    float3 dx = abs(pr.z - P.z) < abs(P.z - pl.z) ? pr - P : P - pl;
    float3 dy = abs(pd.z - P.z) < abs(P.z - pu.z) ? pd - P : P - pu;
    float3 N = normalize(cross(dy, dx));
    if (dot(N, -P) < 0) N = -N;                             // face the camera

    // Radius in pixels at this distance; skip if it shrinks below a pixel (far away).
    float radiusPx = min(Radius * P11 * 0.5 * Width / dist, 0.12 * Width);
    if (radiusPx < 1.5) return float4(1, 1, 1, 1);

    // Per-pixel rotation and step offset from the 4x4 pattern; the blur pass averages it out.
    uint2 q = uint2(i.pos.xy) % 4;
    float rot = (Bayer[q.y * 4 + q.x] + 0.5) / 16 * 6.2831853 / Directions;
    float jitter = (Bayer[q.x * 4 + q.y] + 0.5) / 16;

    float occlusion = 0;
    float r2 = Radius * Radius;
    [loop] for (int dIdx = 0; dIdx < Directions; dIdx++)
    {
        float a = rot + dIdx * 6.2831853 / Directions;
        float2 dir = float2(cos(a), sin(a));
        [loop] for (int s = 0; s < Steps; s++)
        {
            float t = (s + jitter) / Steps;
            float2 suv = i.uv + dir * (t * t * radiusPx + 1) * texel;   // denser near the pixel
            if (any(suv < 0) || any(suv > 1)) break;
            float3 v = ViewPos(suv) - P;
            float vv = dot(v, v);
            float cosAngle = dot(v, N) * rsqrt(vv + 1e-6);
            float falloff = saturate(1 - vv / r2);
            occlusion += saturate(cosAngle - 0.15) * falloff;
        }
    }
    occlusion /= Directions * Steps;
    return saturate(1 - occlusion * 2.0).xxxx;
}";

    private const string BlurHlsl = Common + @"
Texture2D<float> Ao : register(t1);

float4 PSMain(VsOut i) : SV_Target
{
    float2 texel = float2(1 / Width, 1 / Height);
    float centre = LinearDistance(Depth.SampleLevel(PointSamp, i.uv, 0));
    float sum = 0, weight = 0;
    [unroll] for (int y = -2; y <= 1; y++)
    [unroll] for (int x = -2; x <= 1; x++)
    {
        float2 uv = i.uv + float2(x, y) * texel;
        float dist = LinearDistance(Depth.SampleLevel(PointSamp, uv, 0));
        float w = exp(-abs(dist - centre) / (centre * 0.04 + 0.01) );   // don't blur across edges
        sum += Ao.SampleLevel(PointSamp, uv, 0) * w;
        weight += w;
    }
    return (sum / max(weight, 1e-4)).xxxx;
}";

    private const string ApplyHlsl = Common + @"
Texture2D<float> Ao : register(t1);

float4 PSMain(VsOut i) : SV_Target
{
    float ao = Ao.SampleLevel(LinearSamp, i.uv, 0);
    return float4(pow(max(ao, 0), Strength).xxx, 1);     // multiplied into the target by the blend state
}";

    private const string DebugHlsl = Common + @"
Texture2D<float> Ao : register(t1);

float4 PSMain(VsOut i) : SV_Target
{
    float ao = pow(max(Ao.SampleLevel(LinearSamp, i.uv, 0), 0), Strength);
    return float4(ao.xxx, 1);
}";

    public AoEffect(AoSettings settings)
    {
        Settings = settings;
        aoPass = new FullscreenPass("AO", AoHlsl, sizeof(Params), FullscreenPass.WriteAll());
        blurPass = new FullscreenPass("AO blur", BlurHlsl, sizeof(Params), FullscreenPass.WriteAll());
        applyPass = new FullscreenPass("AO apply", ApplyHlsl, sizeof(Params), FullscreenPass.MultiplyRgb());
        debugPass = new FullscreenPass("AO debug", DebugHlsl, sizeof(Params), FullscreenPass.OverwriteRgb());
        try { D3DUtil.GetGameDevice(out ctx, out device); }
        catch (Exception e) { Status = "Init failed: " + e.Message; }
        foreach (var p in new[] { aoPass, blurPass, applyPass, debugPass })
            if (!p.Ready) Status = "Init failed: " + p.Error;
    }

    private bool Ready => aoPass.Ready && blurPass.Ready && applyPass.Ready && debugPass.Ready && device != null;

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        var s = Settings;
        if (!Ready || !(s.Enabled || ShowAoOnly) || cmd->RenderTargetCount < 1) return;
        // Our ray-traced lighting has real AO; this screen-space one would darken everything a second time.
        if (VolumetricEffect.GameLightingReplaced && !ShowAoOnly) return;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var target = cmd->RenderTargets[0].Value;

        if (target == RenderInfo.TextureAt(rtm, LightDiffuseOffset)) lightingSeen = true;
        var transparentTarget = RenderInfo.TextureAt(rtm, UnkE0Offset);

        if (!done)
        {
            if (s.Target == 0 && lightingSeen && target == transparentTarget && target != null)
            {
                done = true;
                Run(rtm, RenderInfo.TextureAt(rtm, LightDiffuseOffset));
            }
            else if (s.Target == 1)
            {
                if (lightingSeen && target == transparentTarget && target != null) transparentSeen = true;
                if (transparentSeen && target == RenderInfo.TextureAt(rtm, Unk260Offset) && target != null)
                {
                    done = true;
                    Run(rtm, RenderInfo.TextureAt(rtm, Unk68Offset));
                }
            }
        }

        // Debug view: overwrite the finished scene with the AO buffer just before the UI.
        if (ShowAoOnly && done && !debugDrawn)
        {
            var dev = Device.Instance();
            if (dev != null && dev->SwapChain != null && target == dev->SwapChain->BackBuffer)
            {
                debugDrawn = true;
                var p = MakeParams(rtm->ToneAdjustSource);
                Span<nint> inputs = stackalloc nint[] { FullscreenPass.Srv(rtm->DepthStencil), (nint)aoBlurred.Srv };
                debugPass.Draw(rtm->ToneAdjustSource, inputs, &p);
            }
        }
    }

    private Params MakeParams(GameTexture* size)
    {
        var s = Settings;
        var cam = RenderInfo.GetRenderCamera();
        return new Params
        {
            P11 = cam != null ? cam->ProjectionMatrix.M11 : 1.37f,
            P22 = cam != null ? cam->ProjectionMatrix.M22 : 2.43f,
            Near = cam != null ? cam->NearPlane : 0.1f,
            Radius = Math.Max(0.05f, s.Radius),
            Width = size->ActualWidth,
            Height = size->ActualHeight,
            Strength = Math.Max(0f, s.Strength),
            Directions = Math.Clamp(s.Directions, 2, 16),
            Steps = Math.Clamp(s.Steps, 2, 16),
            Frame = frame,
        };
    }

    private void Run(RenderTargetManager* rtm, GameTexture* applyTarget)
    {
        var depth = rtm->DepthStencil;
        if (depth == null || applyTarget == null) { Status = "Skipped: depth or target missing."; return; }
        var w = depth->ActualWidth;
        var h = depth->ActualHeight;
        if (!aoRaw.Ensure(device, w, h) || !aoBlurred.Ensure(device, w, h)) { Status = "Could not create AO textures."; return; }

        var p = MakeParams(depth);
        var depthSrv = FullscreenPass.Srv(depth);

        Span<nint> aoIn = stackalloc nint[] { depthSrv };
        if (!aoPass.Draw(aoRaw, aoIn, &p)) { Status = "AO pass: " + aoPass.Error; return; }

        Span<nint> blurIn = stackalloc nint[] { depthSrv, (nint)aoRaw.Srv };
        if (!blurPass.Draw(aoBlurred, blurIn, &p)) { Status = "Blur pass: " + blurPass.Error; return; }

        if (Settings.Enabled)
        {
            Span<nint> applyIn = stackalloc nint[] { depthSrv, (nint)aoBlurred.Srv };
            if (!applyPass.Draw(applyTarget, applyIn, &p))
            {
                Status = "Apply pass: " + applyPass.Error;
                return;
            }
        }
        appliedThisFrame = true;
        Status = Settings.Enabled
            ? (Settings.Target == 0 ? "Running (diffuse lighting)." : "Running (whole HDR scene).")
            : "Computing (debug view only).";
    }

    /// <summary>Render thread, once per frame from the Present hook.</summary>
    public void OnPresent()
    {
        AppliedLastFrame = appliedThisFrame;
        appliedThisFrame = false;
        lightingSeen = transparentSeen = done = debugDrawn = false;
        frame++;
        if (!Ready) return;
        if (!Settings.Enabled && !ShowAoOnly) Status = "Off.";
        else if (!AppliedLastFrame) Status = "Waiting: the expected passes were not seen this frame (loading screen, cutscene?).";
    }

    public void Dispose()
    {
        aoPass.Dispose();
        blurPass.Dispose();
        applyPass.Dispose();
        debugPass.Dispose();
        aoRaw.Dispose();
        aoBlurred.Dispose();
        D3DUtil.Release(ref device);
        D3DUtil.Release(ref ctx);
    }
}
