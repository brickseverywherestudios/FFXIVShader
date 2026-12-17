namespace FFXIVShader.Render;

/// <summary>
/// The clouds' shader code (HLSL), used by <see cref="VolumetricEffect"/> for the picture, the sky map and the cloud
/// shadows, so all three show the same clouds. Three layers, each with its own height, wind and shapes:
///  - low (from 800 m): heaps and sheets, really three-dimensional, marched with light and shadow inside;
///  - middle (2.6 km): a thin, torn sheet, marched with a few steps;
///  - high (7.5 km): ice veils combed into threads by the wind, flat.
/// Needs VolumetricEffect's shared code before it (constants, sky, noise volumes).
/// </summary>
public static class CloudShader
{
    public const string Source = @"
// ---------------------------------------------------------------- clouds (heights: metres above the camera)
Texture2D<float> CloudMapLast : register(t8);     // last frame's cloud shadow map, for the sun beams

static const float CloudCurve = 150000;           // the layers bend down to the horizon as on a planet of this radius
static const float LowScale = 2900;               // size of the low clouds' pattern
static const float MidBottom = 2600, MidThickness = 450;
static const float HighHeight = 7500;
static const float CloudFade = 42000;             // distance over which clouds sink into the sky's haze

#define LowCover CloudCoverage
#define LowHeaps CloudKinds.x                     // 0 = flat sheets, 1 = towering heaps
#define MidCover CloudKinds.y
#define HighCover CloudKinds.z

float Remap(float v, float lo, float hi, float newLo, float newHi) { return newLo + (v - lo) / max(hi - lo, 1e-5) * (newHi - newLo); }

// Each layer has its own wind: higher = faster and turned to the right.
float2 LayerWind(float speed, float turn)
{
    float s, c; sincos(turn, s, c);
    return float2(DriftX * c - DriftZ * s, DriftX * s + DriftZ * c) * speed;
}

// The noise volume read as a map, smoothly: enlarged this much, plain linear filtering shows its grid.
float4 NoiseMap(float2 uv, float slice)
{
    float2 p = uv * 128 - 0.5, i = floor(p), f = p - i;
    f = f * f * f * (f * (f * 6 - 15) + 10);
    return ShapeNoise.SampleLevel(WrapSamp, float3((i + f + 0.5) / 128, slice), 0);
}

// Slow, smooth eddies (about -1..1, one turn per 6 units): they bend threads and shreds without crinkling them.
float2 Swirl(float2 p)
{
    float2 a = float2(sin(p.y + 1.7 * sin(p.x * 0.61 + 0.9)), sin(p.x * 1.13 + 1.9 * sin(p.y * 0.73 + 2.3)));
    float2 b = float2(sin(p.y * 2.7 + p.x * 1.3 + 0.4), sin(p.x * 2.9 - p.y * 1.7 + 4.1));
    return a * 0.7 + b * 0.3;
}

float HeightOf(float3 p)
{
    float3 d = p - InvView3.xyz;
    return d.y + CamRaise + dot(d.xz, d.xz) / (2 * CloudCurve);
}

// Distance along a ray from the camera to the layer at this height; dirY > 0.
float ToHeight(float dirY, float height)
{
    height = max(height - CamRaise, 60);
    return 2 * height / (dirY + sqrt(dirY * dirY + 2 * height * (1 - dirY * dirY) / CloudCurve));
}

// ---- Low layer.
struct LowSky { float Cover, Heaps, Shut; };            // what kind of sky it is here: changes over many kilometres

LowSky LowSkyAt(float2 xz)
{
    float2 w = xz + LayerWind(1, 0);
    float a = NoiseMap(w / 27000, 0.31).r, b = NoiseMap(w.yx / 10300 + 0.37, 0.63).r, c = NoiseMap(w / 43000 + 0.2, 0.77).r;
    LowSky o;
    // The next weather comes in with the wind: beyond its edge its cover counts (WeatherClouds.Front).
    float cover0 = LowCover;
    if (Front.w >= 0) cover0 = lerp(LowCover, Front.w, smoothstep(-2500, 2500, dot(xz - InvView3.xz, Front.xy) - Front.z + (b - 0.5) * 9000));
    o.Shut = saturate(cover0 * 10 - 9);
    o.Cover = saturate(cover0 + (a * 0.6 + b * 0.4 - 0.5) * 1.1 * saturate(cover0 * 3) * saturate(1.45 - cover0) * (1 - 0.8 * o.Shut));
    o.Heaps = saturate(LowHeaps + (c - 0.5) * 1.1);
    return o;
}

// Extinction per metre. detail: 0 = rough shape, 1 = with torn edges, 2 = with the finest shreds (near the camera).
float LowDensity(float3 p, LowSky sky, int detail)
{
    float h = (HeightOf(p) - CloudBottom) / CloudThickness;
    float top = lerp(0.3, 1, sky.Heaps) * lerp(0.6, 1, sky.Cover);
    float hh = h / top;
    if (hh <= 0 || hh >= 1) return 0;
    float2 w = p.xz + LayerWind(1, 0);
    // Bellies: the underside hangs lower here and there.
    float2 sag = Swirl(w / 210) * 0.5 + Swirl(w.yx / 87 + 2);
    hh -= saturate(0.5 + 0.22 * (sag.x + sag.y)) * 0.16 * saturate(1 - hh * 2);
    if (hh <= 0) return 0;
    float3 q = float3(w.x, h * CloudThickness, w.y) / LowScale;
    q.xz += float2(0.12, 0.05) * h;                                            // the wind is stronger above: they lean

    // Two sizes of billows, turned against each other, so the pattern doesn't repeat.
    float3 q2 = float3(q.x * 0.8 - q.z * 0.6, q.y * 1.4 + 0.37, q.x * 0.6 + q.z * 0.8) * 0.38;
    float4 n = ShapeNoise.SampleLevel(WrapSamp, q, 0);
    float big = ShapeNoise.SampleLevel(WrapSamp, q2, 0).r;
    float fbm = n.g * 0.625 + n.b * 0.25 + n.a * 0.125;
    float base = saturate((lerp(n.r, big, 0.5) - 0.5) * 1.35 + 0.5) - (1 - fbm) * lerp(0.18, 0.3, sky.Heaps);
    base += 0.55 * sky.Shut * smoothstep(0.75, 0.4, hh);     // rain: one closed sheet, rough only on top and below

    // Flat below, round above.
    float profile = saturate(hh / 0.12) * saturate((1 - hh) / lerp(0.4, 0.7, sky.Heaps));
    float c = saturate((base * profile - (1 - sky.Cover)) / lerp(0.34, 0.18, sky.Heaps));     // sheets fade out, heaps end
    if (detail > 0 && c > 0)
    {
        // The edges: shreds pulled along by the wind, curled by a slower noise; billows on top of heaps.
        float2 curl = Swirl(q.xz * 21 + q.y * 9);
        float3 dq = q * float3(6.1, 8.3, 8.3) + float3(curl.x, 0.5 * curl.y, curl.y) * 0.16 - float3(0, Time * 0.0015, 0);
        float3 d = DetailNoise.SampleLevel(WrapSamp, dq, 0).rgb;
        float shred = d.r * 0.6 + d.g * 0.27 + d.b * 0.13;
        if (detail > 1)
        {
            float3 e = DetailNoise.SampleLevel(WrapSamp, dq * 3.7 + curl.xyx * 0.2, 0).rgb;
            shred = shred * 0.68 + (e.r * 0.6 + e.g * 0.4) * 0.32;
        }
        shred = saturate((shred - 0.5) * 1.9 + 0.5);
        float erode = lerp(shred, 1 - shred, saturate(hh * 4 - 0.6) * sky.Heaps);
        c = saturate(Remap(c, erode * lerp(0.8, 0.65, sky.Heaps), 1, 0, 1));
    }
    return c * CloudDensity * lerp(0.65, 1.2, saturate(hh * 1.5)) * lerp(0.6, 1, sky.Heaps);
}

// ---- Middle layer: a thin sheet torn into shreds and rows.
float MidDensity(float3 p)
{
    float h = (HeightOf(p) - MidBottom) / MidThickness;
    if (h <= 0 || h >= 1) return 0;
    float2 w = p.xz + LayerWind(1.7, 0.35);
    float cover = saturate(MidCover + (NoiseMap(w / 37000 + 0.11, 0.52).r - 0.5) * 1.3 * saturate(MidCover * 3));
    float2 curl = Swirl(w / 700) * 0.04 + Swirl(w / 3100 + 3) * 0.17;
    float2 q = float2(w.x * 0.87 + w.y * 0.5, (w.y * 0.87 - w.x * 0.5) * 1.5) / 5200 + curl;
    float4 n = ShapeNoise.SampleLevel(WrapSamp, float3(q.x, h * 0.09 + 0.2, q.y), 0);
    float3 d = DetailNoise.SampleLevel(WrapSamp, float3(q.x * 5.5, h * 0.5, q.y * 8), 0).rgb;
    float base = n.r * 0.55 + n.g * 0.28 + n.b * 0.17;
    float profile = saturate(h * 4) * saturate((1 - h) * 1.8);
    float c = saturate((base * lerp(0.75, 1, profile) - (1 - cover)) / 0.5) * profile;
    c = saturate(Remap(c, (d.r * 0.6 + d.g * 0.28 + d.b * 0.12) * 0.7, 1, 0, 1));
    return c * 0.010;
}

// ---- High layer: how much light it takes away, straight up.
float HighDepth(float2 xz)
{
    float2 w = xz + LayerWind(3, 0.8);
    float cover = saturate(HighCover + (NoiseMap(w / 71000 + 0.6, 0.44).r - 0.5) * 1.2 * saturate(HighCover * 3));
    float2 curl = Swirl(w / 6100) * 2100 + Swirl(w / 1700 + 5) * 260;
    float2 q = float2(w.x * 0.6 + w.y * 0.8, w.y * 0.6 - w.x * 0.8) + curl;
    float a = NoiseMap(q / float2(31000, 7800), 0.07).r;
    float b = NoiseMap(q / float2(16000, 4300), 0.21).g;
    float c = NoiseMap(q / float2(8700, 2700), 0.58).g;
    float body = saturate((a * 0.75 + b * 0.25 - (1 - cover)) / 0.75);
    return body * body * (0.35 + 0.65 * b + 0.5 * (c - 0.5)) * 0.75 + cover * cover * 0.04 * a;
}

// Sunlight that gets through the middle and high layers to a point below them.
float SunThroughUpper(float3 p, float3 sunW)
{
    float up = max(sunW.y, 0.05), h = HeightOf(p);
    float3 m = p + sunW * ((MidBottom + MidThickness * 0.5 - h) / up);
    float3 t = p + sunW * ((HighHeight - h) / up);
    return exp(-(MidCover > 0 ? MidDensity(m) * MidThickness * 0.6 : 0) - (HighCover > 0 ? HighDepth(t.xz) : 0));
}

// How much sunlight reaches a point below the clouds.
float CloudShadowAt(float3 p, float3 sunW)
{
    if (sunW.y < 0.02) return 1;
    float from = max(0, CloudBottom - HeightOf(p)) / sunW.y, through = CloudThickness / sunW.y, od = 0;
    [unroll] for (int k = 0; k < 6; k++)
    {
        float3 q = p + sunW * (from + (k + 0.5) / 6 * through);
        od += LowDensity(q, LowSkyAt(q.xz), 0) * 0.8;
    }
    return exp(-od * through / 6) * SunThroughUpper(p, sunW);
}

// ---- Light.

// The sun's (by night the moon's) light on a surface facing it, at a height in km: reddened by the air it crosses.
static const float MoonToSky = 5;
float3 BodyLight(float3 dirToBody, float altKm)
{
    float3 sun = SunTransmittance(dirToBody, altKm) * SunIntensity * LightScale();
    float3 moon = dirToBody.y > 0 ? MoonToSky * 3.14159265 * Luma(NightSky()) * float3(0.8, 0.88, 1.0) : 0;
    return lerp(moon, sun, Daylight);
}

// Clouds by moonlight: a camera set for the dark ground would show them as grey as by day; film keeps them dark and blue.
// Near the moon they shine silver. NearBody: the cosine between the view and the moon (set by MarchClouds).
static float NearBody = 0;
float3 CloudLight(float3 dirToBody, float altKm)
{
    float silver = 1 + 1.2 * smoothstep(0.97, 1, NearBody) * saturate(0.5 - 0.5 * cos(CloudKinds.w)) - 0.45 * smoothstep(0.6, 0.97, NearBody);
    return BodyLight(dirToBody, altKm) * lerp(float3(0.22, 0.28, 0.38) * silver, 1, Daylight);
}

// Sunlight scattered towards the eye inside a cloud, per unit of light (1 = evenly in all directions).
// od: cloud between here and the sun; body: how deep inside a solid cloud we are (0 = a wisp, 1 = deep).
//  - Light scattered once or twice keeps its direction: thin edges in front of the sun blaze, the rest stays calm.
//  - Light scattered many times forgets it, and hardly fades: droplets absorb almost nothing (two-stream approximation).
//    Only solid cloud has it; a wisp lets that light escape.
// entering: the share of the sunlight that gets into the cloud at all: little into a flat sheet when the sun is low.
float SunScatter(float mu, float od, float body, float entering)
{
    float once = lerp(HG(mu, 0.74), HG(mu, -0.2), 0.35) * exp(-od);
    float few = lerp(HG(mu, 0.4), 1, 0.3) * exp(-od * 0.3) * 0.5;
    float many = 2.3 / (1 + 0.16 * od) * body * entering;
    return once + few + many;
}

// ---- Seen from the camera. rgb = light towards the eye (game units), a = what still shines through.
float4 MarchClouds(float3 dirW, float sceneDist, float jitter, bool rough)
{
    if (dirW.y <= 0.002) return float4(0, 0, 0, 1);
    float3 sunW = VisibleSunW(), cam = InvView3.xyz, L = 0;
    float T = 1, mu = dot(dirW, sunW);
    NearBody = mu;
    float3 sky = AverageSky(), ground = 0;
    sky *= lerp(1, float3(0.62, 0.56, 0.50), saturate(LowCover * 10 - 9) * Daylight);          // under a rain deck little blue gets in from the sides
    float3 lowSun = CloudLight(sunW, 0.6 + (CloudBottom + CloudThickness * 0.4) / 1000) / (4 * 3.14159265);
    ground = 0.12 * (lowSun * 4 * saturate(sunW.y) * (1 - LowCover * 0.8) + sky);                   // sent up by the land

    // Low clouds: big steps through clear air; inside a cloud small ones, until it has been clear for a while.
    float t0 = ToHeight(dirW.y, CloudBottom), t1 = min(ToHeight(dirW.y, CloudBottom + CloudThickness), sceneDist);
    // Curtains of rain below a front that is still on its way.
    if (Front.w > 0.9 && LowCover < 0.9)
    {
        float2 flat = normalize(dirW.xz + 1e-5);
        float toEdge = (Front.z + 1500) / max(dot(flat, Front.xy), 0.05);
        float under = min(t0, sceneDist) - toEdge;
        if (toEdge > 0 && under > 0)
        {
            float around = atan2(flat.y, flat.x);
            float streaks = NoiseMap(float2(around * 1.7 + dirW.y * 0.5 + DriftX / 60000, 0.3 + dirW.y * 0.25), 0.4).r * 0.6 + NoiseMap(float2(around * 5.1 + dirW.y * 1.4, 0.7 + dirW.y * 0.4), 0.8).r * 0.4;
            float veil = (1 - exp(-under / 2500)) * lerp(0.45, 1, smoothstep(0.35, 0.62, streaks)) * 0.9 * exp(-toEdge / CloudFade) * smoothstep(0, 4000, Front.z);
            L += veil * (sky * float3(0.26, 0.27, 0.29) + lowSun * 0.04);
            T *= 1 - veil;
        }
    }
    if (max(LowCover, Front.w) > 0.001 && t1 > t0)
    {
        float before = T;
        float3 beforeL = L;
        T = 1;
        float t = t0, first = -1, upper = 1, sumW = 0, sumD = 0;
        float3 sum = 0;
        bool fine = false;
        int clear = 0;
        LowSky here = (LowSky)0;
        float stepNow = max(CloudThickness / (rough ? 12 : 20), t0 * (rough ? 0.04 : 0.022));
        t += stepNow * jitter;
        [loop] for (int i = 0; i < (rough ? 70 : 190) && t < t1; i++)
        {
            float big = max(CloudThickness / (rough ? 12 : 20), t * (rough ? 0.04 : 0.022)), small = big / (rough ? 2 : 3.5);
            float3 p = cam + dirW * t;
            if (!fine)
            {
                here = LowSkyAt(p.xz);
                if (LowDensity(p, here, 0) > 0) { fine = true; clear = 0; t = max(t0, t - big * 0.7); }
                else t += big;
                continue;
            }
            float dens = LowDensity(p, here, rough ? 0 : t < 4000 ? 2 : 1);
            if (dens <= 0)
            {
                if (++clear > 4) fine = false;
                t += small;
                continue;
            }
            clear = 0;
            if (first < 0) { first = t; upper = SunThroughUpper(p, sunW); }
            float od = 0, lt = 0;
            [unroll] for (int k = 0; k < 5; k++)
            {
                float len = 30 << k;
                od += LowDensity(p + sunW * (lt + len * 0.5), here, k < 1 && !rough ? 1 : 0) * len;
                lt += len;
            }
            float h = saturate((HeightOf(p) - CloudBottom) / CloudThickness);
            od += LowDensity(p + sunW * 1500, here, 0) * 1400 * (1 - sunW.y);
            float body = 1 - exp(-od * 0.8 - dens * 90);
            float entering = lerp(saturate(sunW.y * 1.1 + 0.12), 1, here.Heaps * 0.45);
            float3 S = lowSun * upper * SunScatter(mu, od, body, entering)
                     + sky * lerp(0.5, 1.1, h) * lerp(1, 0.8, body) + ground * (1 - h);
            if (Front.w >= 0) S *= lerp(1, 0.48, here.Shut * saturate((0.95 - LowCover) * 8));      // a storm still on its way stands dark against the light
            float through = exp(-dens * small);
            sum += T * S * (1 - through);
            sumW += T * (1 - through); sumD += T * (1 - through) * t;
            T *= through;
            if (T < 0.01) { T = 0; break; }
            t += small;
        }
        if (sumW > 0)
        {
            float clearAir = exp(-sumD / sumW / CloudFade);          // the rest of it has sunk into the haze
            L = sum * clearAir;
            T = lerp(1, T, clearAir);
        }
        L = beforeL + before * L * (sumW > 0);
        T *= before;
    }

    // Middle layer.
    t0 = ToHeight(dirW.y, MidBottom); t1 = ToHeight(dirW.y, MidBottom + MidThickness);
    if (MidCover > 0.001 && T > 0.01 && sceneDist > t0)
    {
        float3 sun = CloudLight(sunW, 3.4) / (4 * 3.14159265);
        int steps = rough ? 4 : 10;
        float dt = (t1 - t0) / steps, Tm = 1;
        float3 sum = 0;
        float above = exp(-HighDepth((cam + dirW * t0).xz));
        [loop] for (int i = 0; i < steps; i++)
        {
            float3 p = cam + dirW * (t0 + (i + jitter) * dt);
            float dens = MidDensity(p);
            if (dens <= 0) continue;
            float od = (MidDensity(p + sunW * 60) * 90 + MidDensity(p + sunW * 220) * 220);
            float body = 1 - exp(-od * 0.8 - dens * 60);
            float3 S = sun * above * SunScatter(mu, od, body, saturate(sunW.y * 1.1 + 0.2)) + sky * 0.85;
            float through = exp(-dens * min(dt, 1200));
            sum += Tm * S * (1 - through);
            Tm *= through;
        }
        float clearAir = exp(-t0 / CloudFade);
        L += T * sum * clearAir;
        T *= lerp(1, Tm, clearAir);
    }

    // High veils.
    float th = ToHeight(dirW.y, HighHeight);
    if (HighCover > 0.001 && T > 0.01 && sceneDist > th)
    {
        float od = HighDepth((cam + dirW * th).xz) / max(dirW.y, 0.2);
        float3 S = CloudLight(sunW, 8) / (4 * 3.14159265) * SunScatter(mu, od * 0.5, saturate(od) * 0.35, 1) + sky * 0.7;
        float clearAir = exp(-th / CloudFade), through = exp(-od);
        L += T * S * (1 - through) * clearAir;
        T *= lerp(1, through, clearAir);
    }
    return float4(L, T);
}

// God rays: hazy air (thinning with height) between the camera and the clouds, lit wherever the clouds let the sun
// through. airT = how much of the background still shows through. The shadows come from last frame's shadow map: it
// holds them for the camera's height, so follow the sun's direction down to there.
static const float HazeScatter = 0.00023, HazeHeight = 1100;   // light scattered per metre at the camera; e-fold height
float3 SunBeams(float3 dirW, float3 sunW, float sceneDist, float jitter, out float airT)
{
    airT = 1;
    if (BeamStrength <= 0) return 0;
    float len = min(sceneDist, 9000);
    if (dirW.y > 0.002) len = min(len, ToHeight(dirW.y, CloudBottom));
    float mu = dot(dirW, sunW), phase = lerp(HG(mu, 0.7), 1, 0.22);
    float3 sun = BodyLight(sunW, 0.5) * lerp(0.35, 1, Daylight) / (4 * 3.14159265) * BeamStrength * phase;
    float3 ambient = AverageSky() * 0.3;
    float dt = len / 48, all = 0, shone = 0;
    float3 L = 0;
    [loop] for (int k = 0; k < 48; k++)
    {
        float t = (k + jitter) * dt, h = dirW.y * t;
        float scatter = HazeScatter * min(exp(-h / HazeHeight), 2) * dt;
        float lit = sunW.y > 0.02 ? 1 : 0;
        if (CloudMap.z > 0 && sunW.y > 0.02)
        {
            float2 uv = (InvView3.xz + dirW.xz * t - sunW.xz / sunW.y * h - CloudMap.xy) / CloudMap.z + 0.5;
            float inside = saturate((0.5 - max(abs(uv.x - 0.5), abs(uv.y - 0.5))) * 12);
            lit = lerp(1 - LowCover * 0.7, CloudMapLast.SampleLevel(LinearSamp, saturate(uv), 0), inside);
        }
        // Most of the scattered light carries on nearly straight, so haze hides less than it glows.
        float lost = scatter * 0.3;
        L += airT * ambient * lost;
        all += airT * scatter;
        shone += airT * scatter * lit;
        airT *= exp(-lost);
    }
    // A line of sight crosses several beams and gaps, which evens them out; the eye picks out the difference. So bring it
    // out: views mostly through shade stay clear, views along a beam glow.
    float share = shone / max(all, 1e-6);
    return L + sun * all * share * smoothstep(0.2, 0.95, share);
}
";
}
