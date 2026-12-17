using System;
using System.Numerics;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D_SRV_DIMENSION;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Effect #1: colour grading, and optionally our own tonemap, at the game's real tonemap pass.
///
/// What the captures showed (docs/findings.md): late in the frame the game measures scene
/// brightness, builds a 1024x1 tone-curve texture, adds bloom into Unk68 (HDR), and then ONE pass
/// reads Unk68 + that 1024x1 curve and writes the tonemapped image to Unk258. Everything after
/// that (anti-aliasing, the copies into Unk690 / ToneAdjustSource) works on display-ready colour.
///
/// We recognise that pass after the fact: at the next target switch, the previous target was
/// Unk258 and the pixel shader still has Unk68 in t0 and a 1-pixel-tall texture in t1. At that
/// moment Unk68 still holds the HDR image and Unk258 the game's result. Then:
///  - Grade mode: copy Unk258 and write our grading of it back into Unk258 (keeps the game's
///    curve and auto-exposure, which are known-correct).
///  - Replace mode: write our own tonemap of Unk68 into Unk258 (exposure is manual for now).
/// Alpha in Unk258 is left untouched in both modes.
/// </summary>
public sealed unsafe class ToneMapEffect : IDisposable
{
    public volatile bool Enabled;
    /// <summary>Read on the render thread every frame; edited by the UI.</summary>
    public ToneSettings Settings;
    /// <summary>The picture is our renderer's (<see cref="CoreRenderer"/>): always our own exposure and film curve (AgX,
    /// which rolls bright areas off softly). The game's curve is made for the game's much flatter light and burns real
    /// sunlight to white. Focus, vignette, grain and colour settings still apply.</summary>
    public static volatile bool OurPicture;

    /// <summary>How much light any lens spreads around bright things. Takes the place of the game's glow, which laid a haze
    /// three times as strong as a sign's own light over it and all around it (LensFlare.Glow).</summary>
    private const float LensGlow = 0.04f;

    /// <summary>0 = whole screen ours; 0.5 = left half shows the game's original for comparison.</summary>
    public volatile float Split;

    public string Status { get; private set; } = "Off.";
    public bool AppliedLastFrame { get; private set; }
    public TonemapCalibrator Calibrator { get; }

    private bool doneThisFrame;
    private bool appliedThisFrame;
    private nint previousTarget;
    private uint frame;
    private readonly FullscreenPass pass;
    private readonly CinematicPost cinematic = new();

    private ID3D11DeviceContext* ctx;
    private ID3D11Device* device;
    // Our copy of the game's tonemapped image (grade mode reads it while writing Unk258).
    private ID3D11Texture2D* copyTex;
    private ID3D11ShaderResourceView* copySrv;
    private ID3D11Texture2D* copySource; // compared only

    // ClientStructs keeps these fields private, so look up offsets by name.
    private static readonly int Unk68Offset = RenderInfo.OffsetOf("Unk68");
    private static readonly int Unk258Offset = RenderInfo.OffsetOf("Unk258");

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float ExposureScale, Contrast, Saturation, Vibrance;
        public Vector3 WhiteBalance; public int Tonemapper;
        public Vector3 Lift; public float Vignette;
        public Vector3 Gain; public float Midtones;
        public float Split; public uint Frame; public int ReplaceCurve; public float AutoExposure;
        public float Bloom, Grain, Aberration, Pad;
    }

    private const string Hlsl = @"
Texture2D<float4> Src : register(t0);
Texture2D<float4> ExposureTex : register(t1);   // cinematic: 1x1 adapted log2 brightness
Texture2D<float4> BloomTex : register(t2);      // cinematic: half-res bloom (sum of 6 levels)
SamplerState PointSamp : register(s0);
SamplerState LinearSamp : register(s1);
cbuffer Params : register(b0)
{
    float ExposureScale; float Contrast; float Saturation; float Vibrance;
    float3 WhiteBalance; int Tonemapper;
    float3 Lift; float Vignette;
    float3 Gain; float Midtones;
    float Split; uint Frame; int ReplaceCurve; float AutoExposure;
    float Bloom; float Grain; float Aberration; float Pad;
};

static const float3 LumaW = float3(0.2126, 0.7152, 0.0722);

// --- AgX (Troy Sobotka; polynomial fit by Benjamin Wrensch) ---
float3 AgxContrast(float3 x)
{
    float3 x2 = x * x; float3 x4 = x2 * x2;
    return 15.5 * x4 * x2 - 40.14 * x4 * x + 31.96 * x4 - 6.868 * x2 * x + 0.4298 * x2 + 0.1191 * x - 0.00232;
}
float3 AgX(float3 c, bool punchy)
{
    const float3x3 inMat = float3x3(0.842479062253094, 0.0423282422610123, 0.0423756549057051,
                                    0.0784335999999992, 0.878468636469772, 0.0784336,
                                    0.0792237451477643, 0.0791661274605434, 0.879142973793104);
    const float3x3 outMat = float3x3(1.19687900512017, -0.0528968517574562, -0.0529716355144438,
                                     -0.0980208811401368, 1.15190312990417, -0.0980434501171241,
                                     -0.0990297440797205, -0.0989611768448433, 1.15107367264116);
    const float minEv = -12.47393, maxEv = 4.026069;
    c = mul(c, inMat);
    c = clamp(log2(max(c, 1e-10)), minEv, maxEv);
    c = (c - minEv) / (maxEv - minEv);
    c = AgxContrast(c);
    if (punchy)
    {
        // Blender's AgX ""Punchy"" look: more contrast and saturation, in AgX's own (log) space.
        c = pow(max(c, 0), 1.35);
        float l = dot(c, float3(0.2126, 0.7152, 0.0722));
        c = l + 1.4 * (c - l);
    }
    c = mul(c, outMat);
    return pow(saturate(c), 2.2);
}

// --- ACES (Stephen Hill's RRT+ODT fit) ---
float3 Aces(float3 c)
{
    const float3x3 inMat  = { 0.59719, 0.35458, 0.04823,  0.07600, 0.90834, 0.01566,  0.02840, 0.13383, 0.83777 };
    const float3x3 outMat = { 1.60475, -0.53108, -0.07367,  -0.10208, 1.10813, -0.00605,  -0.00327, -0.07276, 1.07602 };
    c = mul(inMat, c * 1.6);
    float3 a = c * (c + 0.0245786) - 0.000090537;
    float3 b = c * (0.983729 * c + 0.4329510) + 0.238081;
    return saturate(mul(outMat, a / b));
}

// --- Hable / Uncharted 2 ---
float3 HableCurve(float3 x)
{
    const float A = 0.15, B = 0.50, C = 0.10, D = 0.20, E = 0.02, F = 0.30;
    return ((x * (A * x + C * B) + D * E) / (x * (A * x + B) + D * F)) - E / F;
}
float3 Hable(float3 c) { return saturate(HableCurve(c * 2.0) / HableCurve(11.2.xxx)); }

// Really random, 0..1 (an ordered pattern shows as fine diagonal lines in the sky).
float Noise(float2 p)
{
    uint h = (uint)(int)floor(p.x) * 73856093u ^ (uint)(int)floor(p.y) * 19349663u ^ Frame * 83492791u;
    h ^= h >> 13; h *= 0x5bd1e995u; h ^= h >> 15; h *= 0x27d4eb2du; h ^= h >> 16;
    return (h & 0xFFFFFF) / 16777216.0;
}

float3 SatVibrance(float3 c)
{
    float l = dot(c, LumaW);
    float mx = max(c.r, max(c.g, c.b)), mn = min(c.r, min(c.g, c.b));
    float sat = (mx - mn) / max(mx, 1e-5);
    return max(lerp(l.xxx, c, Saturation * (1 + Vibrance * (1 - sat))), 0);
}

float4 PSMain(VsOut i) : SV_Target
{
    if (i.uv.x < Split) discard;                                          // left: game's original
    if (Split > 0 && i.uv.x < Split + 0.0015) return float4(1, 1, 1, 1);   // divider line

    float3 src = Src.SampleLevel(PointSamp, i.uv, 0).rgb;
    float3 g;
    if (ReplaceCurve == 3)
    {
        // Cinematic camera on the GAME's tone curve and exposure (depth of field already applied to Src):
        // lens fringing, then the same grading as grade mode.
        float2 dir = (i.uv - 0.5) * Aberration * 0.002;
        float3 c = float3(Src.SampleLevel(LinearSamp, i.uv - dir, 0).r, src.g, Src.SampleLevel(LinearSamp, i.uv + dir, 0).b);
        c = pow(saturate(c), 2.2) * ExposureScale * WhiteBalance;
        c = SatVibrance(c);
        g = pow(saturate(c), 1 / 2.2);
        float k = Contrast - 1;
        g = k >= 0 ? lerp(g, g * g * (3 - 2 * g), saturate(k)) : lerp(g, 0.5, saturate(-k) * 0.5);
    }
    else if (ReplaceCurve == 2)
    {
        // Cinematic camera on the true HDR image: lens fringing, bloom, auto exposure, film curve.
        float2 dir = (i.uv - 0.5) * Aberration * 0.002;            // 0.5 = about 1 pixel at the screen edge
        float3 c = float3(Src.SampleLevel(LinearSamp, i.uv - dir, 0).r, src.g, Src.SampleLevel(LinearSamp, i.uv + dir, 0).b);
        c = max(c, 0);
        c = lerp(c, max(BloomTex.SampleLevel(LinearSamp, i.uv, 0).rgb, 0) / 6, Bloom);
        // Our picture: in the dark the eye loses colour, and what is left looks bluish; lamp light keeps its colour.
        if (Pad > 0.5)
        {
            float dim = dot(c, LumaW);
            c = lerp(c, dim * float3(0.80, 1.0, 1.42), 0.45 * (1 - smoothstep(0.004, 0.06, dim)));
        }
        float metered = ExposureTex.Load(int3(0, 0, 0)).r;                 // log2 of the scene's average brightness
        // Our picture: the eye adapts, but not all the way, or night would look like day. From a sunny street (about
        // 2^-1) down, only half the difference is made up: our moonlit night ends up about 2 stops darker.
        // By day that is different: in the shade of a building the eye adapts nearly whole.
        float day = saturate(Pad - 1);
        if (Pad > 0.5) metered = -1 + (metered + 1) * (metered < -1 ? lerp(0.5, 0.85, day) : 0.5);
        // Below a dim street the eye gains little more: night is dark, and lamps don't blow up into white balls.
        if (Pad > 0.5) metered = max(metered, -1.6 + (metered + 1.6) * lerp(0.45, 0.8, day));
        float exposure = AutoExposure > 0.5 ? 0.18 / exp2(metered) : 1;
        c *= clamp(exposure, 1e-4, 1e4) * ExposureScale * WhiteBalance;
        c = SatVibrance(c);
        c = 0.18 * pow(max(c, 0) / 0.18, Contrast);
        if (Tonemapper == 0)      c = AgX(c, false);
        else if (Tonemapper == 1) c = Aces(c);
        else if (Tonemapper == 2) c = Hable(c);
        else                      c = AgX(c, true);
        g = pow(c, 1 / 2.2);
    }
    else if (ReplaceCurve != 0)
    {
        // Our tonemap of the true HDR image.
        float3 c = max(src, 0) * ExposureScale * WhiteBalance;
        c = SatVibrance(c);
        c = 0.18 * pow(c / 0.18, Contrast);
        if (Tonemapper == 0)      c = AgX(c, false);
        else if (Tonemapper == 1) c = Aces(c);
        else if (Tonemapper == 2) c = Hable(c);
        else                      c = AgX(c, true);
        g = pow(c, 1 / 2.2);
    }
    else
    {
        // Grade the game's tonemapped image (display-encoded, 0..1).
        float3 c = pow(saturate(src), 2.2) * ExposureScale * WhiteBalance;   // to linear light
        c = SatVibrance(c);
        g = pow(saturate(c), 1 / 2.2);
        // Contrast as a soft S-curve around mid-grey, so highlights roll off instead of clipping.
        float k = Contrast - 1;
        g = k >= 0 ? lerp(g, g * g * (3 - 2 * g), saturate(k)) : lerp(g, 0.5, saturate(-k) * 0.5);
    }

    // Shared grading in display space: shadow tint (lift), highlight tint (gain), midtones
    g = saturate(g * Gain + Lift * (1 - g));
    g = pow(g, 1 / Midtones);

    float2 d = (i.uv - 0.5) * float2(1.0, 0.75);
    g *= 1 - Vignette * smoothstep(0.15, 0.75, dot(d, d) * 2.5);

    // Film grain: stronger in the mid-tones, like real film, changing every frame.
    if (Grain > 0)
    {
        float n = Noise(i.pos.xy * 1.7 + (Frame % 1024) * 13.37) + Noise(i.pos.yx * 0.9 + (Frame % 512) * 7.1) - 1;
        g = max(g + n * Grain * 4 * g * (1 - g), 0);
    }

    // Dither so the final 8-bit image doesn't band in skies and gradients
    g += (Noise(i.pos.xy + (Frame % 64) * 5.588238) - 0.5) / 255.0;
    return float4(saturate(g), 1);
}";

    public ToneMapEffect(ToneSettings settings, string captureDir)
    {
        Settings = settings;
        Calibrator = new TonemapCalibrator(captureDir);
        pass = new FullscreenPass("ToneMap", Hlsl, sizeof(Params), FullscreenPass.OverwriteRgb());
        if (!pass.Ready) Status = "Init failed: " + pass.Error;
        try { D3DUtil.GetGameDevice(out ctx, out device); }
        catch (Exception e) { Status = "Init failed: " + e.Message; }
    }

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        var prev = previousTarget;
        previousTarget = cmd->RenderTargetCount >= 1 ? (nint)cmd->RenderTargets[0].Value : 0;

        var calibrate = Calibrator.Requested;
        if (!pass.Ready || ctx == null || !(Enabled || OurPicture || calibrate) || doneThisFrame) return;

        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var hdr = RenderInfo.TextureAt(rtm, Unk68Offset);
        var toned = RenderInfo.TextureAt(rtm, Unk258Offset);
        if (hdr == null || toned == null || prev != (nint)toned) return;

        // Was the pass that just finished the game's tonemap? t0 = Unk68, t1 = the 1024x1 curve.
        if (!PreviousPassWasTonemap(hdr, out var curve)) return;
        try
        {
            doneThisFrame = true;
            if (calibrate)
            {
                Calibrator.CopyNow(
                    ("HDR_Unk68", (nint)hdr->D3D11Texture2D),
                    ("GameTonemapped_Unk258", (nint)toned->D3D11Texture2D),
                    ("GameToneCurve", (nint)curve));
            }
            if (Enabled || OurPicture) Apply(hdr, toned);
        }
        finally
        {
            ((TerraFX.Interop.Windows.IUnknown*)curve)->Release();
        }
    }

    /// <summary>On success, <paramref name="curve"/> is the tone-curve texture (AddRef'd; caller releases).</summary>
    private bool PreviousPassWasTonemap(GameTexture* hdr, out ID3D11Texture2D* curve)
    {
        curve = null;
        var srvs = stackalloc ID3D11ShaderResourceView*[2];
        ctx->PSGetShaderResources(0, 2, srvs);
        try
        {
            if (srvs[0] == null || srvs[1] == null || (nint)srvs[0] != (nint)hdr->D3D11ShaderResourceView) return false;
            D3D11_SHADER_RESOURCE_VIEW_DESC vd;
            srvs[1]->GetDesc(&vd);
            if (vd.ViewDimension != D3D_SRV_DIMENSION_TEXTURE2D) return false;
            ID3D11Resource* res;
            srvs[1]->GetResource(&res);
            var tex = (ID3D11Texture2D*)res;
            D3D11_TEXTURE2D_DESC td;
            tex->GetDesc(&td);
            if (td.Height != 1 || td.Width < 64)
            {
                res->Release();
                return false;
            }
            curve = tex;
            return true;
        }
        finally
        {
            if (srvs[0] != null) srvs[0]->Release();
            if (srvs[1] != null) srvs[1]->Release();
        }
    }

    private void Apply(GameTexture* hdr, GameTexture* toned)
    {
        var s = Settings;
        var ours = OurPicture;
        var replace = s.Mode >= 1 || ours;
        var cine = s.Mode == 2 || ours;
        var ownCurve = s.CinematicOwnCurve || ours;

        nint input;
        nint exposureSrv = 0, bloomSrv = 0;
        if (cine && !ownCurve)
        {
            // The game's tone curve and auto exposure look right for its content; we add the camera on top.
            if (!EnsureCopy((ID3D11Texture2D*)toned->D3D11Texture2D)) return;
            ctx->CopyResource((ID3D11Resource*)copyTex, (ID3D11Resource*)toned->D3D11Texture2D);
            var rtm = RenderTargetManager.Instance();
            var cam = RenderInfo.GetRenderCamera();
            var depth = rtm != null ? rtm->DepthStencil : null;
            if (!cinematic.Run((nint)copySrv, toned->ActualWidth, toned->ActualHeight, s.AdaptSpeed, false, s,
                               FullscreenPass.Srv(depth), cam != null ? cam->NearPlane : 0))
            { Status = "Cinematic camera: " + cinematic.Error; return; }
            input = cinematic.SourceSrv;
            exposureSrv = cinematic.ExposureSrv;
            bloomSrv = cinematic.BloomSrv;
        }
        else if (cine)
        {
            var rtm = RenderTargetManager.Instance();
            var cam = RenderInfo.GetRenderCamera();
            var depth = rtm != null ? rtm->DepthStencil : null;
            if (!cinematic.Run(FullscreenPass.Srv(hdr), hdr->ActualWidth, hdr->ActualHeight, s.AdaptSpeed, s.Bloom > 0 || ours, s,
                               FullscreenPass.Srv(depth), cam != null ? cam->NearPlane : 0))
            { Status = "Cinematic camera: " + cinematic.Error; return; }
            input = cinematic.SourceSrv;
            exposureSrv = cinematic.ExposureSrv;
            bloomSrv = cinematic.BloomSrv;
        }
        else if (replace) input = FullscreenPass.Srv(hdr);
        else
        {
            if (!EnsureCopy((ID3D11Texture2D*)toned->D3D11Texture2D)) return;
            ctx->CopyResource((ID3D11Resource*)copyTex, (ID3D11Resource*)toned->D3D11Texture2D);
            input = (nint)copySrv;
        }

        // White balance: warm/cool and green/magenta, normalised so brightness stays the same.
        var wb = new Vector3(1 + 0.2f * s.Temperature, 1 - 0.1f * s.Tint, 1 - 0.2f * s.Temperature);
        wb /= Vector3.Dot(wb, new Vector3(0.2126f, 0.7152f, 0.0722f));

        var p = new Params
        {
            ExposureScale = MathF.Pow(2f, s.Exposure + (ours ? 0.6f : 0)),
            Contrast = ours ? s.Contrast * 1.3f : s.Contrast,             // plain AgX is flat and pale on its own
            Saturation = ours ? s.Saturation * 1.25f : s.Saturation,
            Vibrance = s.Vibrance,
            WhiteBalance = wb,
            Tonemapper = ours ? 0 : s.Tonemapper,
            Lift = (s.ShadowTint - new Vector3(0.5f)) * 0.2f,
            Gain = Vector3.One + (s.HighlightTint - new Vector3(0.5f)) * 0.5f,
            Midtones = Math.Max(0.1f, s.Midtones),
            Vignette = s.Vignette,
            Split = Split,
            Frame = frame++,
            ReplaceCurve = cine ? (ownCurve ? 2 : 3) : replace ? 1 : 0,
            AutoExposure = s.AutoExposure || ours ? 1 : 0,
            Bloom = Math.Clamp(s.Bloom + (ours ? LensGlow : 0), 0, 1), Grain = Math.Clamp(s.Grain, 0, 0.2f), Aberration = Math.Clamp(s.Aberration, 0, 5), Pad = !ours ? 0 : 1 + (SunState.Outdoors ? SunState.Daylight : 0),
        };
        Span<nint> inputs = stackalloc nint[] { input, exposureSrv, bloomSrv };
        if (pass.Draw(toned, cine ? inputs : inputs[..1], &p))
        {
            appliedThisFrame = true;
            Status = cine ? "Running (cinematic camera)." : replace ? "Running (own tonemap)." : "Running (grading the game's tonemap).";
        }
        else Status = "Skipped: " + pass.Error;
    }

    /// <summary>A shader-readable texture matching the game's tonemapped image, for grade mode.</summary>
    private bool EnsureCopy(ID3D11Texture2D* source)
    {
        if (copyTex != null && copySource == source) return true;
        D3DUtil.Release(ref copySrv);
        D3DUtil.Release(ref copyTex);
        copySource = null;

        D3D11_TEXTURE2D_DESC desc;
        source->GetDesc(&desc);
        desc.BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE;
        desc.MiscFlags = 0;
        desc.CPUAccessFlags = 0;
        ID3D11Texture2D* t;
        if (device->CreateTexture2D(&desc, null, &t).FAILED) { Status = "Could not create copy texture."; return false; }
        ID3D11ShaderResourceView* v;
        if (device->CreateShaderResourceView((ID3D11Resource*)t, null, &v).FAILED)
        {
            t->Release();
            Status = "Could not create copy view.";
            return false;
        }
        copyTex = t;
        copySrv = v;
        copySource = source;
        return true;
    }

    /// <summary>Render thread, once per frame from the Present hook.</summary>
    public void OnPresent()
    {
        AppliedLastFrame = appliedThisFrame;
        appliedThisFrame = false;
        doneThisFrame = false;
        previousTarget = 0;
        Calibrator.ReadbackIfPending();
        if (!pass.Ready) return;
        if (!Enabled && !OurPicture) Status = "Off.";
        else if (!AppliedLastFrame) Status = "Enabled, but the game's tonemap pass was not seen this frame (loading screen, cutscene?).";
    }

    public void Dispose()
    {
        pass.Dispose();
        cinematic.Dispose();
        Calibrator.Dispose();
        D3DUtil.Release(ref copySrv);
        D3DUtil.Release(ref copyTex);
        D3DUtil.Release(ref device);
        D3DUtil.Release(ref ctx);
    }
}
