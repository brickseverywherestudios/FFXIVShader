using System;
using System.Numerics;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Effect #3: the atmosphere. Runs at the start of the game's bloom/exposure chain (HDR scene
/// complete, first switch to Unk260 after the transparent pass), so the game's own bloom and
/// auto-exposure still apply on top. Steps:
///  1. Copy the HDR scene (Unk68) and build a 6-level bloom pyramid from it (13-tap downsample,
///     tent upsample). The smallest level also gives the scene's average brightness, which scales
///     the haze so it works day, night and indoors.
///  2. Light shafts: ray-march each view ray up to MaxDistance, testing the sun shadow map
///     (mapping decoded from the game's shader, see SunVisibility) at each step.
///  3. Composite into Unk68:
///     - relight: warm boost where the game's own sun-shadow mask (Unk48, copied when lighting
///       starts) says lit and the surface faces the sun; cool skylight tint in shade;
///     - aerial perspective: exponential height haze over the whole view distance (analytic beyond
///       the shaft range), sun-coloured and glowing towards the sun, sky-coloured elsewhere;
///     - bloom.
/// Also: the sun-shadow check view and the raw shadow dump (calibration/diagnostics).
/// </summary>
public sealed unsafe class VolumetricEffect : IDisposable
{
    public VolumetricSettings Settings;
    public volatile bool ShowShadowCheck;

    public string Status { get; private set; } = "Off.";
    public string CheckStatus { get; private set; } = "";
    public SunShadow Sun { get; }
    public ShadowDump Dump { get; }

    private const int BloomLevels = 6;

    private readonly FullscreenPass marchPass, compositePass, checkPass, downFirstPass, downPass, upPass;
    private readonly OwnTexture scatter = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private readonly OwnTexture sceneCopy = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private readonly OwnTexture[] bloom = new OwnTexture[BloomLevels];
    // The game reuses Unk48 later in the frame, so we keep a copy taken as lighting starts.
    private readonly OwnTexture maskCopy = new(DXGI_FORMAT_R8_UNORM);
    private bool maskCopied;
    private ID3D11DeviceContext* ctx;
    private ID3D11Device* device;

    private bool lightingSeen, transparentSeen, done, checkDrawn, ranThisFrame;
    private bool ranLastFrame;

    private static readonly int LightDiffuseOffset = RenderInfo.OffsetOf("LightDiffuse");
    private static readonly int UnkE0Offset = RenderInfo.OffsetOf("UnkE0");
    private static readonly int Unk260Offset = RenderInfo.OffsetOf("Unk260");
    private static readonly int Unk68Offset = RenderInfo.OffsetOf("Unk68");
    private static readonly int Unk48Offset = RenderInfo.OffsetOf("Unk48");

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float P11, P22, Near, Width;
        public float Height, MaxDistance, Density, Anisotropy;
        public Vector3 Color; public float Intensity;
        public int Steps, Unused0, Unused1; public float ShadowBias;
        public Vector4 InvView0, InvView1, InvView2, InvView3; // view -> world (row-vector convention)
        public float HeightFalloff, HeightOffset, AmbientIntensity, RelightStrength;
        public Vector3 AmbientColor; public float SunBoost;
        public Vector3 SunTint; public float BloomIntensity;
        public Vector3 ShadowTint; public float BloomRadius;
        public float TexelX, TexelY; public int FirstLevel; public float Pad0;
    }

    // Shared: constants, view-space reconstruction, sun shadow lookup, haze density.
    private const string Common = @"
Texture2D<float> Depth : register(t0);
Texture2D<float> ShadowAtlas : register(t1);
SamplerState PointSamp : register(s0);
SamplerState LinearSamp : register(s1);
cbuffer Params : register(b0)
{
    float P11; float P22; float Near; float Width;
    float Height; float MaxDistance; float Density; float Anisotropy;
    float3 Color; float Intensity;
    int Steps; int Unused0; int Unused1; float ShadowBias;
    float4 InvView0; float4 InvView1; float4 InvView2; float4 InvView3;
    float HeightFalloff; float HeightOffset; float AmbientIntensity; float RelightStrength;
    float3 AmbientColor; float SunBoost;
    float3 SunTint; float BloomIntensity;
    float3 ShadowTint; float BloomRadius;
    float TexelX; float TexelY; int FirstLevel; float Pad0;
};
// Copies of the game's per-cascade constants (rows 0-2: view -> atlas u, v, depth; row 6: distance range) and sun data.
cbuffer Cascade0 : register(b1) { float4 K0[8]; };
cbuffer Cascade1 : register(b2) { float4 K1[8]; };
cbuffer Cascade2 : register(b3) { float4 K2[8]; };
cbuffer Cascade3 : register(b4) { float4 K3[8]; };
cbuffer Cascade4 : register(b5) { float4 K4[8]; };
cbuffer SunData  : register(b6) { float4 SunRows[32]; };

float3 SunDirView() { return normalize(SunRows[1].xyz); }   // towards the sun, view space

float LinearDistance(float d) { return d > 0 ? Near / d : 1e6; }

float3 ViewPos(float2 uv)
{
    float dist = LinearDistance(Depth.SampleLevel(PointSamp, uv, 0));
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    return float3(ndc.x * dist / P11, ndc.y * dist / P22, -dist);
}

float3 ViewRay(float2 uv)
{
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    return normalize(float3(ndc.x / P11, ndc.y / P22, -1));
}

float3 ToWorldDir(float3 v) { return v.x * InvView0.xyz + v.y * InvView1.xyz + v.z * InvView2.xyz; }

float3 ToShadow(int k, float4 p)
{
    if (k == 0) return float3(dot(K0[0], p), dot(K0[1], p), dot(K0[2], p));
    if (k == 1) return float3(dot(K1[0], p), dot(K1[1], p), dot(K1[2], p));
    if (k == 2) return float3(dot(K2[0], p), dot(K2[1], p), dot(K2[2], p));
    if (k == 3) return float3(dot(K3[0], p), dot(K3[1], p), dot(K3[2], p));
    return float3(dot(K4[0], p), dot(K4[1], p), dot(K4[2], p));
}

// Row 6 of each cascade's constants: (from, to) view distance it covers.
float2 CascadeRange(int k)
{
    if (k == 0) return K0[6].xy;
    if (k == 1) return K1[6].xy;
    if (k == 2) return K2[6].xy;
    if (k == 3) return K3[6].xy;
    return K4[6].xy;
}

// 1 = sunlit, 0 = in shadow. Matches the game's own shadow-mask shader (decoded from its
// bytecode, verified at 97-98% pixel agreement): the cascade is chosen by view distance,
// its matrix maps straight into the whole atlas, and a point is lit when its depth <= the
// stored depth. Beyond the last cascade (300 m) counts as lit.
float SunVisibility(float3 viewPos, int taps)
{
    float4 p = float4(viewPos, 1);
    float dist = -viewPos.z;
    float result = 1;
    bool found = false;
    float2 texel = float2(1.0 / 2048.0, 1.0 / 10240.0);
    [unroll] for (int k = 0; k < 5; k++)
    {
        float2 range = CascadeRange(k);
        if (!found && dist > range.x && dist < range.y)
        {
            found = true;
            float3 s = ToShadow(k, p);
            float z = saturate(s.z) - ShadowBias;
            float lit = 0;
            [unroll] for (int t = 0; t < 4; t++)
            {
                if (t < taps)
                {
                    float2 o = taps > 1 ? (float2(t & 1, t >> 1) - 0.5) * texel : float2(0, 0);
                    lit += z <= ShadowAtlas.SampleLevel(PointSamp, s.xy + o, 0) ? 1.0 : 0.0;
                }
            }
            result = lit / taps;
        }
    }
    return result;
}

// Haze density at a height above the camera: thickest at the reference height, thinning upwards.
float HazeDensity(float heightAboveCamera)
{
    return Density * exp(-HeightFalloff * clamp(HeightOffset + heightAboveCamera, -300, 3000));
}

// Haze between the camera and distance t along a ray whose world direction has vertical part dirY.
float OpticalDepth(float t, float dirY)
{
    float k = HeightFalloff * dirY;
    float base = HazeDensity(0);
    if (abs(k) < 1e-5) return base * t;
    return base * (1 - exp(clamp(-k * t, -80, 80))) / k;
}

float Phase(float cosTheta, float g)
{
    float g2 = g * g;
    return (1 - g2) / (12.5663706 * pow(max(1 + g2 - 2 * g * cosTheta, 1e-4), 1.5));
}

float Luma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

static const float Bayer[16] = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };
";

    private const string MarchHlsl = Common + @"
// Output: rgb = sunlight scattered towards the camera within MaxDistance (shadowed by the shadow map).
float4 PSMain(VsOut i) : SV_Target
{
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    float3 dir = ViewRay(i.uv);
    float dist = d > 0 ? length(ViewPos(i.uv)) : 1e6;
    float len = min(dist, MaxDistance);

    uint2 q = uint2(i.pos.xy) % 4;
    float jitter = (Bayer[q.y * 4 + q.x] + 0.5) / 16;
    float stepLen = len / Steps;
    float dirY = normalize(ToWorldDir(dir)).y;

    float3 light = 0;
    float transmittance = 1;
    [loop] for (int s = 0; s < Steps; s++)
    {
        float t = (s + jitter) * stepLen;
        float density = HazeDensity(dirY * t);
        float lit = SunVisibility(dir * t, 1);
        light += lit * density * transmittance * stepLen;
        transmittance *= exp(-density * stepLen);
    }
    return float4(light * Phase(dot(dir, SunDirView()), Anisotropy) * Color * Intensity, 1);
}";

    // Bloom pyramid: 13-tap downsample (Karis-weighted on the first level to tame fireflies).
    private const string DownHlsl = Common + @"
Texture2D<float4> Src : register(t2);
float3 S(float2 uv) { return min(max(Src.SampleLevel(LinearSamp, uv, 0).rgb, 0), 60000); }
float3 KarisGroup(float3 a, float3 b, float3 c, float3 d)
{
    float wa = 1 / (1 + Luma(a)), wb = 1 / (1 + Luma(b)), wc = 1 / (1 + Luma(c)), wd = 1 / (1 + Luma(d));
    return (a * wa + b * wb + c * wc + d * wd) / (wa + wb + wc + wd);
}
float4 PSMain(VsOut i) : SV_Target
{
    float2 t = float2(TexelX, TexelY);
    float2 uv = i.uv;
    float3 a = S(uv + t * float2(-2, -2)), b = S(uv + t * float2(0, -2)), c = S(uv + t * float2(2, -2));
    float3 d = S(uv + t * float2(-1, -1)), e = S(uv + t * float2(1, -1));
    float3 f = S(uv + t * float2(-2, 0)), g = S(uv), h = S(uv + t * float2(2, 0));
    float3 j = S(uv + t * float2(-1, 1)), k = S(uv + t * float2(1, 1));
    float3 l = S(uv + t * float2(-2, 2)), m = S(uv + t * float2(0, 2)), n = S(uv + t * float2(2, 2));
    float3 r;
    if (FirstLevel != 0)
        r = KarisGroup(d, e, j, k) * 0.5 + (KarisGroup(a, b, f, g) + KarisGroup(b, c, g, h)
          + KarisGroup(f, g, l, m) + KarisGroup(g, h, m, n)) * 0.125;
    else
        r = (d + e + j + k) * 0.125 + (a + b + f + g) * 0.03125 + (b + c + g + h) * 0.03125
          + (f + g + l + m) * 0.03125 + (g + h + m + n) * 0.03125;
    return float4(r, 1);
}";

    // Bloom pyramid: 3x3 tent upsample, added into the next larger level.
    private const string UpHlsl = Common + @"
Texture2D<float4> Src : register(t2);
float4 PSMain(VsOut i) : SV_Target
{
    float2 t = float2(TexelX, TexelY) * BloomRadius;
    float3 r = Src.SampleLevel(LinearSamp, i.uv + t * float2(-1, -1), 0).rgb
             + Src.SampleLevel(LinearSamp, i.uv + t * float2( 0, -1), 0).rgb * 2
             + Src.SampleLevel(LinearSamp, i.uv + t * float2( 1, -1), 0).rgb
             + Src.SampleLevel(LinearSamp, i.uv + t * float2(-1,  0), 0).rgb * 2
             + Src.SampleLevel(LinearSamp, i.uv, 0).rgb * 4
             + Src.SampleLevel(LinearSamp, i.uv + t * float2( 1,  0), 0).rgb * 2
             + Src.SampleLevel(LinearSamp, i.uv + t * float2(-1,  1), 0).rgb
             + Src.SampleLevel(LinearSamp, i.uv + t * float2( 0,  1), 0).rgb * 2
             + Src.SampleLevel(LinearSamp, i.uv + t * float2( 1,  1), 0).rgb;
    return float4(r / 16, 0);
}";

    private const string CompositeHlsl = Common + @"
Texture2D<float4> Scatter : register(t2);
Texture2D<float4> Scene : register(t3);
Texture2D<float> GameMask : register(t4);
Texture2D<float4> Normals : register(t5);
Texture2D<float4> Bloom : register(t6);
Texture2D<float4> Lowest : register(t7);

// Light shafts, with a depth-aware 4x4 blur that removes the 4x4 jitter pattern without bleeding across edges.
float3 Shafts(float2 uv, float centre)
{
    float2 texel = float2(1 / Width, 1 / Height);
    float3 sum = 0; float weight = 0;
    [unroll] for (int y = -2; y <= 1; y++)
    [unroll] for (int x = -2; x <= 1; x++)
    {
        float2 suv = uv + float2(x, y) * texel;
        float dist = LinearDistance(Depth.SampleLevel(PointSamp, suv, 0));
        float w = exp(-abs(dist - centre) / (centre * 0.05 + 0.05));
        sum += Scatter.SampleLevel(PointSamp, suv, 0).rgb * w;
        weight += w;
    }
    return sum / max(weight, 1e-4);
}

// Average scene brightness, from the smallest bloom level (computed before any upsampling).
float AverageBrightness()
{
    float sum = 0;
    [unroll] for (int y = 0; y < 3; y++)
    [unroll] for (int x = 0; x < 3; x++)
        sum += Luma(Lowest.SampleLevel(LinearSamp, float2(x + 0.5, y + 0.5) / 3, 0).rgb);
    return max(sum / 9, 1e-4);
}

float4 PSMain(VsOut i) : SV_Target
{
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    bool sky = d <= 0;
    float3 scene = Scene.SampleLevel(PointSamp, i.uv, 0).rgb;
    float3 dirV = ViewRay(i.uv);
    float dist = sky ? 20000 : length(ViewPos(i.uv));
    float3 dirW = normalize(ToWorldDir(dirV));
    float3 sunV = SunDirView();
    float3 sunW = normalize(ToWorldDir(sunV));
    float sunUp = saturate(sunW.y * 4 + 0.2);                 // fade sun effects as it sets
    float brightness = AverageBrightness();

    // Relight: warm boosted sunlight where lit and facing the sun, cool skylight in shade.
    if (!sky && RelightStrength > 0)
    {
        float vis = GameMask.SampleLevel(PointSamp, i.uv, 0);
        float3 n = normalize(Normals.SampleLevel(PointSamp, i.uv, 0).rgb * 2 - 1);
        float lit = vis * smoothstep(0.0, 0.35, dot(n, sunW)) * sunUp;
        float3 mult = lerp(ShadowTint, SunTint * (1 + SunBoost), lit);
        scene *= lerp(1, mult, RelightStrength);
    }

    // Aerial perspective: height haze over the whole distance.
    float nearLen = min(dist, MaxDistance);
    float T = exp(-OpticalDepth(dist, dirW.y));
    float TNear = exp(-OpticalDepth(nearLen, dirW.y));
    float phase = Phase(dot(dirV, sunV), Anisotropy);
    float3 sunNear = Shafts(i.uv, sky ? 1e6 : dist);                             // shadowed
    float3 sunFar = (TNear - T) * phase * Color * Intensity;                     // beyond shaft range
    float3 skyLight = (1 - T) * AmbientColor * AmbientIntensity;
    float3 haze = ((sunNear + sunFar) * sunUp + skyLight) * brightness * 2;

    float3 glow = Bloom.SampleLevel(LinearSamp, i.uv, 0).rgb / 6 * BloomIntensity;
    return float4(scene * T + haze + glow, 1);
}";

    private const string CheckHlsl = Common + @"
Texture2D<float> GameMaskCheck : register(t2);

float4 PSMain(VsOut i) : SV_Target
{
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    float game = GameMaskCheck.SampleLevel(PointSamp, i.uv, 0);
    if (d <= 0) return float4(0.2, 0.3, 0.5, 1);                    // sky
    float ours = SunVisibility(ViewPos(i.uv), 4);
    if (i.uv.x < 0.5) return float4(game.xxx, 1);                    // left: game's own mask
    if (abs(i.uv.x - 0.5) < 0.0015) return float4(1, 1, 1, 1);
    if (abs(ours - game) > 0.5) return float4(1, 0.1, 0.1, 1);       // red: disagreement
    return float4(ours.xxx, 1);                                      // right: ours
}";

    public VolumetricEffect(VolumetricSettings settings, string captureDir)
    {
        Settings = settings;
        Sun = new SunShadow();
        Dump = new ShadowDump(captureDir);
        for (var i = 0; i < BloomLevels; i++) bloom[i] = new OwnTexture(DXGI_FORMAT_R16G16B16A16_FLOAT);
        marchPass = new FullscreenPass("Atmosphere march", MarchHlsl, sizeof(Params), FullscreenPass.WriteAll());
        compositePass = new FullscreenPass("Atmosphere composite", CompositeHlsl, sizeof(Params), FullscreenPass.OverwriteRgb());
        checkPass = new FullscreenPass("Shadow check", CheckHlsl, sizeof(Params), FullscreenPass.OverwriteRgb());
        downFirstPass = new FullscreenPass("Bloom down (first)", DownHlsl, sizeof(Params), FullscreenPass.WriteAll());
        downPass = new FullscreenPass("Bloom down", DownHlsl, sizeof(Params), FullscreenPass.WriteAll());
        upPass = new FullscreenPass("Bloom up", UpHlsl, sizeof(Params), FullscreenPass.Add());
        try { D3DUtil.GetGameDevice(out ctx, out device); }
        catch (Exception e) { Status = "Init failed: " + e.Message; }
        foreach (var p in new[] { marchPass, compositePass, checkPass, downFirstPass, downPass, upPass })
            if (!p.Ready) Status = "Init failed: " + p.Error;
    }

    private bool Ready => marchPass.Ready && compositePass.Ready && checkPass.Ready &&
                          downFirstPass.Ready && downPass.Ready && upPass.Ready && device != null;

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        Sun.OnSetTarget(cmd);
        var s = Settings;
        if (!Ready || !(s.Enabled || ShowShadowCheck || Dump.Requested) || cmd->RenderTargetCount < 1) return;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var target = (nint)cmd->RenderTargets[0].Value;

        if (target == (nint)RenderInfo.TextureAt(rtm, LightDiffuseOffset))
        {
            if (!lightingSeen && (ShowShadowCheck || s.Enabled)) CopyGameMask(rtm);
            if (!lightingSeen && Dump.Requested) QueueDump(rtm);
            lightingSeen = true;
        }
        if (lightingSeen && target == (nint)RenderInfo.TextureAt(rtm, UnkE0Offset)) transparentSeen = true;

        // HDR scene complete, the game's bloom/exposure is about to start: add the atmosphere.
        if (s.Enabled && !done && transparentSeen && target == (nint)RenderInfo.TextureAt(rtm, Unk260Offset))
        {
            done = true;
            RunAtmosphere(rtm);
        }

        // Shadow check view, just before the UI.
        if (ShowShadowCheck && !checkDrawn)
        {
            var dev = Device.Instance();
            if (dev != null && dev->SwapChain != null && target == (nint)dev->SwapChain->BackBuffer)
            {
                checkDrawn = true;
                DrawCheck(rtm);
            }
        }
    }

    private Params MakeParams(uint width, uint height)
    {
        var s = Settings;
        var cam = RenderInfo.GetRenderCamera();
        var p = new Params
        {
            P11 = cam != null ? cam->ProjectionMatrix.M11 : 1.37f,
            P22 = cam != null ? cam->ProjectionMatrix.M22 : 2.43f,
            Near = cam != null ? cam->NearPlane : 0.1f,
            Width = width,
            Height = height,
            MaxDistance = Math.Max(5f, s.MaxDistance),
            Density = Math.Max(0f, s.Density),
            Anisotropy = Math.Clamp(s.Anisotropy, -0.95f, 0.95f),
            Color = s.Color,
            Intensity = Math.Max(0f, s.Intensity),
            Steps = Math.Clamp(s.Steps, 4, 128),
            ShadowBias = s.ShadowBias,
            HeightFalloff = Math.Max(0f, s.HeightFalloff),
            HeightOffset = s.HeightOffset,
            AmbientIntensity = Math.Max(0f, s.AmbientIntensity),
            AmbientColor = s.AmbientColor,
            RelightStrength = Math.Clamp(s.RelightStrength, 0f, 1f),
            SunBoost = Math.Max(0f, s.SunBoost),
            SunTint = s.SunTint,
            ShadowTint = s.ShadowTint,
            BloomIntensity = Math.Max(0f, s.BloomIntensity),
            BloomRadius = Math.Max(0.1f, s.BloomRadius),
        };
        if (cam != null)
        {
            // Inverse of the camera's view matrix (row-vector convention; its 4th column reads as 0).
            var v = (Matrix4x4)cam->ViewMatrix;
            v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
            if (Matrix4x4.Invert(v, out var inv))
            {
                p.InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0);
                p.InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0);
                p.InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0);
                p.InvView3 = new Vector4(inv.M41, inv.M42, inv.M43, 1);
            }
        }
        return p;
    }

    private void RunAtmosphere(RenderTargetManager* rtm)
    {
        Span<nint> cbs = stackalloc nint[6];
        if (!Sun.TryGetBuffers(cbs)) { Status = $"No sun data this frame ({Sun.CascadesThisFrame}/5 cascades; indoors?)."; return; }
        var depth = rtm->DepthStencil;
        var scene = RenderInfo.TextureAt(rtm, Unk68Offset);
        var normals = rtm->GBuffers[4].Value;
        var atlas = Sun.AtlasSrv;
        if (depth == null || scene == null || normals == null || atlas == 0 || scene->D3D11Texture2D == null)
        {
            Status = "Skipped: a required texture is missing.";
            return;
        }
        uint w = scene->ActualWidth, h = scene->ActualHeight;
        if (!scatter.Ensure(device, w, h) || !sceneCopy.Ensure(device, w, h)) { Status = "Could not create textures."; return; }
        for (var i = 0; i < BloomLevels; i++)
            if (!bloom[i].Ensure(device, Math.Max(1u, w >> (i + 1)), Math.Max(1u, h >> (i + 1)))) { Status = "Could not create bloom textures."; return; }

        var depthSrv = FullscreenPass.Srv(depth);

        // 1. Copy the HDR scene and build the bloom pyramid from it.
        ctx->CopyResource((ID3D11Resource*)sceneCopy.Texture, (ID3D11Resource*)scene->D3D11Texture2D);
        Span<nint> inputs = stackalloc nint[3];
        inputs[0] = depthSrv;
        inputs[1] = atlas;
        for (var i = 0; i < BloomLevels; i++)
        {
            var src = i == 0 ? sceneCopy : bloom[i - 1];
            var p = MakeParams(w, h);
            p.TexelX = 1f / src.Width;
            p.TexelY = 1f / src.Height;
            p.FirstLevel = i == 0 ? 1 : 0;
            inputs[2] = (nint)src.Srv;
            var pass = i == 0 ? downFirstPass : downPass;
            if (!pass.Draw(bloom[i], inputs, &p)) { Status = "Bloom down: " + pass.Error; return; }
        }
        for (var i = BloomLevels - 2; i >= 0; i--)
        {
            var src = bloom[i + 1];
            var p = MakeParams(w, h);
            p.TexelX = 1f / src.Width;
            p.TexelY = 1f / src.Height;
            inputs[2] = (nint)src.Srv;
            if (!upPass.Draw(bloom[i], inputs, &p)) { Status = "Bloom up: " + upPass.Error; return; }
        }

        // 2. Light shafts.
        var mp = MakeParams(w, h);
        Span<nint> marchIn = stackalloc nint[] { depthSrv, atlas };
        if (!marchPass.Draw(scatter, marchIn, &mp, cbs)) { Status = "March pass: " + marchPass.Error; return; }

        // 3. Composite into the HDR scene. Without a fresh game mask, relighting is skipped.
        if (!maskCopied) mp.RelightStrength = 0;
        var maskSrv = maskCopied ? (nint)maskCopy.Srv : (nint)sceneCopy.Srv;
        Span<nint> compIn = stackalloc nint[]
        {
            depthSrv, atlas, (nint)scatter.Srv, (nint)sceneCopy.Srv, maskSrv,
            FullscreenPass.Srv(normals), (nint)bloom[0].Srv, (nint)bloom[BloomLevels - 1].Srv,
        };
        if (!compositePass.Draw(scene, compIn, &mp, cbs)) { Status = "Composite pass: " + compositePass.Error; return; }
        ranThisFrame = true;
        Status = "Running.";
    }

    private void QueueDump(RenderTargetManager* rtm)
    {
        Span<nint> cbs = stackalloc nint[6];
        if (!Sun.TryGetBuffers(cbs)) return; // try again next frame
        var depth = rtm->DepthStencil;
        var mask = RenderInfo.TextureAt(rtm, Unk48Offset);
        var atlas = RenderInfo.TextureAt(rtm, RenderInfo.OffsetOf("Unk128"));
        if (depth == null || mask == null || atlas == null) return;

        var cam = RenderInfo.GetRenderCamera();
        var meta = new System.Text.StringBuilder();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        meta.AppendLine($"cascadesThisFrame {Sun.CascadesThisFrame}");
        if (cam != null)
        {
            meta.AppendLine($"P11 {cam->ProjectionMatrix.M11.ToString("R", inv)}");
            meta.AppendLine($"P22 {cam->ProjectionMatrix.M22.ToString("R", inv)}");
            meta.AppendLine($"Near {cam->NearPlane.ToString("R", inv)}");
            var v = (Matrix4x4)cam->ViewMatrix;
            meta.AppendLine($"View {v.M11} {v.M12} {v.M13} | {v.M21} {v.M22} {v.M23} | {v.M31} {v.M32} {v.M33} | {v.M41} {v.M42} {v.M43}");
        }
        Dump.Queue(ctx, device,
            new[] { ("depth.bin", (nint)depth->D3D11Texture2D), ("mask.bin", (nint)mask->D3D11Texture2D), ("atlas.bin", (nint)atlas->D3D11Texture2D) },
            new[] { ("cascade0.txt", cbs[0]), ("cascade1.txt", cbs[1]), ("cascade2.txt", cbs[2]),
                    ("cascade3.txt", cbs[3]), ("cascade4.txt", cbs[4]), ("sun.txt", cbs[5]) },
            meta.ToString());
    }

    private void CopyGameMask(RenderTargetManager* rtm)
    {
        maskCopied = false;
        var mask = RenderInfo.TextureAt(rtm, Unk48Offset);
        if (mask == null || mask->D3D11Texture2D == null) return;
        if (!maskCopy.Ensure(device, mask->ActualWidth, mask->ActualHeight)) return;
        ctx->CopyResource((ID3D11Resource*)maskCopy.Texture, (ID3D11Resource*)mask->D3D11Texture2D);
        maskCopied = true;
    }

    private void DrawCheck(RenderTargetManager* rtm)
    {
        Span<nint> cbs = stackalloc nint[6];
        if (!Sun.TryGetBuffers(cbs)) { CheckStatus = $"No sun shadow data this frame ({Sun.CascadesThisFrame}/5 cascades)."; return; }
        var depth = rtm->DepthStencil;
        var atlas = Sun.AtlasSrv;
        var target = rtm->ToneAdjustSource;
        if (depth == null || !maskCopied || atlas == 0 || target == null) { CheckStatus = "A required texture is missing."; return; }
        var p = MakeParams(target->ActualWidth, target->ActualHeight);
        Span<nint> inputs = stackalloc nint[] { FullscreenPass.Srv(depth), atlas, (nint)maskCopy.Srv };
        CheckStatus = checkPass.Draw(target, inputs, &p, cbs) ? "Showing." : "Failed: " + checkPass.Error;
    }

    /// <summary>Render thread, once per frame from the Present hook.</summary>
    public void OnPresent()
    {
        ranLastFrame = ranThisFrame;
        ranThisFrame = false;
        lightingSeen = transparentSeen = done = checkDrawn = false;
        maskCopied = false;
        Dump.ReadbackIfPending(ctx);
        Sun.OnPresent();
        if (!Ready) return;
        if (!Settings.Enabled) Status = "Off.";
        else if (!ranLastFrame && Status == "Running.") Status = "Waiting: the expected passes were not seen this frame.";
    }

    public void Dispose()
    {
        foreach (var p in new[] { marchPass, compositePass, checkPass, downFirstPass, downPass, upPass }) p.Dispose();
        scatter.Dispose();
        sceneCopy.Dispose();
        maskCopy.Dispose();
        foreach (var b in bloom) b.Dispose();
        Sun.Dispose();
        D3DUtil.Release(ref device);
        D3DUtil.Release(ref ctx);
    }
}
