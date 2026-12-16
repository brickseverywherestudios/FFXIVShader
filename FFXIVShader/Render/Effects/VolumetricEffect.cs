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
/// The atmosphere: physical sky, volumetric clouds, god rays and distance haze. Runs at the start of the
/// game's bloom/exposure chain (HDR scene complete, first switch to Unk260 after the transparent pass), so
/// the game's own bloom and auto-exposure still apply on top. Steps:
///  1. Copy the HDR scene (Unk68) and shrink it in 6 steps: the smallest level gives the scene's average
///     brightness, which scales the haze so it works day, night and indoors.
///  2. Sky calibration (our sky's brightness -> the game's) and half-resolution clouds + god rays. How much
///     cloud there is follows the game's weather (<see cref="WeatherClouds"/>).
///  3. Light shafts: march each view ray up to MaxDistance through the game's sun shadow map.
///  4. Composite into Unk68: sky, cloud shadows on the ground, clouds, aerial perspective.
/// It does no surface lighting and no bloom: those belong to GiEffect's relight and to the tonemap stage.
/// Also: the sun-shadow check view and the raw shadow dump (diagnostics).
/// </summary>
public sealed unsafe class VolumetricEffect : IDisposable
{
    public VolumetricSettings Settings;
    public volatile bool ShowShadowCheck;

    public string Status { get; private set; } = "Off.";
    public string CheckStatus { get; private set; } = "";
    public SunShadow Sun { get; }
    public ShadowDump Dump { get; }

    private const int ShrinkLevels = 6;

    /// <summary>The cloud look for the game's current weather (updated on the game thread).</summary>
    public WeatherClouds Weather { get; } = new();

    private readonly FullscreenPass marchPass, compositePass, checkPass, shrinkFirstPass, shrinkPass;
    private readonly FullscreenPass cloudPass, cloudTemporalPass, calibPass;
    private readonly OwnTexture cloudRaw = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private readonly OwnTexture[] cloudHistory = { new(DXGI_FORMAT_R16G16B16A16_FLOAT), new(DXGI_FORMAT_R16G16B16A16_FLOAT) };
    private readonly OwnTexture calib = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private readonly CloudNoise noise = new();
    private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    private int cloudFrame, historyIndex;
    private nint shapeSrv, detailSrv; // cloud noise volumes, once uploaded
    private bool calibValid, historyValid;
    private Vector4 prevView0, prevView1, prevView2;
    private Vector3 prevCamPos;
    private readonly OwnTexture scatter = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private readonly OwnTexture sceneCopy = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private readonly OwnTexture[] shrunk = new OwnTexture[ShrinkLevels];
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
        public float HeightFalloff, HeightOffset, AmbientIntensity, Pad1;
        public Vector3 AmbientColor; public float Pad2;
        public float TexelX, TexelY; public int FirstLevel; public float Pad0;
        // Sky and clouds.
        public float Time, CloudCoverage, CloudDensity, CloudBottom;
        public float CloudThickness, CloudScale, CloudSunLight, CloudAmbient;
        public float WindX, WindZ, SkyMix, CloudShadow;
        public float SunIntensity, CloudFade, SunDisk, Frame;
        public int CloudSteps, Flags, Reset; public float BeamStrength;
        public Vector4 PrevView0, PrevView1, PrevView2; // last frame's world -> view rotation, as rows for dot()
        public Vector4 VisibleSun; // xyz = direction to the visible sun/moon (world), w = 1 if known
        public float Daylight;     // 1 = day (the sun is the visible body), 0 = night (the moon)
        public Vector3 PrevCamPos; // last frame's camera position (re-projecting the rays on terrain)
        public float RayHaze, RayHazeHeight, CloudBlend, CloudNoClamp;
        public Vector4 ShadowLight; // xyz = towards the light that casts shadows (SunState.ToVisibleBody), w = 1 if the game's cascades are here
        public Vector4 CloudMap;    // the cloud shadow map: world x, z of its centre, its size, 0
    }

    private const int FlagClouds = 1, FlagSky = 2, FlagMask = 4, FlagFalling = 8, FlagRealAir = 16;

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
    float HeightFalloff; float HeightOffset; float AmbientIntensity; float Pad1;
    float3 AmbientColor; float Pad2;
    float TexelX; float TexelY; int FirstLevel; float Pad0;
    float Time; float CloudCoverage; float CloudDensity; float CloudBottom;
    float CloudThickness; float CloudScale; float CloudSunLight; float CloudAmbient;
    float WindX; float WindZ; float SkyMix; float CloudShadow;
    float SunIntensity; float CloudFade; float SunDisk; float Frame;
    int CloudSteps; int Flags; int Reset; float BeamStrength;
    float4 PrevView0; float4 PrevView1; float4 PrevView2;
    float4 VisibleSun;   // direction to the visible sun/moon (world), w = 1 if known (EnvManager + 0x690)
    float Daylight;      // 1 = day (sun), 0 = night (moon): our sky and sun disk only by day
    float3 PrevCamPos;
    float RayHaze; float RayHazeHeight; float CloudBlend; float CloudNoClamp;   // temporal blend; photo mode
    float4 ShadowLight;  // towards the shadow-casting light (world); w = 1 when the game's shadow cascades are bound
    float4 CloudMap;     // the cloud shadow map: world x, z of its centre, its size
};
static const int FlagClouds = 1, FlagSky = 2, FlagMask = 4, FlagFalling = 8, FlagRealAir = 16;
// Copies of the game's per-cascade constants (rows 0-2: view -> atlas u, v, depth; row 6: distance range) and sun data.
cbuffer Cascade0 : register(b1) { float4 K0[8]; };
cbuffer Cascade1 : register(b2) { float4 K1[8]; };
cbuffer Cascade2 : register(b3) { float4 K2[8]; };
cbuffer Cascade3 : register(b4) { float4 K3[8]; };
cbuffer Cascade4 : register(b5) { float4 K4[8]; };
cbuffer SunData  : register(b6) { float4 SunRows[32]; };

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

    private const string CloudCommon = @"
// ---------------- Sky and clouds (shared by the calibration, cloud, temporal and composite passes).
// 2x1: [0] the game's average sky colour, [1] our sky -> game units (rgb). Zero = not seen yet.
Texture2D<float4> Calib : register(t9);
Texture3D<float4> ShapeNoise : register(t10);    // Render/Effects/CloudNoise.cs: r Perlin-Worley, gba Worley fBm
Texture3D<float4> DetailNoise : register(t11);   // rgb Worley fBm (edge erosion)
SamplerState WrapSamp : register(s2);

static const float EarthR = 6360, AtmoR = 6420;                 // km
static const float3 BetaR = float3(5.8e-3, 13.5e-3, 33.1e-3);   // Rayleigh scattering per km
static const float BetaM = 8e-3;                                // Mie scattering per km (clear air; higher = wider sun glare)
static const float PlanetR = 40000;                             // cloud-layer curvature radius (world units)

float2 RaySphere(float3 o, float3 d, float r)
{
    float b = dot(o, d), c = dot(o, o) - r * r, h = b * b - c;
    if (h < 0) return float2(-1, -1);
    h = sqrt(h);
    return float2(-b - h, -b + h);
}

float HG(float mu, float g)   // Henyey-Greenstein, scaled so that even scattering = 1
{
    float g2 = g * g;
    return (1 - g2) / pow(max(1 + g2 - 2 * g * mu, 1e-4), 1.5);
}

float3 GameSkyColour() { return Calib.Load(int3(0, 0, 0)).rgb; }

// The light that casts shadows: the sun as drawn (SunState.ToVisibleBody), not the game's raised shadow light.
float3 ShadowSunW() { return normalize(ShadowLight.xyz); }

// The sun (or moon) as the player sees it, read from the game's environment state. The shadow light is
// kept elsewhere by the game; that one stays for shadows only.
float3 VisibleSunW()
{
    if (VisibleSun.w > 0.5) return normalize(VisibleSun.xyz);
    return ShadowSunW();
}
float3 SkyToGame() { return Calib.Load(int3(1, 0, 0)).rgb; }

// Sunlight left after crossing the atmosphere from an altitude (km): reddens and dims at sunset.
float3 SunTransmittance(float3 sunDir, float altKm)
{
    float3 o = float3(0, EarthR + altKm, 0);
    if (RaySphere(o, sunDir, EarthR).x > 0) return 0;
    float len = RaySphere(o, sunDir, AtmoR).y, ds = len / 6, odR = 0, odM = 0;
    [unroll] for (int k = 0; k < 6; k++)
    {
        float h = length(o + sunDir * (k + 0.5) * ds) - EarthR;
        odR += exp(-h / 8) * ds;
        odM += exp(-h / 1.2) * ds;
    }
    return exp(-(BetaR * odR + BetaM * 1.1 * odM));
}

// Physical sky (Rayleigh + Mie), radiance for a sun of intensity SunIntensity. Sunlight scattered once is
// integrated along the ray, with samples packed towards the camera: near the horizon the path is hundreds of km
// long, and evenly spaced samples skip the first km where the blue light is scattered (it made a yellow-green
// horizon at noon). 24 such steps match a 200-step reference. Light scattered more than once is a faint, even,
// blue fill (SkyFill), fading as the sun sets.
static const float3 SkyFill = float3(0.010, 0.015, 0.023);
float3 SkyRadiance(float3 dir, float3 sunDir)
{
    float3 o = float3(0, EarthR + 0.3, 0);
    float tMax = RaySphere(o, dir, AtmoR).y;
    float ground = RaySphere(o, dir, EarthR).x;
    if (ground > 0) tMax = ground;
    float odR = 0, odM = 0, prev = 0;
    float3 sumR = 0, sumM = 0, fill = 0;
    [loop] for (int s = 0; s < 24; s++)
    {
        float f = (s + 1) / 24.0, end = tMax * f * f, ds = end - prev;
        float3 p = o + dir * (prev + end) * 0.5;
        prev = end;
        float h = length(p) - EarthR;
        float dR = exp(-h / 8) * ds, dM = exp(-h / 1.2) * ds;
        odR += dR * 0.5; odM += dM * 0.5;                   // up to the middle of this step
        fill += exp(-(BetaR * odR + BetaM * 1.1 * odM)) * (BetaR * dR + BetaM * dM);
        if (RaySphere(p, sunDir, EarthR).x <= 0)            // else in the planet's shadow
        {
            float lLen = RaySphere(p, sunDir, AtmoR).y, lds = lLen / 4, lR = 0, lM = 0;
            [unroll] for (int k = 0; k < 4; k++)
            {
                float lh = length(p + sunDir * (k + 0.5) * lds) - EarthR;
                lR += exp(-lh / 8) * lds;
                lM += exp(-lh / 1.2) * lds;
            }
            float3 T = exp(-(BetaR * (odR + lR) + BetaM * 1.1 * (odM + lM)));
            sumR += T * dR;
            sumM += T * dM;
        }
        odR += dR * 0.5; odM += dM * 0.5;
    }
    float mu = dot(dir, sunDir);
    float phaseR = 3.0 / (16 * 3.14159265) * (1 + mu * mu);
    float phaseM = HG(mu, 0.76) / (4 * 3.14159265);
    return SunIntensity * (sumR * BetaR * phaseR + sumM * BetaM * phaseM + fill * SkyFill * saturate((sunDir.y + 0.1) / 0.4));
}

// Cloud layer height fraction (0 = base, 1 = top) of a world point, on a gently curved layer around the camera.
float CloudHeightFrac(float3 p)
{
    float3 centre = InvView3.xyz - float3(0, PlanetR, 0);
    return (length(p - centre) - PlanetR - CloudBottom) / CloudThickness;
}

// Cloud density (extinction per world unit) at a world point, shaped the Nubis way (Schneider):
// base shape = Perlin-Worley pushed by Worley fBm; a cumulus height profile; coverage cuts it so only
// the densest parts survive (sharp, defined edges); detail noise erodes those edges into cauliflower
// billows at the top and wisps at the base. detail = false gives the cheap coarse shape.
static const float EdgeWidth = 0.2;   // how quickly density rises inside the cloud edge (smaller = crisper)
float Remap(float v, float lo, float hi, float newLo, float newHi) { return newLo + (v - lo) / max(hi - lo, 1e-5) * (newHi - newLo); }

float CloudDensityAt(float3 p, bool detail)
{
    float hf = CloudHeightFrac(p);
    if (hf <= 0 || hf >= 1) return 0;
    float3 wind = float3(WindX, 0, WindZ) * Time;
    float3 q = (p + wind) / CloudScale;
    float hq = hf * CloudThickness / CloudScale;
    float3 sp = float3(q.x, hq, q.z) + float3(0.1, 0, 0.05) * hf;          // slight lean with height

    // Where in the sky there are clouds: very low-frequency noise as a weather map (+-0.3 coverage). The
    // variation shrinks with the coverage, so a clear sky really is clear and clouds can fade out to nothing.
    float weather = ShapeNoise.SampleLevel(WrapSamp, float3(q.x * 0.13, 0.31, q.z * 0.13), 0).r;
    float coverage = saturate(CloudCoverage + (weather - 0.5) * 0.6 * saturate(CloudCoverage * 3));

    // Base shape (noise channels are normalised to 0..1): Perlin-Worley, broken up by Worley fBm.
    float4 n = ShapeNoise.SampleLevel(WrapSamp, sp, 0);
    float fbm = n.g * 0.625 + n.b * 0.25 + n.a * 0.125;
    float base = n.r - (1 - fbm) * 0.3;

    // Cumulus profile: rounded base over the bottom 8%, full in the middle, tapering to round tops.
    float profile = saturate(Remap(hf, 0.0, 0.08, 0, 1)) * saturate(Remap(hf, 0.35, 1.0, 1, 0));

    // Coverage keeps only the densest parts (so about that fraction of the sky has cloud), with
    // defined edges; density then rises quickly towards the cores.
    float c = saturate(Remap(base * profile, 1 - coverage, 1 - coverage + EdgeWidth, 0, 1));
    if (detail && c > 0)
    {
        float3 dn = DetailNoise.SampleLevel(WrapSamp, sp * 9.3 + float3(0, -Time * 0.002, 0), 0).rgb;
        float dfbm = dn.r * 0.625 + dn.g * 0.25 + dn.b * 0.125;
        float erode = lerp(dfbm, 1 - dfbm, saturate(hf * 6));             // wisps low, billows high
        c = saturate(Remap(c, erode * 0.45, 1, 0, 1));
    }
    return c * CloudDensity;
}

// Distance along a ray from the camera where it enters / leaves the cloud layer.
bool CloudSpan(float3 dir, out float t0, out float t1)
{
    float3 o = float3(0, PlanetR, 0);                 // camera relative to the layer's centre
    float2 inner = RaySphere(o, dir, PlanetR + CloudBottom);
    float2 outer = RaySphere(o, dir, PlanetR + CloudBottom + CloudThickness);
    t0 = 0; t1 = 0;
    if (CloudBottom > 0) { t0 = inner.y; t1 = outer.y; }                 // below the clouds
    else if (CloudBottom + CloudThickness > 0) { t0 = 0; t1 = outer.y; } // inside them
    else                                                                  // above them
    {
        if (outer.x <= 0) return false;
        t0 = outer.x;
        t1 = inner.x > 0 ? inner.x : outer.y;
    }
    return t1 > t0;
}

// Shadow of the clouds on a world point: march a few samples up through the layer towards the sun.
float CloudShadowAt(float3 p, float3 sunW)
{
    if (sunW.y < 0.02) return 1;
    float od = 0;
    float hf0 = CloudHeightFrac(p);
    float toBase = max(0, -hf0) * CloudThickness / sunW.y;
    float through = CloudThickness / sunW.y;
    [unroll] for (int k = 0; k < 4; k++)
        od += CloudDensityAt(p + sunW * (toBase + (k + 0.5) / 4 * through), false) * through / 4;
    return exp(-od);
}

// Sun radiance reaching the clouds (reddened at sunset), in game units. HG() is scaled so even
// scattering = 1, hence the 1/(4 pi).
float3 CloudSunColour(float3 sunW)
{
    return SunTransmittance(sunW, (CloudBottom + CloudThickness * 0.5) / 1000 + 0.5) * SunIntensity * SkyToGame()
         * CloudSunLight * 0.55 / (4 * 3.14159265);
}

// Sun rays: sunlight scattered by the air between the camera and the cloud base, missing wherever the
// clouds shadow it, so light streams through the gaps. Thin air that thins out with height.
// God rays: a layer of hazy air (thinning with height) between the camera and the cloud base, lit by the
// sun wherever the clouds above let it through and dimming whatever is behind it. Lit columns glow,
// shadowed ones stay dark: crepuscular rays. Returns the light added; airT = how much of the
// background still shows through.
float3 SunBeams(float3 dirW, float3 sunW, float sceneDist, float jitter, out float airT)
{
    airT = 1;
    if (RayHaze <= 0) return 0;
    // Over the sky only a few km: the game's sky already contains its own distant atmosphere.
    float len = min(sceneDist, sceneDist > 1e5 ? 4000 : 16000);
    float c0, c1;
    if (CloudBottom > 0 && dirW.y > 0 && CloudSpan(dirW, c0, c1)) len = min(len, c0);
    float3 sunLight = CloudSunColour(sunW) * BeamStrength * lerp(0.3, 1, Daylight);
    float3 ambient = GameSkyColour() * 0.35;
    float mu = dot(dirW, sunW);
    float phase = lerp(HG(mu, 0.5), 1, 0.3);                      // a soft glow towards the sun, visible from the side
    bool sunUpHere = sunW.y > 0.02;
    float dt = len / 40;
    float3 L = 0;
    [loop] for (int k = 0; k < 40; k++)
    {
        float t = (k + jitter) * dt;
        float h = dirW.y * t;                                        // height above the camera
        float sigma = RayHaze * min(exp(-h / max(RayHazeHeight, 10)), 3);   // denser in valleys, thin aloft
        float stepT = exp(-sigma * dt);
        float lit = sunUpHere ? CloudShadowAt(InvView3.xyz + dirW * t, sunW) : 0;
        L += airT * (sunLight * phase * lit + ambient) * (1 - stepT);
        airT *= stepT;
    }
    return L;
}
";

    // Clouds, pass 1 (half resolution): ray-march the cloud layer along each view ray.
    // Output: rgb = light scattered towards the camera (game units), a = transmittance.
    // The cloud layer along one view ray: rgb = light scattered towards the eye (game units), a = transmittance.
    // Shared by the screen clouds and the sky map the path tracer lights the world with.
    private const string CloudMarch = @"
float4 MarchCloudLayer(float3 dirW, float sceneDist, float jitter, int steps)
{
    float t0, t1;
    float3 sunW = VisibleSunW();
    // From below, a cloud layer can't be seen under the horizon (only its far side, through the planet).
    bool hasSpan = CloudSpan(dirW, t0, t1) && !(CloudBottom > 0 && dirW.y < 0);
    t1 = min(min(t1, sceneDist), t0 + 30000);
    if (!hasSpan || t1 <= t0) return float4(0, 0, 0, 1);

    float3 sunLight = CloudSunColour(sunW);
    float3 ambient = GameSkyColour() * CloudAmbient;
    float mu = dot(dirW, sunW);
    // Phase: a moderate forward lobe (silver lining) plus a back lobe, never a blinding spike.
    float phase = lerp(HG(mu, 0.6), HG(mu, -0.25), 0.5);
    float lightScale = CloudThickness / 600;

    // Two speeds: big steps through empty air on the coarse shape; once inside a cloud, step back and
    // march 3x finer with the detailed shape, until a few empty samples in a row.
    float dtCoarse = max((t1 - t0) / steps, 4);
    float dtFine = dtCoarse / 3;
    float3 cam = InvView3.xyz;
    float3 L = 0;
    float T = 1;
    float firstHit = -1;
    float t = t0 + jitter * dtCoarse;
    bool fine = false;
    int empty = 0;
    [loop] for (int it = 0; it < 320 && t < t1; it++)
    {
        float3 p = cam + dirW * t;
        if (!fine)
        {
            if (CloudDensityAt(p, false) > 0) { fine = true; empty = 0; t = max(t0, t - dtCoarse * 0.67); }
            else t += dtCoarse;
            continue;
        }
        float dens = CloudDensityAt(p, true);
        if (dens <= 0)
        {
            if (++empty > 5) fine = false;
            t += dtFine;
            continue;
        }
        empty = 0;
        if (firstHit < 0) firstHit = t;

        // Self-shadowing: march towards the sun, growing steps, plus one far sample.
        float od = 0, lt = 0;
        [unroll] for (int k = 0; k < 6; k++)
        {
            float len = (12 << k) * lightScale;
            lt += len * 0.5;
            od += CloudDensityAt(p + sunW * lt, k < 2) * len;
            lt += len * 0.5;
        }
        // Light inside the cloud, two parts:
        //  - direct sunlight, which dies off quickly with depth (Beer's law), with powder-darkened edges;
        //  - light scattered many times, which doesn't: water droplets absorb almost nothing, so a thick cloud
        //    still passes about 1 / (1 + 0.75 (1 - g) depth) of it (two-stream approximation, g = 0.85).
        //    Without this, cloud bases came out darker than the blue sky behind them.
        float powder = 1 - exp(-od * 2 - dens * dtFine * 4);
        float direct = exp(-od) * lerp(1, powder, saturate(0.5 - 0.5 * mu) * 0.8 + 0.2) * phase;
        float scattered = 0.8 / (1 + 0.1125 * od);
        float hf = CloudHeightFrac(p);
        float3 ambientHere = ambient * lerp(0.55, 1.0, saturate(hf * 1.2));        // bases see less sky
        float3 S = sunLight * (direct + scattered) + ambientHere;
        float stepT = exp(-dens * dtFine);
        L += T * S * (1 - stepT);                                          // energy-conserving step
        T *= stepT;
        if (T < 0.01) break;
        t += dtFine;
    }
    // Far clouds fade into the sky (aerial perspective).
    float fade = firstHit > 0 ? exp(-firstHit / max(CloudFade, 100)) : 1;
    return float4(L * fade, lerp(1, T, fade));
}
";

    private const string CloudHlsl = Common + CloudCommon + CloudMarch + @"
float4 PSMain(VsOut i) : SV_Target
{
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    float sceneDist = d > 0 ? length(ViewPos(i.uv)) : 1e9;
    float3 dirW = normalize(ToWorldDir(ViewRay(i.uv)));
    float3 sunW = VisibleSunW();
    float jitter = frac(52.9829189 * frac(dot(i.pos.xy + Frame * 5.588238, float2(0.06711056, 0.00583715))));
    float airT;
    float3 beams = SunBeams(dirW, sunW, sceneDist, jitter, airT);

    float4 c = MarchCloudLayer(dirW, sceneDist, jitter, clamp(CloudSteps, 8, 256));
    return float4(beams + airT * c.rgb, airT * c.a);                       // air in front of the clouds
}";

    // Clouds, pass 2 (half resolution): blend with last frame's clouds, re-projected by view direction
    // (clouds are far away), clamped to this frame's neighbourhood so movement doesn't leave ghosts.
    private const string CloudTemporalHlsl = Common + CloudCommon + @"
Texture2D<float4> Raw : register(t2);
Texture2D<float4> History : register(t3);
float4 PSMain(VsOut i) : SV_Target
{
    float4 cur = Raw.SampleLevel(PointSamp, i.uv, 0);
    if (Reset != 0) return cur;
    // Sky: re-project by direction (far away). Terrain: by its world position from last frame's camera.
    float3 dirW = normalize(ToWorldDir(ViewRay(i.uv)));
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    float3 rel = d > 0 ? InvView3.xyz + dirW * length(ViewPos(i.uv)) - PrevCamPos : dirW;
    float3 pv = float3(dot(rel, PrevView0.xyz), dot(rel, PrevView1.xyz), dot(rel, PrevView2.xyz));
    if (pv.z >= -1e-3) return cur;
    float2 puv = float2(pv.x * P11 / -pv.z * 0.5 + 0.5, 0.5 - pv.y * P22 / -pv.z * 0.5);
    if (any(puv < 0) || any(puv > 1)) return cur;
    float4 lo = cur, hi = cur;
    [unroll] for (int y = -1; y <= 1; y++)
    [unroll] for (int x = -1; x <= 1; x++)
    {
        float4 n = Raw.SampleLevel(PointSamp, i.uv + float2(x, y) * float2(TexelX, TexelY), 0);
        lo = min(lo, n); hi = max(hi, n);
    }
    float4 pad = (hi - lo) * 0.25;
    float4 hist = History.SampleLevel(LinearSamp, puv, 0);
    if (CloudNoClamp < 0.5) hist = clamp(hist, lo - pad, hi + pad);
    return lerp(hist, cur, CloudBlend);
}";

    // Sky calibration (2x1 target, blended over time): the game's average sky colour, and the colour scale
    // that makes our physical sky match the game's brightness and tint (day, sunset and night). Our sky is
    // evaluated with the visible sun, the same one the composite draws it with.
    private const string CalibHlsl = Common + CloudCommon + @"
Texture2D<float4> SceneIn : register(t2);
float4 PSMain(VsOut i) : SV_Target
{
    int px = (int)i.pos.x;
    float3 game = 0; float n = 0;
    [loop] for (int y = 0; y < 4; y++)
    [loop] for (int x = 0; x < 8; x++)
    {
        float2 uv = float2((x + 0.5) / 8, 0.04 + y * 0.15);
        if (Depth.SampleLevel(PointSamp, uv, 0) > 0) continue;              // not sky
        game += min(SceneIn.SampleLevel(PointSamp, uv, 0).rgb, 1000);
        n += 1;
    }
    if (n < 1) return float4(0, 0, 0, 0);                                   // no sky visible: keep the old values
    game /= n;
    float a = Reset != 0 ? 1 : 0.06;
    if (px == 0) return float4(game, a);

    // Our sky at the same spots.
    float3 sunW = VisibleSunW();
    float3 ours = 0;
    [loop] for (int y2 = 0; y2 < 4; y2++)
    [loop] for (int x2 = 0; x2 < 8; x2++)
    {
        float2 uv = float2((x2 + 0.5) / 8, 0.04 + y2 * 0.15);
        if (Depth.SampleLevel(PointSamp, uv, 0) > 0) continue;
        ours += SkyRadiance(normalize(ToWorldDir(ViewRay(uv))), sunW);
    }
    ours /= n;
    float lumaScale = Luma(game) / max(Luma(ours), 1e-6);
    float3 rgbScale = game / max(ours, 1e-6);
    return float4(clamp(lerp(lumaScale.xxx, rgbScale, 0.5), 0, 1e4), a);
}";

    // The whole sky as light, for the path tracer: a 128x64 map of every direction (longitude x latitude, +Y
    // up), our physical sky (the game's average sky colour at night) seen through our clouds, WITHOUT the sun
    // disk (the path tracer aims at the sun separately). Below the horizon: the horizon, darkened.
    private const string SkyEnvHlsl = Common + CloudCommon + CloudMarch + @"
float4 PSMain(VsOut i) : SV_Target
{
    float phi = (i.uv.x - 0.5) * 6.2831853, theta = i.uv.y * 3.14159265;
    float3 dir = float3(sin(theta) * cos(phi), cos(theta), sin(theta) * sin(phi));
    float3 visW = VisibleSunW();
    float day = smoothstep(-0.04, 0.08, visW.y) * Daylight;
    float3 up = normalize(float3(dir.x, max(dir.y, 0.02), dir.z));
    float3 sky = lerp(GameSkyColour(), SkyRadiance(up, visW) * SkyToGame(), day);
    if ((Flags & FlagClouds) != 0 && dir.y > 0.01)
    {
        float4 c = MarchCloudLayer(dir, 1e9, 0.5, 48);
        sky = sky * c.a + c.rgb;
    }
    if (dir.y < 0) sky *= lerp(1, 0.35, saturate(-dir.y * 8));
    return float4(max(sky, 0), 1);
}";

    // The sun (or moon) as a light, for the path tracer (1x1): rgb = irradiance on a surface facing it, in the
    // same units as the sky map, after the atmosphere (red and dim at sunset) and the clouds above the camera.
    // Day: physically consistent with our sky (same model, same calibration to the game's brightness). Night:
    // the moon, MoonToSky times as bright as the game's night sky.
    private const string SunLightHlsl = Common + CloudCommon + @"
static const float MoonToSky = 3;
float4 PSMain(VsOut i) : SV_Target
{
    float3 visW = VisibleSunW();
    float3 sun = visW.y > 0 ? SunTransmittance(visW, 0.3) * SunIntensity * SkyToGame() : 0;
    float3 moon = MoonToSky * 3.14159265 * Luma(GameSkyColour()) * float3(0.8, 0.88, 1.0);
    float3 E = lerp(moon, sun, Daylight);   // clouds: per surface, from the cloud shadow map
    return float4(max(E, 0), 1);
}";

    // Cloud shadows as a map (R32F, 512x512, CloudMapSize world units around the camera, seen from above):
    // how much sunlight the clouds let through to the ground at each spot, at the camera's height. The lighting
    // (relight, path tracer) dims the SUN with it, instead of darkening the finished picture.
    private const string CloudMapHlsl = Common + CloudCommon + @"
float4 PSMain(VsOut i) : SV_Target
{
    if ((Flags & FlagClouds) == 0) return 1;
    float2 xz = CloudMap.xy + (i.uv - 0.5) * CloudMap.z;
    return CloudShadowAt(float3(xz.x, InvView3.y, xz.y), VisibleSunW()).xxxx;
}";
    public const float CloudMapSize = 8000;
    private readonly FullscreenPass cloudMapPass = new("Cloud shadow map", CloudMapHlsl, sizeof(Params), FullscreenPass.WriteAll());
    private readonly OwnTexture cloudMap = new(DXGI_FORMAT_R32_FLOAT);
    private bool cloudMapValid;
    /// <summary>The cloud shadow map, or null; with <see cref="CloudMapParams"/> (centre x, z, size, strength: 0 = off).
    /// Strength is the weather look's cloud shadow (0.15-0.45): full strength made hard, near-black patches.</summary>
    public OwnTexture? CloudShadowMap => cloudMapValid ? cloudMap : null;
    public Vector4 CloudMapParams { get; private set; }
    /// <summary>Set by the plugin: the lighting applies cloud shadows itself, so the picture isn't darkened again.</summary>
    public static volatile bool LightingHasCloudShadows;

    /// <summary>Set by the plugin: the path tracer wants the sky map and sun light.</summary>
    public static volatile bool WantSkyEnvironment;
    /// <summary>For our own renderer (<see cref="CoreRenderer"/>): the sky, sun and moon at a fixed brightness of ours
    /// instead of one measured from the game's sky pixels. The sky scale is one number for all colours, near what the
    /// measurements gave by day (0.4; 0.057 at dusk), so that water and effects, which the game still draws, sit at a fitting brightness.</summary>
    public static volatile bool FixedLight;
    private const float FixedSkyScale = 0.4f;
    private static readonly Vector3 FixedNightSky = new(0.020f, 0.032f, 0.055f);
    private bool wasFixed;
    private readonly FullscreenPass skyEnvPass, sunLightPass;
    private readonly OwnTexture skyEnv = new(DXGI_FORMAT_R16G16B16A16_FLOAT), sunLight = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    private bool envValid;
    /// <summary>The sky map (128x64) and sun light (1x1) from the last frame, or null.</summary>
    public OwnTexture? SkyEnvironment => envValid ? skyEnv : null;
    public OwnTexture? SunLight => envValid ? sunLight : null;
    // The sky calibration is measured from sky pixels on screen; with no sky in view since loading it would stay
    // empty (black sky light, no sun for the path tracer). So it is read back now and then, remembered in the
    // settings, and a new calibration starts from the remembered values.
    private ID3D11Texture2D* calibStaging;
    private bool calibReadPending;
    private int calibReadCountdown;
    /// <summary>The calibration holds real values: measured this session, or remembered from an earlier one.</summary>
    public bool SkyKnown { get; private set; }
    /// <summary>Set when a new measurement was remembered in the settings (the plugin saves them).</summary>
    public volatile bool CalibrationChanged;

    private void SeedCalibration()
    {
        var s = Settings;
        if (s.LastSkyColour == Vector3.Zero || s.LastSkyToGame == Vector3.Zero) return;
        var data = stackalloc Half[8]
        {
            (Half)s.LastSkyColour.X, (Half)s.LastSkyColour.Y, (Half)s.LastSkyColour.Z, (Half)1,
            (Half)s.LastSkyToGame.X, (Half)s.LastSkyToGame.Y, (Half)s.LastSkyToGame.Z, (Half)1,
        };
        ctx->UpdateSubresource((ID3D11Resource*)calib.Texture, 0, null, data, 16, 16);
        SkyKnown = true;
    }

    private void ReadCalibration()
    {
        if (calibReadPending && calibStaging != null)
        {
            D3D11_MAPPED_SUBRESOURCE m;
            if (ctx->Map((ID3D11Resource*)calibStaging, 0, D3D11_MAP.D3D11_MAP_READ, 0x100000 /* DO_NOT_WAIT */, &m).SUCCEEDED)
            {
                var h = (Half*)m.pData;
                var sky = new Vector3((float)h[0], (float)h[1], (float)h[2]);
                var scale = new Vector3((float)h[4], (float)h[5], (float)h[6]);
                ctx->Unmap((ID3D11Resource*)calibStaging, 0);
                calibReadPending = false;
                if (sky.X + sky.Y + sky.Z > 1e-6f && scale.X + scale.Y + scale.Z > 1e-6f && float.IsFinite(scale.X + sky.X))
                {
                    SkyKnown = true;
                    if (Vector3.Distance(sky, Settings.LastSkyColour) > 1e-3f || Vector3.Distance(scale, Settings.LastSkyToGame) > 1e-3f)
                    {
                        Settings.LastSkyColour = sky;
                        Settings.LastSkyToGame = scale;
                        CalibrationChanged = true;
                    }
                }
            }
            return;
        }
        if (FixedLight || --calibReadCountdown > 0 || !calibValid) return;
        calibReadCountdown = 60;
        if (calibStaging == null)
        {
            var d = new D3D11_TEXTURE2D_DESC
            {
                Width = 2, Height = 1, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_R16G16B16A16_FLOAT,
                SampleDesc = new DXGI_SAMPLE_DESC(1, 0), Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            };
            ID3D11Texture2D* t;
            if (device->CreateTexture2D(&d, null, &t).FAILED) return;
            calibStaging = t;
        }
        ctx->CopyResource((ID3D11Resource*)calibStaging, (ID3D11Resource*)calib.Texture);
        calibReadPending = true;
    }

    private void RenderSkyEnvironment(nint depthSrv, nint atlas, nint calibSrv, ReadOnlySpan<nint> cbs, Params mp)
    {
        if (!skyEnv.Ensure(device, 128, 64) || !sunLight.Ensure(device, 1, 1)) return;
        Span<nint> inputs = stackalloc nint[]
        {
            depthSrv, atlas, depthSrv, depthSrv, depthSrv, depthSrv, depthSrv, depthSrv, depthSrv, calibSrv,
            shapeSrv != 0 ? shapeSrv : calibSrv, detailSrv != 0 ? detailSrv : calibSrv,
        };
        if ((mp.Flags & FlagClouds) != 0 && (shapeSrv == 0 || detailSrv == 0)) mp.Flags &= ~FlagClouds;
        envValid = skyEnvPass.Draw(skyEnv, inputs, &mp, cbs) && sunLightPass.Draw(sunLight, inputs, &mp, cbs);
        // The cloud shadow map, centred on the camera, snapped to its texels so shadows don't crawl.
        if (!cloudMap.Ensure(device, 512, 512)) { cloudMapValid = false; return; }
        var texel = CloudMapSize / 512;
        var centre = new Vector2(MathF.Round(mp.InvView3.X / texel) * texel, MathF.Round(mp.InvView3.Z / texel) * texel);
        mp.CloudMap = new Vector4(centre, CloudMapSize, 0);
        cloudMapValid = cloudMapPass.Draw(cloudMap, inputs, &mp, cbs);
        CloudMapParams = new Vector4(centre, CloudMapSize, (mp.Flags & FlagClouds) != 0 ? Math.Clamp(mp.CloudShadow, 0f, 1f) : 0);
    }

    private const string MarchHlsl = Common + CloudCommon + @"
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
    return float4(light * Phase(dot(normalize(ToWorldDir(dir)), VisibleSunW()), Anisotropy) * Color * Intensity, 1);
}";

    // Shrinking the scene: 13-tap downsample (Karis-weighted on the first level to tame fireflies).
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

    private const string CompositeHlsl = Common + CloudCommon + @"
Texture2D<float4> Scatter : register(t2);
Texture2D<float4> Scene : register(t3);
Texture2D<float> GameMask : register(t4);
Texture2D<float4> Lowest : register(t5);        // the scene shrunk 64x
Texture2D<float4> Clouds : register(t6);        // half resolution: rgb = cloud light, a = transmittance

// Half-resolution clouds, upsampled without bleeding across depth edges (e.g. sky behind a rooftop).
float4 CloudsAt(float2 uv, float centre)
{
    float2 size = float2(floor((Width + 1) / 2), floor((Height + 1) / 2));
    float2 p = uv * size - 0.5;
    float2 b = floor(p), f = p - b;
    float4 sum = 0; float weight = 0;
    [unroll] for (int k = 0; k < 4; k++)
    {
        float2 o = float2(k & 1, k >> 1);
        float2 tuv = (b + o + 0.5) / size;
        float dist = LinearDistance(Depth.SampleLevel(PointSamp, tuv, 0));
        float bil = (o.x > 0 ? f.x : 1 - f.x) * (o.y > 0 ? f.y : 1 - f.y);
        float w = bil * exp(-abs(dist - centre) / (centre * 0.05 + 0.5)) + 1e-5;
        sum += Clouds.SampleLevel(PointSamp, tuv, 0) * w;
        weight += w;
    }
    return sum / weight;
}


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

// Average scene brightness, from the scene shrunk 64x.
float AverageBrightness()
{
    float sum = 0;
    [unroll] for (int y = 0; y < 3; y++)
    [unroll] for (int x = 0; x < 3; x++)
        sum += Luma(Lowest.SampleLevel(LinearSamp, float2(x + 0.5, y + 0.5) / 3, 0).rgb);
    return max(sum / 9, 1e-4);
}

// Rain and snow the game drew in front of its sky: thin and brighter than the sky beside them. Compared with
// the average of nearby sky pixels on the same row (streaks are near vertical).
float3 FallingDrops(float2 uv, float3 here)
{
    float3 sum = 0; float n = 0;
    [unroll] for (int k = -4; k <= 4; k++)
    {
        if (k == 0) continue;
        float2 suv = uv + float2(k * 5 / Width, 0);
        if (Depth.SampleLevel(PointSamp, suv, 0) > 0) continue;
        sum += Scene.SampleLevel(PointSamp, suv, 0).rgb;
        n += 1;
    }
    return n > 0 ? max(here - sum / n, 0) : 0;
}

float4 PSMain(VsOut i) : SV_Target
{
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    bool sky = d <= 0;
    float3 scene = Scene.SampleLevel(PointSamp, i.uv, 0).rgb;
    float3 dirV = ViewRay(i.uv);
    float dist = sky ? 20000 : length(ViewPos(i.uv));
    float3 dirW = normalize(ToWorldDir(dirV));
    float3 sunW = ShadowSunW();
    float sunUp = saturate(sunW.y * 4 + 0.2);                 // fade sun effects as it sets
    float brightness = AverageBrightness();
    float3 visW = VisibleSunW();                               // the sun as seen (sky, glow); sunW = shadows

    float4 cloud = (Flags & FlagClouds) != 0 ? CloudsAt(i.uv, sky ? 1e6 : dist) : float4(0, 0, 0, 1);
    float3 falling = 0;

    // Our physical sky (with a sun disk) in place of the game's sky by day; the game's sky at night.
    if (sky && (Flags & FlagSky) != 0)
    {
        float day = smoothstep(-0.04, 0.08, visW.y) * Daylight;   // night: keep the game's sky and moon
        float mu = dot(dirW, visW);
        // The disk is so bright that the few % of sky that distant clouds let through would show it: hide it fully.
        float disk = smoothstep(0.999955, 0.99998, mu) * SunDisk * 40 * smoothstep(0.15, 0.9, cloud.a);
        if ((Flags & FlagFalling) != 0) falling = FallingDrops(i.uv, scene);
        float3 ours = (SkyRadiance(dirW, visW) + SunTransmittance(visW, 0.3) * SunIntensity * disk) * SkyToGame();
        scene = lerp(scene, ours, saturate(SkyMix) * day);
    }

    // Cloud shadows on the ground (only where the sun reaches, when the game's sun mask is known).
    if (!sky && (Flags & FlagClouds) != 0 && CloudShadow > 0 && CloudMap.w < 0.5)   // w = 1: the lighting did it
    {
        float lit = (Flags & FlagMask) != 0 ? GameMask.SampleLevel(PointSamp, i.uv, 0) : 1;
        float shade = CloudShadowAt(InvView3.xyz + dirW * dist, sunW);
        scene *= lerp(1, shade, CloudShadow * lit * sunUp);
    }

    // Clouds in front of whatever is behind them.
    scene = scene * cloud.a + cloud.rgb + falling;

    // Aerial perspective: height haze over the whole distance.
    float nearLen = min(dist, MaxDistance);
    float T = exp(-OpticalDepth(dist, dirW.y));
    float TNear = exp(-OpticalDepth(nearLen, dirW.y));
    float phase = Phase(dot(dirW, visW), Anisotropy);
    // Sunlight in the haze dims and reddens as the sun gets low (more air to cross), relative to noon.
    float3 sunDim = SunTransmittance(visW, 0.3) / max(SunTransmittance(float3(0, 1, 0), 0.3), 1e-3);
    float3 sunNear = Shafts(i.uv, sky ? 1e6 : dist) * sunDim;                    // shadowed
    float3 sunFar = (TNear - T) * phase * Color * Intensity * sunDim;            // beyond shaft range
    float3 skyLight = (1 - T) * AmbientColor * AmbientIntensity;
    float3 haze = ((sunNear + sunFar) * sunUp + skyLight) * brightness * 2;
    if ((Flags & FlagRealAir) != 0)
    {
        // Real aerial perspective: distant things fade into the colour of the sky at the horizon in that
        // direction (blue away from the sun, bright and warm towards it, orange at sunset), not a fixed tint.
        // Sunlight scattered in the air is white at noon and reddens as the sun gets low.
        float day = smoothstep(-0.04, 0.08, visW.y) * Daylight;
        float3 horizonDir = normalize(float3(dirW.x, max(dirW.y, 0.03), dirW.z));
        float3 horizon = SkyRadiance(horizonDir, visW) * SkyToGame();
        float3 airSky = (1 - T) * lerp(AmbientColor * AmbientIntensity * brightness * 2, horizon * AmbientIntensity, day);
        float3 airSun = (sunNear + (TNear - T) * phase * Intensity * sunDim) * sunUp * brightness * 2;
        haze = airSky + airSun;
    }

    return float4(scene * T + haze, 1);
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
        for (var i = 0; i < ShrinkLevels; i++) shrunk[i] = new OwnTexture(DXGI_FORMAT_R16G16B16A16_FLOAT);
        marchPass = new FullscreenPass("Atmosphere march", MarchHlsl, sizeof(Params), FullscreenPass.WriteAll());
        compositePass = new FullscreenPass("Atmosphere composite", CompositeHlsl, sizeof(Params), FullscreenPass.OverwriteRgb());
        checkPass = new FullscreenPass("Shadow check", CheckHlsl, sizeof(Params), FullscreenPass.OverwriteRgb());
        shrinkFirstPass = new FullscreenPass("Scene shrink (first)", DownHlsl, sizeof(Params), FullscreenPass.WriteAll());
        shrinkPass = new FullscreenPass("Scene shrink", DownHlsl, sizeof(Params), FullscreenPass.WriteAll());
        cloudPass = new FullscreenPass("Clouds", CloudHlsl, sizeof(Params), FullscreenPass.WriteAll());
        cloudTemporalPass = new FullscreenPass("Clouds temporal", CloudTemporalHlsl, sizeof(Params), FullscreenPass.WriteAll());
        calibPass = new FullscreenPass("Sky calibration", CalibHlsl, sizeof(Params), FullscreenPass.AlphaBlendRgb());
        skyEnvPass = new FullscreenPass("Sky map", SkyEnvHlsl, sizeof(Params), FullscreenPass.WriteAll());
        sunLightPass = new FullscreenPass("Sun light", SunLightHlsl, sizeof(Params), FullscreenPass.WriteAll());
        try { D3DUtil.GetGameDevice(out ctx, out device); }
        catch (Exception e) { Status = "Init failed: " + e.Message; }
        foreach (var p in AllPasses)
            if (!p.Ready) Status = "Init failed: " + p.Error;
    }

    private FullscreenPass[] AllPasses => new[] { marchPass, compositePass, checkPass, shrinkFirstPass, shrinkPass, cloudPass, cloudTemporalPass, calibPass, skyEnvPass, sunLightPass };

    private bool Ready => marchPass.Ready && compositePass.Ready && checkPass.Ready && shrinkFirstPass.Ready && shrinkPass.Ready &&
                          cloudPass.Ready && cloudTemporalPass.Ready && calibPass.Ready && device != null;

    /// <summary>The cloud look in use: the weather's, or the manual sliders.</summary>
    private WeatherClouds.Look CloudLook()
    {
        var s = Settings;
        if (!s.CloudsFollowWeather) return new WeatherClouds.Look(s.CloudCoverage, s.CloudDensity, s.CloudThickness, s.CloudShadow, 1, 1);
        var look = Weather.Current;
        return look with { Coverage = look.Coverage * Math.Clamp(s.CloudAmount, 0f, 2f) };
    }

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
        var look = CloudLook();
        var cam = RenderInfo.GetRenderCamera();
        var p = new Params
        {
            P11 = cam != null ? cam->ProjectionMatrix.M11 : 1.37f,
            P22 = cam != null ? cam->ProjectionMatrix.M22 : 2.43f,
            Near = cam != null ? cam->NearPlane : 0.1f,
            Width = width,
            Height = height,
            MaxDistance = Math.Max(5f, s.MaxDistance),
            Density = Math.Max(0f, s.RealAir ? s.AirDensity : s.Density),
            Anisotropy = Math.Clamp(s.Anisotropy, -0.95f, 0.95f),
            Color = s.Color,
            Intensity = Math.Max(0f, s.Intensity),
            Steps = Math.Clamp(s.Steps, 4, 128),
            ShadowBias = s.ShadowBias,
            HeightFalloff = Math.Max(0f, s.HeightFalloff),
            HeightOffset = s.HeightOffset,
            AmbientIntensity = Math.Max(0f, s.AmbientIntensity),
            AmbientColor = s.AmbientColor,
            Time = (float)clock.Elapsed.TotalSeconds,
            CloudCoverage = Math.Clamp(look.Coverage, 0f, 1f),
            CloudDensity = Math.Max(0f, look.Density),
            CloudBottom = s.CloudBottom,
            CloudThickness = Math.Max(20f, look.Thickness),
            CloudScale = Math.Max(100f, s.CloudScale),
            CloudSunLight = Math.Max(0f, s.CloudSunLight * look.Light),
            CloudAmbient = Math.Max(0f, s.CloudAmbient),
            WindX = s.WindSpeed * MathF.Cos(s.WindDirection * MathF.PI / 180),
            WindZ = s.WindSpeed * MathF.Sin(s.WindDirection * MathF.PI / 180),
            SkyMix = Math.Clamp(s.SkyMix * look.Sky, 0f, 1f),
            CloudShadow = Math.Clamp(look.Shadow, 0f, 1f),
            SunIntensity = 20f,
            CloudFade = Math.Max(100f, s.CloudFade),
            SunDisk = Math.Max(0f, s.SunDisk),
            Frame = cloudFrame % 1024,
            CloudSteps = Math.Clamp(PhotoMode.Active ? s.CloudSteps * 2 : s.CloudSteps, 8, 256),
            CloudBlend = PhotoMode.Active ? 1f / Math.Clamp(PhotoMode.StillFrames, 8, 256) : 0.12f,
            CloudNoClamp = PhotoMode.Converging ? 1 : 0,
            BeamStrength = Math.Max(0f, s.SunRays),
            PrevView0 = prevView0, PrevView1 = prevView1, PrevView2 = prevView2,
            VisibleSun = ReadVisibleSun(),
            Daylight = ReadDaylight(),
            PrevCamPos = prevCamPos,
            RayHaze = Math.Max(0f, s.RayHaze),
            RayHazeHeight = Math.Max(10f, s.RayHazeHeight),
            ShadowLight = new Vector4(SunState.ToVisibleBody, 0),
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

    /// <summary>Direction to the body in the sky (sun by day, moon by night), w = 1 if known. See <see cref="SunState"/>.</summary>
    private static Vector4 ReadVisibleSun() => SunState.Valid ? new Vector4(SunState.ToVisibleBody, 1) : Vector4.Zero;

    private static float ReadDaylight() => SunState.Valid ? SunState.Daylight : 1;

    private void RunAtmosphere(RenderTargetManager* rtm)
    {
        // The sun comes from SunState. The game's shadow cascades are only needed for the light shafts, and it
        // skips them around twilight: then the shafts pause, everything else carries on.
        if (!SunState.Valid || !SunState.Outdoors) { Status = "No outdoor sun (indoors?)."; return; }
        Span<nint> cbs = stackalloc nint[6];
        var cascades = Sun.TryGetBuffers(cbs);
        if (!cascades) cbs = Span<nint>.Empty;
        var depth = rtm->DepthStencil;
        var scene = RenderInfo.TextureAt(rtm, Unk68Offset);
        var atlas = Sun.AtlasSrv;
        if (atlas == 0 && depth != null) atlas = FullscreenPass.Srv(depth); // only read by the shafts, which need cascades
        if (depth == null || scene == null || atlas == 0 || scene->D3D11Texture2D == null)
        {
            Status = "Skipped: a required texture is missing.";
            return;
        }
        uint w = scene->ActualWidth, h = scene->ActualHeight;
        if (!scatter.Ensure(device, w, h) || !sceneCopy.Ensure(device, w, h)) { Status = "Could not create textures."; return; }
        for (var i = 0; i < ShrinkLevels; i++)
            if (!shrunk[i].Ensure(device, Math.Max(1u, w >> (i + 1)), Math.Max(1u, h >> (i + 1)))) { Status = "Could not create the shrunk scene textures."; return; }

        var depthSrv = FullscreenPass.Srv(depth);

        // 1. Copy the HDR scene and shrink it, for its average brightness.
        ctx->CopyResource((ID3D11Resource*)sceneCopy.Texture, (ID3D11Resource*)scene->D3D11Texture2D);
        Span<nint> inputs = stackalloc nint[3];
        inputs[0] = depthSrv;
        inputs[1] = atlas;
        for (var i = 0; i < ShrinkLevels; i++)
        {
            var src = i == 0 ? sceneCopy : shrunk[i - 1];
            var p = MakeParams(w, h);
            p.TexelX = 1f / src.Width;
            p.TexelY = 1f / src.Height;
            p.FirstLevel = i == 0 ? 1 : 0;
            inputs[2] = (nint)src.Srv;
            var pass = i == 0 ? shrinkFirstPass : shrinkPass;
            if (!pass.Draw(shrunk[i], inputs, &p)) { Status = "Scene shrink: " + pass.Error; return; }
        }
        // 2. Sky calibration and clouds.
        var mp = MakeParams(w, h);
        if (cascades) mp.ShadowLight.W = 1;
        var cloudsSrv = (nint)sceneCopy.Srv; // placeholder when clouds are off (not read)
        if (!RunSkyAndClouds(w, h, depthSrv, atlas, cbs, ref mp, ref cloudsSrv)) return;
        var calibSrv = calibValid ? (nint)calib.Srv : (nint)sceneCopy.Srv;
        if (WantSkyEnvironment && calibValid) RenderSkyEnvironment(depthSrv, atlas, calibSrv, cbs, mp);

        // 3. Light shafts (their glow faces the visible sun: needs the calibration).
        Span<nint> marchIn = stackalloc nint[] { depthSrv, atlas, depthSrv, depthSrv, depthSrv, depthSrv, depthSrv, depthSrv, depthSrv, calibSrv };
        if (cascades)
        {
            if (!marchPass.Draw(scatter, marchIn, &mp, cbs)) { Status = "March pass: " + marchPass.Error; return; }
        }
        else
        {
            var zero = Vector4.Zero;
            ctx->ClearRenderTargetView(scatter.Rtv, (float*)&zero);
        }

        // 4. Composite into the HDR scene.
        if (maskCopied) mp.Flags |= FlagMask;
        if (LightingHasCloudShadows && cloudMapValid) mp.CloudMap.W = 1;
        var maskSrv = maskCopied ? (nint)maskCopy.Srv : (nint)sceneCopy.Srv;
        Span<nint> compIn = stackalloc nint[]
        {
            depthSrv, atlas, (nint)scatter.Srv, (nint)sceneCopy.Srv, maskSrv,
            (nint)shrunk[ShrinkLevels - 1].Srv, cloudsSrv, depthSrv, depthSrv, calibSrv, // t7, t8 unused shapeSrv != 0 ? shapeSrv : (nint)sceneCopy.Srv, detailSrv != 0 ? detailSrv : (nint)sceneCopy.Srv,
        };
        if (!compositePass.Draw(scene, compIn, &mp, cbs)) { Status = "Composite pass: " + compositePass.Error; return; }
        ranThisFrame = true;
        Status = cascades ? "Running." : "Running (the game drew no sun shadows this frame: light shafts paused).";
    }

    /// <summary>
    /// Sky calibration (game sky colour + our-sky-to-game scale, smoothed over frames) and the half-resolution
    /// cloud march + temporal blend. Sets the sky/cloud flags in <paramref name="mp"/> for the composite.
    /// </summary>
    private bool RunSkyAndClouds(uint w, uint h, nint depthSrv, nint atlas, ReadOnlySpan<nint> cbs, ref Params mp, ref nint cloudsSrv)
    {
        var s = Settings;
        // Where there are no clouds at all (the moon, special battle skies), skip the work.
        var clouds = s.CloudsEnabled && mp.CloudCoverage > 0.001f && noise.TryGet(device, out shapeSrv, out detailSrv);

        // Calibration (2x1), blended into last frame's values; reset when (re)created.
        var created = calib.Width != 2 || calib.Height != 1;
        var fresh = created || !calibValid;
        if (!calib.Ensure(device, 2, 1)) { Status = "Could not create the sky calibration texture."; return false; }
        if (created) SeedCalibration();
        var cp = mp;
        cp.Reset = fresh ? 1 : 0;
        Span<nint> calibIn = stackalloc nint[] { depthSrv, atlas, (nint)sceneCopy.Srv };
        if (FixedLight)
        {
            var data = stackalloc Half[8]
            {
                (Half)FixedNightSky.X, (Half)FixedNightSky.Y, (Half)FixedNightSky.Z, (Half)1,
                (Half)FixedSkyScale, (Half)FixedSkyScale, (Half)FixedSkyScale, (Half)1,
            };
            ctx->UpdateSubresource((ID3D11Resource*)calib.Texture, 0, null, data, 16, 16);
            wasFixed = true;
        }
        else
        {
            if (wasFixed) { cp.Reset = 1; wasFixed = false; SeedCalibration(); }
            if (!calibPass.Draw(calib, calibIn, &cp, cbs)) { Status = "Sky calibration: " + calibPass.Error; return false; }
        }
        calibValid = true;
        if (s.SkyEnabled) mp.Flags |= FlagSky;
        if (s.RealAir) mp.Flags |= FlagRealAir;
        if (CloudLook().Falling) mp.Flags |= FlagFalling;
        if (!clouds) { historyValid = false; return true; }

        // Clouds at half resolution, then the temporal blend.
        uint hw = (w + 1) / 2, hh = (h + 1) / 2;
        if (!cloudRaw.Ensure(device, hw, hh) || !cloudHistory[0].Ensure(device, hw, hh) || !cloudHistory[1].Ensure(device, hw, hh))
        { Status = "Could not create cloud textures."; return false; }
        var cl = mp;
        cl.TexelX = 1f / hw;
        cl.TexelY = 1f / hh;
        cl.Reset = historyValid ? 0 : 1;
        Span<nint> cloudIn = stackalloc nint[]
        {
            depthSrv, atlas, depthSrv, depthSrv, depthSrv, depthSrv, depthSrv, depthSrv, depthSrv, (nint)calib.Srv, shapeSrv, detailSrv,
        };
        if (!cloudPass.Draw(cloudRaw, cloudIn, &cl, cbs)) { Status = "Cloud pass: " + cloudPass.Error; return false; }
        var prev = cloudHistory[historyIndex];
        var next = cloudHistory[1 - historyIndex];
        Span<nint> temporalIn = stackalloc nint[] { depthSrv, atlas, (nint)cloudRaw.Srv, (nint)prev.Srv };
        if (!cloudTemporalPass.Draw(next, temporalIn, &cl, cbs)) { Status = "Cloud temporal pass: " + cloudTemporalPass.Error; return false; }
        historyIndex = 1 - historyIndex;
        historyValid = true;
        cloudFrame++;
        cloudsSrv = (nint)next.Srv;
        mp.Flags |= FlagClouds;

        // Remember this frame's view rotation for next frame's re-projection.
        var cam = RenderInfo.GetRenderCamera();
        if (cam != null)
        {
            var v = (Matrix4x4)cam->ViewMatrix;
            prevView0 = new Vector4(v.M11, v.M21, v.M31, 0);
            prevView1 = new Vector4(v.M12, v.M22, v.M32, 0);
            prevView2 = new Vector4(v.M13, v.M23, v.M33, 0);
            v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
            if (Matrix4x4.Invert(v, out var iv)) prevCamPos = new Vector3(iv.M41, iv.M42, iv.M43);
        }
        return true;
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
        if (Ready && Settings.Enabled) ReadCalibration();
        Sun.OnPresent();
        if (!Ready) return;
        if (!Settings.Enabled) Status = "Off.";
        else if (!ranLastFrame && Status.StartsWith("Running")) Status = "Waiting: the expected passes were not seen this frame.";
    }

    public void Dispose()
    {
        foreach (var p in AllPasses) p.Dispose();
        cloudRaw.Dispose();
        foreach (var c in cloudHistory) c.Dispose();
        calib.Dispose();
        D3DUtil.Release(ref calibStaging);
        skyEnv.Dispose();
        cloudMap.Dispose();
        cloudMapPass.Dispose();
        sunLight.Dispose();
        noise.Dispose();
        scatter.Dispose();
        sceneCopy.Dispose();
        maskCopy.Dispose();
        foreach (var t in shrunk) t.Dispose();
        Sun.Dispose();
        D3DUtil.Release(ref device);
        D3DUtil.Release(ref ctx);
    }
}
