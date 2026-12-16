using System;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace FFXIVShader.Render;

/// <summary>
/// The "camera" half of the cinematic tonemap mode, run on the HDR image right before our tone curve:
///  - auto exposure: centre-weighted log-average brightness, adapted smoothly over time (eyes / camera iris);
///  - depth of field: the HDR image blurred by distance from the focus (auto-focus on the screen centre),
///    gathered over a golden-angle spiral so bright out-of-focus lights become round bokeh, foreground blur
///    spills over sharp things behind it, and sharp foreground doesn't smear into the background;
///  - bloom: a wide, soft, energy-conserving glow (13-tap downsample chain to 1/64 resolution with a
///    firefly-safe first step, then tent-filtered upsampling added back level by level, as in modern engines).
/// ToneMapEffect reads <see cref="SourceSrv"/>, <see cref="ExposureSrv"/> and <see cref="BloomSrv"/>.
/// </summary>
public sealed unsafe class CinematicPost : IDisposable
{
    public const int BloomLevels = 6;

    public nint ExposureSrv => (nint)exposureTex.Srv;
    public nint BloomSrv => (nint)chain[0].Srv;
    /// <summary>The HDR image to tonemap: with depth of field applied when it's on.</summary>
    public nint SourceSrv { get; private set; }
    /// <summary>Current focus distance (world units), for the UI.</summary>
    public float FocusShown { get; set; }
    public string? Error { get; private set; }

    private readonly OwnTexture lumTex = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private readonly OwnTexture exposureTex = new(DXGI_FORMAT_R32G32B32A32_FLOAT);
    private readonly OwnTexture[] chain = new OwnTexture[BloomLevels];
    private readonly FullscreenPass lumPass, exposurePass, downPass, upPass;
    private bool exposureValid, focusValid;
    private readonly OwnTexture dofTex = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private readonly OwnTexture focusTex = new(DXGI_FORMAT_R32G32B32A32_FLOAT);
    private readonly FullscreenPass focusPass, dofPass;

    [StructLayout(LayoutKind.Sequential)]
    private struct FocusParams { public float Near, Reset, Manual, ManualDistance; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DofParams { public float TexelX, TexelY, Near, Strength, MaxBlur, Bokeh, Pad0, Pad1; }

    // 1x1 focus distance: a 5x5 patch around the screen centre, harmonic mean (leans towards nearer things,
    // like a camera's centre AF point), eased over a few frames.
    private const string FocusHlsl = @"
Texture2D<float> Depth : register(t0);
SamplerState PointSamp : register(s0);
cbuffer Params : register(b0) { float Near; float Reset; float Manual; float ManualDistance; };
float4 PSMain(VsOut i) : SV_Target
{
    if (Manual > 0.5) return float4(ManualDistance.xxx, 1);
    float inv = 0;
    [unroll] for (int y = -2; y <= 2; y++)
    [unroll] for (int x = -2; x <= 2; x++)
    {
        float d = Depth.SampleLevel(PointSamp, 0.5 + float2(x, y) * float2(0.02, 0.03), 0);
        inv += d > 0 ? d / Near : 1.0 / 2000;                   // 1 / distance (sky = far)
    }
    float focus = clamp(25 / inv, 0.3, 2000);
    return float4(focus.xxx, Reset > 0.5 ? 1 : 0.12);
}";

    // Depth of field (after Dennis Gustafsson's single-pass bokeh DOF).
    private const string DofHlsl = @"
Texture2D<float4> Src : register(t0);
Texture2D<float> Depth : register(t1);
Texture2D<float4> FocusTex : register(t2);
SamplerState PointSamp : register(s0);
SamplerState LinearSamp : register(s1);
cbuffer Params : register(b0) { float2 Texel; float Near; float Strength; float MaxBlur; float Bokeh; float2 Pad; };

float Dist(float2 uv) { float d = Depth.SampleLevel(PointSamp, uv, 0); return d > 0 ? Near / d : 1e5; }
// Blur radius in pixels: like a real lens, the far background tends to a fixed blur that is larger the
// closer the focus is; the foreground blurs quickly.
float Coc(float dist, float focus) { return clamp(Strength * 40 * abs(1 - focus / dist) / max(focus, 0.75), 0, MaxBlur); }

float4 PSMain(VsOut i) : SV_Target
{
    float focus = FocusTex.Load(int3(0, 0, 0)).r;
    float cd = Dist(i.uv);
    float cs = Coc(cd, focus);
    float3 col = max(Src.SampleLevel(PointSamp, i.uv, 0).rgb, 0);
    float tot = 1;
    float radius = 0.75, ang = 0;
    [loop] for (int k = 0; k < 600 && radius < MaxBlur; k++)
    {
        float2 tc = i.uv + float2(cos(ang), sin(ang)) * Texel * radius;
        float3 sc = min(max(Src.SampleLevel(LinearSamp, tc, 0).rgb, 0), 2000);
        float sd = Dist(tc);
        float ss = Coc(sd, focus);
        if (sd > cd) ss = min(ss, cs * 2);                       // sharp things don't bleed onto what's behind them
        float m = smoothstep(radius - 0.5, radius + 0.5, ss);
        float l = dot(sc, float3(0.2126, 0.7152, 0.0722));
        float w = 1 + m * Bokeh * 4 * smoothstep(1, 6, l / max(dot(col / tot, float3(0.2126, 0.7152, 0.0722)), 1e-3));
        col += lerp(col / tot, sc, m) * w;
        tot += w;
        ang += 2.39996323;
        radius += 0.75 / radius;
    }
    return float4(col / tot, 1);
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct ExposureParams { public float Reset, Rate, Pad0, Pad1; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChainParams { public float TexelX, TexelY, First, Radius; }

    // 64x36 blocks: log2 brightness of 4x4 samples each, weighted towards the centre of the screen.
    private const string LumHlsl = @"
Texture2D<float4> Src : register(t0);
SamplerState LinearSamp : register(s1);
float4 PSMain(VsOut i) : SV_Target
{
    float sum = 0;
    [unroll] for (int y = 0; y < 4; y++)
    [unroll] for (int x = 0; x < 4; x++)
    {
        float2 uv = i.uv + (float2(x, y) - 1.5) * float2(1.0 / 256, 1.0 / 144);
        float3 c = Src.SampleLevel(LinearSamp, uv, 0).rgb;
        float l = dot(c, float3(0.2126, 0.7152, 0.0722));
        sum += clamp(log2(max(l, 1e-5)), -14, 10);              // NaN/inf safe
    }
    float2 d = (i.uv - 0.5) * float2(1.0, 0.6);
    float w = lerp(1.0, 0.25, saturate(length(d) * 1.8));    // centre-weighted metering
    return float4(sum / 16 * w, w, 0, 1);
}";

    // 1x1: the weighted average, blended into last frame's (log space) so exposure eases instead of jumping.
    private const string ExposureHlsl = @"
Texture2D<float4> Lum : register(t0);
cbuffer Params : register(b0) { float Reset; float Rate; float2 Pad; };
float4 PSMain(VsOut i) : SV_Target
{
    float s = 0, w = 0;
    [loop] for (int y = 0; y < 36; y++)
    [loop] for (int x = 0; x < 64; x++)
    {
        float2 v = Lum.Load(int3(x, y, 0)).rg;
        s += v.x; w += v.y;
    }
    float avg = clamp(s / max(w, 1e-4), -14, 10);
    return float4(avg, avg, avg, Reset > 0.5 ? 1 : Rate);
}";

    // Downsample (Jimenez 2014, 13 taps). The first step weights each 4-tap group by 1/(1+brightness) so a
    // single very bright pixel can't become a flickering blob.
    private const string DownHlsl = @"
Texture2D<float4> Src : register(t0);
SamplerState LinearSamp : register(s1);
cbuffer Params : register(b0) { float2 Texel; float First; float Radius; };
float3 S(float2 uv, float2 o) { return max(Src.SampleLevel(LinearSamp, uv + o * Texel, 0).rgb, 0); }
float W(float3 c) { return First > 0.5 ? 1 / (1 + dot(c, float3(0.2126, 0.7152, 0.0722))) : 1; }
float3 Group(float3 a, float3 b, float3 c, float3 d, out float w)
{
    float wa = W(a), wb = W(b), wc = W(c), wd = W(d);
    w = wa + wb + wc + wd;
    return a * wa + b * wb + c * wc + d * wd;
}
float4 PSMain(VsOut i) : SV_Target
{
    float2 uv = i.uv;
    float3 a = S(uv, float2(-2, -2)), b = S(uv, float2(0, -2)), c = S(uv, float2(2, -2));
    float3 d = S(uv, float2(-1, -1)), e = S(uv, float2(1, -1));
    float3 f = S(uv, float2(-2, 0)), g = S(uv, float2(0, 0)), h = S(uv, float2(2, 0));
    float3 j = S(uv, float2(-1, 1)), k = S(uv, float2(1, 1));
    float3 l = S(uv, float2(-2, 2)), m = S(uv, float2(0, 2)), n = S(uv, float2(2, 2));
    float w0, w1, w2, w3, w4;
    float3 g0 = Group(d, e, j, k, w0);
    float3 g1 = Group(a, b, f, g, w1);
    float3 g2 = Group(b, c, g, h, w2);
    float3 g3 = Group(f, g, l, m, w3);
    float3 g4 = Group(g, h, m, n, w4);
    float3 sum = g0 / w0 * 0.5 + (g1 / w1 + g2 / w2 + g3 / w3 + g4 / w4) * 0.125;
    return float4(min(sum, 6e4), 1);
}";

    // Upsample with a 3x3 tent, added onto the next larger level.
    private const string UpHlsl = @"
Texture2D<float4> Src : register(t0);
SamplerState LinearSamp : register(s1);
cbuffer Params : register(b0) { float2 Texel; float First; float Radius; };
float4 PSMain(VsOut i) : SV_Target
{
    float2 t = Texel * Radius;
    float3 s = Src.SampleLevel(LinearSamp, i.uv, 0).rgb * 4;
    s += (Src.SampleLevel(LinearSamp, i.uv + float2(-t.x, 0), 0).rgb + Src.SampleLevel(LinearSamp, i.uv + float2(t.x, 0), 0).rgb +
          Src.SampleLevel(LinearSamp, i.uv + float2(0, -t.y), 0).rgb + Src.SampleLevel(LinearSamp, i.uv + float2(0, t.y), 0).rgb) * 2;
    s += Src.SampleLevel(LinearSamp, i.uv + float2(-t.x, -t.y), 0).rgb + Src.SampleLevel(LinearSamp, i.uv + float2(t.x, -t.y), 0).rgb +
         Src.SampleLevel(LinearSamp, i.uv + float2(-t.x, t.y), 0).rgb + Src.SampleLevel(LinearSamp, i.uv + float2(t.x, t.y), 0).rgb;
    return float4(s / 16, 1);
}";

    public CinematicPost()
    {
        for (var i = 0; i < BloomLevels; i++) chain[i] = new OwnTexture(DXGI_FORMAT_R16G16B16A16_FLOAT);
        lumPass = new FullscreenPass("Cinematic metering", LumHlsl, 16, FullscreenPass.WriteAll());
        exposurePass = new FullscreenPass("Cinematic exposure", ExposureHlsl, sizeof(ExposureParams), FullscreenPass.AlphaBlendRgb());
        downPass = new FullscreenPass("Cinematic bloom down", DownHlsl, sizeof(ChainParams), FullscreenPass.WriteAll());
        upPass = new FullscreenPass("Cinematic bloom up", UpHlsl, sizeof(ChainParams), FullscreenPass.Add());
        focusPass = new FullscreenPass("Cinematic focus", FocusHlsl, sizeof(FocusParams), FullscreenPass.AlphaBlendRgb());
        dofPass = new FullscreenPass("Cinematic depth of field", DofHlsl, sizeof(DofParams), FullscreenPass.WriteAll());
    }

    /// <summary>Render thread. <paramref name="hdrSrv"/> is the HDR image (width x height); depth may be 0 (no DOF).</summary>
    public bool Run(nint hdrSrv, uint width, uint height, float adaptRate, bool bloom, ToneSettings s, nint depthSrv, float near)
    {
        SourceSrv = hdrSrv;
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try
        {
            if (!lumTex.Ensure(dev, 64, 36) || !exposureTex.Ensure(dev, 1, 1) || !focusTex.Ensure(dev, 1, 1) ||
                !dofTex.Ensure(dev, width, height)) { Error = "could not create exposure/focus textures"; return false; }
            uint w = width, h = height;
            for (var i = 0; i < BloomLevels; i++)
            {
                w = Math.Max(1, (w + 1) / 2);
                h = Math.Max(1, (h + 1) / 2);
                if (!chain[i].Ensure(dev, w, h)) { Error = "could not create bloom textures"; return false; }
            }
        }
        finally { ctx->Release(); dev->Release(); }

        Span<nint> one = stackalloc nint[1];
        if (s.DepthOfField && depthSrv != 0 && near > 0)
        {
            var character = RenderInfo.PlayerFocusDistance;
            var fixedFocus = s.DofFocusMode == 2 ? s.DofFocus : s.DofFocusMode == 0 && character > 0 ? character : -1;
            var fp = new FocusParams { Near = near, Reset = focusValid ? 0 : 1, Manual = fixedFocus > 0 ? 1 : 0, ManualDistance = Math.Max(0.3f, fixedFocus) };
            one[0] = depthSrv;
            if (!focusPass.Draw(focusTex, one, &fp)) { Error = focusPass.Error; return false; }
            focusValid = true;
            var scale = height / 1080f;
            var dp = new DofParams
            {
                TexelX = 1f / width, TexelY = 1f / height, Near = near, Strength = Math.Max(0, s.DofStrength) * scale,
                MaxBlur = Math.Clamp(s.DofMaxBlur, 1, 40) * scale, Bokeh = Math.Max(0, s.Bokeh),
            };
            Span<nint> dofIn = stackalloc nint[] { hdrSrv, depthSrv, (nint)focusTex.Srv };
            if (!dofPass.Draw(dofTex, dofIn, &dp)) { Error = dofPass.Error; return false; }
            hdrSrv = SourceSrv = (nint)dofTex.Srv;
        }
        else focusValid = false;

        var none = new ChainParams();
        one[0] = hdrSrv;
        if (!lumPass.Draw(lumTex, one, &none)) { Error = lumPass.Error; return false; }
        var ep = new ExposureParams { Reset = exposureValid ? 0 : 1, Rate = Math.Clamp(adaptRate, 0.001f, 1f) };
        one[0] = (nint)lumTex.Srv;
        if (!exposurePass.Draw(exposureTex, one, &ep)) { Error = exposurePass.Error; return false; }
        exposureValid = true;

        if (!bloom) return true;
        // Down: HDR -> 1/2 -> ... -> 1/64.
        uint srcW = width, srcH = height;
        var src = hdrSrv;
        for (var i = 0; i < BloomLevels; i++)
        {
            var p = new ChainParams { TexelX = 1f / srcW, TexelY = 1f / srcH, First = i == 0 ? 1 : 0 };
            one[0] = src;
            if (!downPass.Draw(chain[i], one, &p)) { Error = downPass.Error; return false; }
            src = (nint)chain[i].Srv;
            srcW = chain[i].Width;
            srcH = chain[i].Height;
        }
        // Up: add each smaller level onto the next larger one; chain[0] ends up holding all levels.
        for (var i = BloomLevels - 1; i > 0; i--)
        {
            var p = new ChainParams { TexelX = 1f / chain[i].Width, TexelY = 1f / chain[i].Height, Radius = 1 };
            one[0] = (nint)chain[i].Srv;
            if (!upPass.Draw(chain[i - 1], one, &p)) { Error = upPass.Error; return false; }
        }
        return true;
    }

    public void Reset() => exposureValid = false;

    public void Dispose()
    {
        lumPass.Dispose();
        exposurePass.Dispose();
        downPass.Dispose();
        upPass.Dispose();
        focusPass.Dispose();
        dofPass.Dispose();
        dofTex.Dispose();
        focusTex.Dispose();
        lumTex.Dispose();
        exposureTex.Dispose();
        foreach (var t in chain) t.Dispose();
    }
}
