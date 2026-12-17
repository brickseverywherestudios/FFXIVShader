// Our renderer, the core (cs_6_5, entry "main"). Layout: Render/Core/CoreRenderer.cs. Plan: docs/renderer-plan.md.
//
// For every pixel the game drew: what the surface is comes from the game's G-buffer; ALL light on it is traced here.
// Nothing in this file may read the game's lighting (LightDiffuse, the scene picture, its shadow masks).
// Milestone 2: sun or moon, sky, glowing materials, several bounces, shine. No lamps yet.
//
// One frame gives a grainy picture (a few light paths per pixel). NVIDIA Ray Reconstruction makes it clean, helped by
// the guide textures written here (surface colour, shine colour, direction + roughness, depth, reflection distance).
// The same code runs with the camera moving or still.

#define RS "CBV(b0), SRV(t0), " \
           "DescriptorTable(SRV(t1, numDescriptors=4), SRV(t16, numDescriptors=8), UAV(u0, numDescriptors=9)), " \
           "SRV(t5), SRV(t6), SRV(t7), SRV(t8), SRV(t9), SRV(t10), SRV(t13), SRV(t14), SRV(t15), UAV(u11), UAV(u12), SRV(t24), SRV(t25), SRV(t26), SRV(t27), SRV(t28), SRV(t29), SRV(t30), SRV(t31), SRV(t32), SRV(t33), SRV(t34), SRV(t35), SRV(t36), SRV(t37), " \
           "StaticSampler(s0, filter=FILTER_MIN_MAG_MIP_LINEAR, addressU=TEXTURE_ADDRESS_WRAP, addressV=TEXTURE_ADDRESS_CLAMP, addressW=TEXTURE_ADDRESS_CLAMP)"

#include "RtCommon.hlsli"

cbuffer Params : register(b0)
{
    float P11; float P22; float Width; float Height;
    float4 InvView0; float4 InvView1; float4 InvView2; float4 InvView3;   // view -> world (row-vector)
    float4 ViewX; float4 ViewY; float4 ViewZ;                             // world -> view
    float3 SunDir; float SunCosAngle;                                     // towards the sun/moon; cos of its radius
    uint Frame; uint Bounces; uint Paths; uint Flags;
    float Near; float MaxDistance; float EmissiveStrength; uint View;
    float4 CloudMap;                                                      // centre x, z, size, strength (0 = off)
    float4 HairRect;                                                      // pixels that can show our hair: left, top, right, bottom
    float4 LastX; float4 LastY; float4 LastW;                             // world -> last frame's screen (clip x, y, w)
    float4 Head; float4 HeadUp;                                           // middle of the skull, body size; up from there
    float4 LampGrid;                                                      // lamps: low corner of the grid; w = 0: none
    float4 HairBall;                                                      // centre and radius of a ball around all our hair
    float4 Fill;                                                          // places without a sky: their soft light from all around (rgb)
    float4 WaterInfo;                                                     // x = seconds, y and z = the wind (m/s), w = seconds since last frame
    float4 AirInfo;                                                       // x, y = how far the wind has blown so far (m), z = rain (0..1), w = how wet everything outside is (0..1)
};
static const uint FlagLightsOff = 1;
static const uint FlagIndoors = 4;
static const uint FlagTestFlow = 16;    // order "core flow 1": all water flows
static const uint FlagWater = 8;        // our own water replaces the game's (milestone 6)      // no sky, no sun: a room is lit by its lamps alone
static const uint FlagStrands = 2;      // real hair strands are in the scene (Render/Scene/StrandHair.cs)   // the black test: every light of ours off, solid surfaces must be exactly black

Texture2D<float> GameDistance : register(t1);   // camera distance; sky = 1e6; negative = character
Texture2D<float4> SmoothNormals : register(t2); // gBuffers[4]: without normal map. Glowing scenery: sqrt(glow), a > 0
Texture2D<float4> GBuffer0 : register(t3);      // rgb = normal with normal map, a = material type / 255
Texture2D<float4> Albedo : register(t4);        // gBuffers[2]: sqrt(surface colour)
Texture2D<float4> Material : register(t16);     // gBuffers[1]: g = roughness, b = tint of the shine
Texture2D<float4> SkyMap : register(t17);       // 128x64 longitude x latitude, +Y up (VolumetricEffect)
Texture2D<float4> SunLight : register(t18);     // 1x1: irradiance of the sun/moon above the clouds
Texture2D<float> CloudMapTex : register(t19);   // how much sun the clouds let through, seen from above
Texture2D<float> HairDistance : register(t20);  // the see-through layer (hair edges, fur, leaf edges): camera distance, 1e6 = nothing
Texture2D<float4> Hair0 : register(t21);        // its normal + material type
Texture2D<float4> Hair1 : register(t22);        // its roughness
Texture2D<float4> Hair2 : register(t23);        // its sqrt(colour), a = how solid it is
SamplerState LinearSamp : register(s0);

RWTexture2D<float4> ColourOut : register(u0);        // the grainy picture
RWTexture2D<float4> AlbedoOut : register(u1);        // guides for Ray Reconstruction
RWTexture2D<float4> ShineAlbedoOut : register(u2);
RWTexture2D<float4> NormalRoughOut : register(u3);
RWTexture2D<float> DepthOut : register(u4);
RWTexture2D<float> HitDistanceOut : register(u5);
RWTexture2D<float2> MotionOut : register(u6);        // the game's movement per pixel; where our hair is, the hair's
RWTexture2D<float> HairOverSkyOut : register(u7);    // in front of the sky: how much of the pixel is hair
RWTexture2D<float> HairDepthOut : register(u8);      // depth of our hair for the game (> 0), over the sky as a negative number
RWByteAddressBuffer CharColours : register(u11);     // learned character colours (Shaders/CharResolve.hlsl)
RWByteAddressBuffer Probe : register(u12);
StructuredBuffer<float3> StrandVerts : register(t26);   // this frame's hair strands: 4 corners per segment (Strands.hlsl)
struct Lamp { float3 Position; float Range; float3 Colour; float CosOuter; float3 Direction; float CosInner; float ShadowFrom; float3 Right; float2 Half; float Power; float Pad0; float4 Pad1; };
StructuredBuffer<Lamp> Lamps : register(t30);           // the game's lamps and their grid (Render/Scene/LightCapture.cs)
StructuredBuffer<uint> LampCells : register(t31);       // per 4 m cell: first entry in LampList << 8 | how many
StructuredBuffer<uint> LampList : register(t32);
StructuredBuffer<float3> LastStrandVerts : register(t28);
StructuredBuffer<float3> LastCharPositions : register(t29);
StructuredBuffer<float4> StrandSegs : register(t27);    // per segment: uv on the hair picture, mesh, the strand's shade           // numbers read back on the CPU: see the end of main

static const float Pi = 3.14159265;

uint Hash(uint x) { x ^= x >> 16; x *= 0x7feb352d; x ^= x >> 15; x *= 0x846ca68b; x ^= x >> 16; return x; }
float Rand(inout uint s) { s = Hash(s); return (s & 0xFFFFFF) / 16777216.0; }
float Luma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

void Basis(float3 n, out float3 t, out float3 b)
{
    t = abs(n.y) < 0.99 ? normalize(cross(n, float3(0, 1, 0))) : normalize(cross(n, float3(1, 0, 0)));
    b = cross(n, t);
}

float3 CosineSample(float3 n, float u1, float u2)
{
    float3 t, b; Basis(n, t, b);
    float r = sqrt(u1), phi = 2 * Pi * u2;
    return normalize(t * (r * cos(phi)) + b * (r * sin(phi)) + n * sqrt(max(0, 1 - u1)));
}

// A random direction inside the sun's disk (cone around SunDir).
float3 SunSample(inout uint seed)
{
    float cosT = lerp(1, SunCosAngle, Rand(seed)), sinT = sqrt(max(0, 1 - cosT * cosT)), phi = 2 * Pi * Rand(seed);
    float3 t, b; Basis(SunDir, t, b);
    return normalize(t * (sinT * cos(phi)) + b * (sinT * sin(phi)) + SunDir * cosT);
}

// How much of the sunlight the clouds around here take away (0 = clear). Set once per pixel in main.
static float CloudsTake = 0;

float3 Sky(float3 d)
{
    float2 uv = float2(atan2(d.z, d.x) / (2 * Pi) + 0.5, acos(clamp(d.y, -1, 1)) / Pi);
    if ((Flags & FlagLightsOff) != 0) return 0;
    if ((Flags & FlagIndoors) != 0) return Fill.rgb;
    float3 sky = SkyMap.SampleLevel(LinearSamp, uv, 0).rgb;
    // Clouds don't swallow the sunlight they block: about a third of it comes out underneath, evenly, as the grey
    // light of an overcast day. (The drawn clouds only know light scattered once, which leaves them far too dark.)
    if (d.y > 0) sky += Luma(SunLight[int2(0, 0)].rgb) * float3(0.97, 1, 1.05) * saturate(SunDir.y) * CloudsTake * 0.35 / Pi;
    return sky;
}

float3 SunIrradiance() { return (Flags & (FlagLightsOff | FlagIndoors)) != 0 ? 0 : SunLight[int2(0, 0)].rgb; }

// How much sunlight the clouds let through at a world position (1 = none in the way). Four soft taps (the map
// is coarse: one value per 16 world units), and only CloudMap.w of the shadow (the weather's cloud shadow).
float CloudShade(float3 p)
{
    if (CloudMap.w <= 0) return 1;
    float2 uv = (p.xz - CloudMap.xy) / CloudMap.z + 0.5;
    if (any(uv < 0) || any(uv > 1)) return 1;
    float t = 1.0 / 512;
    float T = (CloudMapTex.SampleLevel(LinearSamp, uv + float2(-t, -t), 0) + CloudMapTex.SampleLevel(LinearSamp, uv + float2(t, -t), 0) +
               CloudMapTex.SampleLevel(LinearSamp, uv + float2(-t, t), 0) + CloudMapTex.SampleLevel(LinearSamp, uv + float2(t, t), 0)) * 0.25;
    return lerp(1, T, CloudMap.w);
}

// True if nothing blocks the segment (leaf cut-outs let light through; water is see-through).
bool Visible(float3 origin, float3 dir, float len, uint mask)
{
    RayDesc r;
    r.Origin = origin; r.Direction = dir; r.TMin = 0.01; r.TMax = len;
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, mask, r);
    HairLetsLight = true;
    TRACE_WITH_CUTOUTS(q)
    HairLetsLight = false;
    return q.CommittedStatus() == COMMITTED_NOTHING;
}

float3 CharacterColour(uint mesh)
{
    float4 c = asfloat(CharColours.Load4(min(mesh, 255) * 32 + 16));
    return c.w > 0 ? c.rgb : float3(0.3, 0.3, 0.3);
}

// World position -> pixel and camera distance. False if off-screen or behind the camera.
bool Project(float3 p, out int2 pixel, out float dist)
{
    float4 p1 = float4(p, 1);
    float3 v = float3(dot(p1, ViewX), dot(p1, ViewY), dot(p1, ViewZ));
    dist = length(v);
    pixel = 0;
    if (v.z > -0.05) return false;
    float2 ndc = float2(v.x * P11 / -v.z, v.y * P22 / -v.z);
    if (any(abs(ndc) > 1)) return false;
    float2 uv = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
    pixel = min(int2(uv * float2(Width, Height)), int2(Width - 1, Height - 1));
    return true;
}

// What shines by itself. The game can't store glow above 1, about as bright as a wall in the shade of our daylight, so neon
// looked like paint in bright places. Its bright parts get back what was cut off; faint glow stays faint. In the dark 1 is
// plenty (CoreRenderer.neon).
float3 Shining(float3 g)
{
    float most = saturate(max(g.r, max(g.g, g.b)));
    return g * (1 + EmissiveStrength * most * most);
}

struct Hit { float3 Position; float3 Normal; float3 Albedo; float3 Emissive; float3 Bumpy; float Rough; float Tint; };   // Bumpy: the normal with bumps

// Surface data at a committed hit. Where the game drew the same spot on screen, its exact colour is used.
Hit SurfaceAt(RayQuery<RAY_FLAG_NONE> q, float3 origin, float3 dir)
{
    TriangleRef tr;
    COMMITTED_REF(q, tr)
    TriangleData td = FetchTriangle(tr);
    Hit h;
    h.Position = origin + dir * q.CommittedRayT();
    float3 geometric;
    h.Normal = ShadingNormal(td, (float3x3)q.CommittedObjectToWorld3x4(), dir, geometric);
    h.Emissive = 0;
    h.Bumpy = h.Normal; h.Rough = 0.7; h.Tint = 0;
    int charMesh = CharacterMesh(td.Material);
    float4 real;
    if (CrowdMeshOf(td.Material) >= 0) h.Albedo = CrowdColour(CrowdMeshOf(td.Material), td.Uv).rgb;
    else if (charMesh >= 0) h.Albedo = CharacterTexture(charMesh, td.Uv, real) ? real.rgb : CharacterColour(charMesh);
    else
    {
        Surface s = SceneryAt(td, (float3x3)q.CommittedObjectToWorld3x4(), h.Normal);
        h.Albedo = s.Colour; h.Bumpy = s.Normal; h.Rough = s.Rough; h.Tint = s.Tint;
        if (td.Material >= 0) h.Emissive = Shining(GlowAt(td.Material, td.Uv));
    }
    int2 px; float camDist;
    if (Project(h.Position, px, camDist) && abs(abs(GameDistance[px]) - camDist) < 0.02 * camDist + 0.1)
    {
        float3 a = Albedo[px].rgb;
        h.Albedo = a * a;                               // the game's own colour (dyes, decals, blended terrain)
        h.Rough = Material[px].g;                       // ... and shine (wet ground)
        if (charMesh < 0 && CrowdMeshOf(td.Material) < 0)
        {
            h.Tint = Material[px].b;
            // ... and glow: the game colours it per object, which our copy doesn't know.
            float4 shines = SmoothNormals[px];
            if ((uint)(GBuffer0[px].a * 255 + 0.5) >= 128) h.Emissive = shines.a > 0.004 ? Shining(shines.rgb * shines.rgb) : 0;
        }
    }
    h.Albedo = min(h.Albedo, 0.95);                     // nothing reflects everything (keeps paths finite)
    return h;
}

// ---------------------------------------------------------------- lamps

// The game's lamp colours next to our sun: its own sun is 1.96 in the same numbers, ours 2.42 (both as light / pi), which
// makes 1.2; a little more so that lanterns carry the night.
static const float LampScale = 1.5;

// Light / pi of a lamp at a point, without shadow. As the game's lamp shaders: 1 / distance^Power, whole until 70%
// of the range, then fading out (their curve texture); a spot fades between its two cones.
// Where a lamp's light comes from, seen from p: from the lamp itself; a window's comes straight out of its pane, a tube's from its nearest point.
// CosOuter tells them apart: -2 = lamp, -3 = window, -4 = tube (along Direction, Half.x to both sides).
float3 LampFrom(Lamp l, float3 p)
{
    if (l.CosOuter < -3.5) return l.Position + l.Direction * clamp(dot(p - l.Position, l.Direction), -l.Half.x, l.Half.x);
    return l.CosOuter < -2.5 ? p - l.Direction * dot(p - l.Position, l.Direction) : l.Position;
}

float3 LampAt(Lamp l, float3 to, float d2)
{
    bool tube = l.CosOuter < -3.5;
    if (l.CosOuter < -2.5 && !tube)
    {
        if (dot(to, l.Direction) > 0) return 0;                     // behind the window
    }
    float x = d2 / (l.Range * l.Range);
    if (x >= 1) return 0;
    // Closer than a metre it gets no brighter (the game's lamps are made for that).
    float f = (1 - smoothstep(0.47, 1, x)) / pow(max(d2, 1), l.Power * 0.5);
    if (l.CosOuter > -1.5) f *= saturate((dot(-to, l.Direction) - l.CosOuter) / max(l.CosInner - l.CosOuter, 1e-3));
    return l.Colour * (f * LampScale);
}

// One of the lamps that reach this spot, brighter ones more often. light: what stands for all of them (shadow still to be
// tested along dir, up to len). front: 1 = a surface facing n, 0 = something round like a hair (lit from any side).
bool PickLamp(float3 p, float3 n, float front, inout uint seed, out float3 dir, out float len, out float3 light)
{
    dir = n; len = 0; light = 0;
    if (LampGrid.w == 0 || (Flags & FlagLightsOff) != 0) return false;
    int3 c = (int3)floor((p - LampGrid.xyz) / 4);
    if (any(c < 0) || any(c >= int3(48, 16, 48))) return false;
    uint cell = LampCells[(c.z * 16 + c.y) * 48 + c.x], count = cell & 255, first = cell >> 8;
    float sum = 0, mine = 0, pane = 1;
    uint best = 0;
    [loop] for (uint i = 0; i < count; i++)
    {
        Lamp l = Lamps[LampList[first + i]];
        float3 from = LampFrom(l, p), to = from - p;
        float inPane = 1;
        if (l.CosOuter < -2.5 && l.CosOuter > -3.5)
        {
            // Soft towards the pane's edges, as the game's.
            float3 off = from - l.Position;
            float2 in2 = l.Half - abs(float2(dot(off, l.Right), dot(off, cross(l.Direction, l.Right))));
            inPane = saturate(min(in2.x, in2.y) * 2.83);
            inPane *= inPane;
        }
        float d2 = max(dot(to, to), 1e-4);
        to *= rsqrt(d2);
        float w = Luma(LampAt(l, to, d2)) * lerp(0.5, saturate(dot(n, to)), front) * inPane;
        if (w <= 0) continue;
        sum += w;
        if (Rand(seed) * sum < w) { best = i; mine = w; pane = inPane; }
    }
    if (mine <= 0) return false;
    Lamp l = Lamps[LampList[first + best]];
    // A lamp is a small ball, not a point: soft shadow edges.
    float z = Rand(seed) * 2 - 1, a = Rand(seed) * 2 * Pi;
    float3 near = LampFrom(l, p), from = near;
    float nearD2 = max(dot(near - p, near - p), 1e-4);
    // A tube shines from along its length: shadows soft in that direction.
    if (l.CosOuter < -3.5)
        from = LampFrom(l, p + l.Direction * ((Rand(seed) - 0.5) * 0.7 * sqrt(nearD2)));
    float3 to = from + float3(sqrt(1 - z * z) * float2(cos(a), sin(a)), z).xzy * 0.07 - p;
    float d2 = max(dot(to, to), 1e-4), d = sqrt(d2);
    dir = to / d;
    len = d - min(l.ShadowFrom, d * 0.5);
    light = LampAt(l, dir, l.CosOuter < -3.5 ? nearD2 : d2) * (sum / mine * pane);
    return true;
}

// GGX (Trowbridge-Reitz) pieces. a2 = roughness^4 (alpha = roughness^2, as the game's own lighting).
float D_GGX(float nh, float a2) { float d = nh * nh * (a2 - 1) + 1; return a2 / (Pi * d * d); }
float Vis_Smith(float nl, float nv, float a2)   // G / (4 nl nv), height-correlated
{
    return 0.5 / (nl * sqrt(nv * nv * (1 - a2) + a2) + nv * sqrt(nl * nl * (1 - a2) + a2));
}
float3 F_Schlick(float3 f0, float vh) { return f0 + (1 - f0) * pow(1 - vh, 5); }

// Highlight on a surface met by a reflection.
float3 Highlight(Hit h, float3 n, float3 l, float3 v)
{
    float a2 = max(pow(clamp(h.Rough, 0.15, 1), 4), 1e-4);
    float3 half_ = normalize(l + v);
    return D_GGX(saturate(dot(n, half_)), a2) * Vis_Smith(max(dot(n, l), 1e-3), max(dot(n, v), 1e-3), a2) * F_Schlick(lerp(0.04, h.Albedo, h.Tint), saturate(dot(v, half_)));
}

// Ceiling for what one random path may bring back (sunlit ground is about 1-3 here, the sky 0.1-0.3).
static const float PathClamp = 10;

// ---------------------------------------------------------------- water: the waves (docs/findings.md, "Water")

static const int WaveCount = 44;
static const float ShortestWave = 0.035;

struct WaveSum
{
    float2 Slope;       // of the waves large enough to be seen
    float3 Spread;      // how much the slopes of the others scatter: xx, zz, xz
    float Height;
    float2 Shift;       // water at a crest is pushed together: sharp crests, wide troughs
    float Squeeze;
    float3 Bend;        // curvature xx, zz, xz (focuses light)
};

float WaveNoise(float2 p)
{
    float2 c = floor(p), f = p - c;
    f = f * f * (3 - 2 * f);
    uint2 i = (uint2)(int2)c;
    #define CORNER(cx, cy) ((Hash((i.x + cx) * 73856093u ^ (i.y + cy) * 19349663u) & 0xFFFF) / 65535.0)
    return lerp(lerp(CORNER(0, 0), CORNER(1, 0), f.x), lerp(CORNER(0, 1), CORNER(1, 1), f.x), f.y);
}

// Gusts: patches of ruffled and of smooth water that travel with the wind. Mean about 1.
float Gusts(float2 x)
{
    float2 w = AirInfo.xy;
    float g = WaveNoise((x - w * 0.8) / 31) * 0.6 + WaveNoise((x.yx - w.yx * 0.6) / 97 + 17.3) * 0.4;
    return lerp(0.2, 1.8, smoothstep(0.25, 0.75, g));
}

// The surface at x (metres, world). Sizes of the waves: the longest follow from the wind and the fetch (JONSWAP), all
// shorter ones carry equal steepness per octave, together what Cox and Munk measured at sea for that wind. No two share a
// direction or a length ratio, so the pattern never repeats. View: pixel size along and across the view on the water;
// waves smaller than that can't be drawn, they only scatter the reflection (Spread).
static const float StrongWind = 12;
// How fast waves run by themselves: 1 on still water. On a river the current carries the ripples instead; were they to keep
// running with the wind as on a lake, a slow river would seem to flow sideways.
static float WaveOwn = 1;
WaveSum Waves(float2 x, float fetch, float gust, float2 viewAlong, float2 pixel, int count)
{
    WaveSum o = (WaveSum)0;
    float U = max(length(WaterInfo.yz), 0.5);
    float windAngle = atan2(WaterInfo.z, WaterInfo.y);
    // Real crests are short. Ours are endless lines: far away the few that run straight at the horizon would stay sharp while
    // all others blur, and draw a fan. So they blur too.
    pixel.y = max(pixel.y, pixel.x * 0.25);
    float peakHz = max(3.5 * 9.81 / U * pow(9.81 * max(fetch, 5) / (U * U), -0.33), 0.13 * 9.81 / U);
    float peak = 9.81 / (2 * Pi * peakHz * peakHz);
    // The set of waves stays the same in every wind, only their heights change: else they would all slide about while the
    // wind rises.
    float strong = max(3.5 * 9.81 / StrongWind * pow(9.81 * max(fetch, 5) / (StrongWind * StrongWind), -0.33), 0.13 * 9.81 / StrongWind);
    float longest = max(1.8 * 9.81 / (2 * Pi * strong * strong), 0.4);
    float octaves = log(longest / ShortestWave);
    float steep = 0.003 + 0.00512 * U;                       // mean square slope
    float each = steep * 0.88 / WaveCount * 2;               // slope^2 of one wave (its mean square is half)
    o.Spread = float3(1, 1, 0) * steep * 0.12 * 0.5 * gust;  // ripples below 3.5 cm
    [loop] for (int i = 0; i < count; i++)
    {
        float r = frac(i * 0.7548777 + 0.31), q = frac(i * 0.5698403 + 0.17);
        float len = longest * exp(-octaves * (i + r) / WaveCount);
        float k = 2 * Pi / len;
        float angle = windAngle + (q * 2 - 1) * lerp(0.55, 1.9, saturate(i * 1.4 / WaveCount));
        float2 d; sincos(angle, d.y, d.x);
        float s2 = each * exp(-1.25 * (len / peak) * (len / peak));
        float near = log(len / peak);
        s2 *= 1 + 2.3 * exp(-near * near * 4);               // the waves the wind is building right now are the steepest
        s2 *= lerp(gust, 1, saturate(len / 3 - 0.3));        // gusts ruffle the short waves
        float along = dot(d, viewAlong), across = d.x * viewAlong.y - d.y * viewAlong.x;
        float f = k * 0.35;
        float seen = exp(-0.5 * f * f * (along * along * pixel.x * pixel.x + across * across * pixel.y * pixel.y));
        float lost = s2 * 0.5 * (1 - seen * seen);
        o.Spread += lost * float3(d.x * d.x, d.y * d.y, d.x * d.y);
        float slope = sqrt(s2) * seen;
        float sn, cs;
        sincos(k * dot(d, x) - sqrt(9.81 * k + 7.4e-5 * k * k * k) * WaterInfo.x * WaveOwn + i * 2.39996, sn, cs);
        o.Slope += d * slope * cs;
        o.Height += slope / k * sn;
        o.Shift += d * (0.8 * slope / k * cs);
        o.Squeeze += 0.8 * slope * sn;
        o.Bend -= slope * k * sn * float3(d.x * d.x, d.y * d.y, d.x * d.y);
    }
    return o;
}

// Set while following light into water: height of the surface (1e9 = not under water), its fetch, what it swallows per metre.
static float WaterTop = 1e9, WaterFetch = 0;
static float2 WaterCarry = 0;        // the current there, metres per second towards x and z
static float3 WaterTakes = 0;
static float3 FirstAlbedo = 0;       // colour of the first surface TraceRadiance met

// Sunlight on something under water: dimmed on the way down, and gathered into bright lines by the waves above it.
float3 SunUnderWater(float3 p)
{
    float depth = max(WaterTop - p.y, 0);
    float3 down = refract(-SunDir, float3(0, 1, 0), 0.75);
    down /= max(-down.y, 0.3);                               // per metre of depth
    float2 at = p.xz - down.xz * depth;
    // The sun is a disc: the deeper, the more it blurs the small waves' lines.
    float blur = 0.01 + depth * 0.012;
    WaveSum w;
    float carried = length(WaterCarry);
    if (carried < 0.05) w = Waves(at, WaterFetch, Gusts(at), float2(1, 0), blur.xx * 2, WaveCount);
    else
    {
        // The same two sets that ride the current up top (WriteWater), so the bright lines drift downstream with them.
        float age = frac(WaterInfo.x / 2.6), share = abs(age * 2 - 1);
        float rough = 1 + min(carried, 2.5) * 0.9;
        w = Waves(at - WaterCarry * 2.6 * (age - 0.5), WaterFetch, Gusts(at) * rough, float2(1, 0), blur.xx * 2, WaveCount);
        WaveSum v = Waves(at + float2(31.7, -17.9) - WaterCarry * 2.6 * (frac(age + 0.5) - 0.5), WaterFetch, Gusts(at) * rough, float2(1, 0), blur.xx * 2, WaveCount);
        float a = 1 - share, b = share, even = 1 / sqrt(a * a + b * b);
        w.Bend = (w.Bend * a + v.Bend * b) * even;
    }
    float f = depth * 0.25;
    float bright = 1 / max(abs((1 + f * w.Bend.x) * (1 + f * w.Bend.y) - f * f * w.Bend.z * w.Bend.z), 0.2);
    return exp(-WaterTakes * depth * length(down)) * lerp(1, bright, 0.85) * 0.9;
}


// Radiance arriving along a ray: the sky if it escapes, else what the surface it hits sends back, followed over several
// bounces. firstHit: how far the first surface was (the sky: MaxDistance).
// mirror: what is seen is a reflection, so the first surface shows its own bumps and highlights too.
float3 TraceRadiance(float3 origin, float3 dir, uint mask, inout uint seed, out float firstHit, bool mirror)
{
    float3 sum = 0, throughput = 1;
    firstHit = MaxDistance;
    [loop] for (uint bounce = 0; bounce < Bounces; bounce++)
    {
        RayDesc ray;
        ray.Origin = origin; ray.Direction = dir; ray.TMin = 0.01; ray.TMax = MaxDistance;
        RayQuery<RAY_FLAG_NONE> q;
        q.TraceRayInline(World, RAY_FLAG_NONE, mask, ray);
        TRACE_WITH_CUTOUTS(q)
        if (q.CommittedStatus() != COMMITTED_TRIANGLE_HIT) { sum += throughput * Sky(dir); break; }
        if (bounce == 0) firstHit = q.CommittedRayT();

        Hit h = SurfaceAt(q, origin, dir);
        float3 p = h.Position + h.Normal * 0.02;
        if ((Flags & FlagLightsOff) == 0) sum += throughput * h.Emissive * (mirror && bounce == 0 ? 1 : 1 + EmissiveStrength);   // the light it sends out was cut off just the same
        if (bounce == 0) FirstAlbedo = h.Albedo;
        // Rooms and caves: the place's soft light lies on everything we see lit by others, never on a surface directly,
        // so corners and gaps stay dark and colours rub off.
        if (bounce == 0 && (Flags & (FlagIndoors | FlagLightsOff)) == FlagIndoors) sum += h.Albedo * Fill.rgb;
        bool wet = bounce == 0 && p.y < WaterTop && WaterTop < 1e8;

        // Sunlight on the surface that was hit. Diffuse surface: radiance = colour / pi * irradiance.
        float3 s = SunSample(seed);
        bool shows = mirror && bounce == 0;
        float3 n = shows ? h.Bumpy : h.Normal;
        float ndl = dot(n, s);
        if (ndl > 0 && dot(h.Normal, s) > 0 && Visible(p, s, MaxDistance, MaskSolid))
        {
            float3 light = SunIrradiance() * CloudShade(p) * ndl * (wet ? SunUnderWater(p) : 1);
            sum += throughput * h.Albedo * light / Pi;
            if (shows) sum += throughput * min(light * Highlight(h, n, s, -dir), 8);
        }

        // One lamp, for all of them.
        float3 toLamp, lampLight;
        float lampLen;
        if (PickLamp(p, n, 1, seed, toLamp, lampLen, lampLight) && Visible(p, toLamp, lampLen, MaskSolid))
        {
            sum += throughput * h.Albedo * lampLight * saturate(dot(n, toLamp));
            if (shows) sum += throughput * min(lampLight * Pi * saturate(dot(n, toLamp)) * Highlight(h, n, toLamp, -dir), 8);
        }

        throughput *= h.Albedo;          // cosine sampling: the colour is the whole weight
        if (wet) throughput *= exp(-WaterTakes * (WaterTop - p.y) * 1.3);       // the sky's light came down through water too
        if (bounce >= 1)
        {
            float keep = saturate(max(throughput.r, max(throughput.g, throughput.b)) * 1.5);
            if (Rand(seed) >= keep) break;
            throughput /= max(keep, 1e-3);
        }
        SkipHairSheets = false;
        origin = p;
        dir = CosineSample(n, Rand(seed), Rand(seed));
        if (dot(dir, h.Normal) < 0.01) dir = normalize(dir - 1.02 * dot(dir, h.Normal) * h.Normal);
        mask = MaskSolid;
    }
    return min(sum, PathClamp);
}

// A half vector from the GGX distribution (pdf = D * nh).
float3 SampleGGX(float3 n, float a2, float u1, float u2)
{
    float cosT = sqrt((1 - u1) / (1 + (a2 - 1) * u1)), sinT = sqrt(max(0, 1 - cosT * cosT)), phi = 2 * Pi * u2;
    float3 t, b; Basis(n, t, b);
    return normalize(t * (sinT * cos(phi)) + b * (sinT * sin(phi)) + n * cosT);
}

// ---------------------------------------------------------------- skin

static const uint TypeSkin = 33, TypeHair = 35, TypeEye = 47;

float3 ViewDirection(float2 pixel)
{
    float2 uv = (pixel + 0.5) / float2(Width, Height);
    float3 dv = normalize(float3((uv.x * 2 - 1) / P11, (1 - uv.y * 2) / P22, -1));
    return normalize(dv.x * InvView0.xyz + dv.y * InvView1.xyz + dv.z * InvView2.xyz);
}

// Light enters skin and leaves it a little further on: red travels furthest. Distances (metres) from measured skin
// (Jensen 2001: 3.67, 1.37, 0.68 mm), in Burley's diffusion profile.
static const float3 SkinReach = float3(0.00367, 0.00137, 0.00068) / 3.5;
float3 SkinProfile(float r) { r = max(r, 1e-6); return (exp(-r / SkinReach) + exp(-r / (3 * SkinReach))) / (8 * Pi * SkinReach * r); }

// Picks the spot where the light that leaves here went in. Moves p and n there; returns its weight per colour.
float3 SkinEntry(inout float3 p, inout float3 n, inout float3 ng, float3 V, inout uint seed)
{
    float pick = Rand(seed) * 3;
    float reach = pick < 1 ? SkinReach.r : pick < 2 ? SkinReach.g : SkinReach.b;
    float r = -log(max(1 - Rand(seed), 1e-6)) * reach * (Rand(seed) < 0.25 ? 1 : 3), phi = 2 * Pi * Rand(seed);
    float3 t, b; Basis(ng, t, b);
    float3 R = SkinProfile(r), weight = R / max((R.r + R.g + R.b) / 3, 1e-9);
    int2 px; float far;
    if (!Project(p + (t * cos(phi) + b * sin(phi)) * r, px, far)) return weight;
    float there = GameDistance[px];
    float4 g = GBuffer0[px];
    if (there > 0 || (uint)(g.a * 255 + 0.5) != TypeSkin || abs(-there - far) > 0.004 + r) return weight;   // not the same skin
    p = InvView3.xyz + ViewDirection(px) * -there;
    n = normalize(g.rgb * 2 - 1 + 1e-5);
    ng = normalize(SmoothNormals[px].rgb * 2 - 1 + 1e-5);
    if (dot(ng, V) < 0) ng = -ng;
    return weight;
}

// How much light comes through this many metres of skin (Jimenez 2010, a fit to measured skin).
float3 ThroughSkin(float metres)
{
    float mm = metres * 1000, d = -mm * mm;
    return float3(0.233, 0.455, 0.649) * exp(d / 0.0064) + float3(0.1, 0.336, 0.344) * exp(d / 0.0484) +
           float3(0.118, 0.198, 0) * exp(d / 0.187) + float3(0.113, 0.007, 0.007) * exp(d / 0.567) +
           float3(0.358, 0.004, 0) * exp(d / 1.99) + float3(0.078, 0, 0) * exp(d / 7.41);
}

// ---------------------------------------------------------------- hair

float Bell(float width, float x) { return exp(-0.5 * x * x / (width * width)) / (2.5066 * width); }
float HairFresnel(float c) { return 0.046 + 0.954 * pow(1 - saturate(c), 5); }

// Light off and through one strand (Marschner 2003 in Karis' 2016 approximation): the white highlight, light passing
// through (glow when lit from behind) and the coloured second highlight. T = along the strand, root to tip;
// facing = how squarely the lock faces the light (strands behind others get less).
float3 HairShine(float3 T, float3 L, float3 V, float3 colour, float rough, float facing)
{
    float sl = clamp(dot(T, L), -1, 1), sv = clamp(dot(T, V), -1, 1), vl = dot(V, L);
    float cd = cos(0.5 * abs(asin(sv) - asin(sl)));
    float3 lp = L - sl * T, vp = V - sv * T;
    float cp = dot(lp, vp) * rsqrt(dot(lp, lp) * dot(vp, vp) + 1e-4), ch = sqrt(saturate(0.5 + 0.5 * cp));
    float b = max(rough * rough, 0.03), tilt = 0.035;                        // strands have scales, tilted 2 degrees
    float3 c = max(colour, 1e-4);

    float sa = sin(-2 * tilt), ca = cos(-2 * tilt);
    float shift = 2 * sa * (ca * ch * sqrt(1 - sv * sv) + sa * sv);
    float3 sum = Bell(b * 1.414 * max(ch, 0.1), sl + sv - shift) * 0.25 * ch * HairFresnel(sqrt(saturate(0.5 + 0.5 * vl))) * 2 * facing;

    float a = 1 / (1.19 / cd + 0.36 * cd), h = ch * (1 + a * (0.6 - 0.8 * cp));
    float f = HairFresnel(cd * sqrt(saturate(1 - h * h)));
    sum += Bell(b * 0.5, sl + sv - tilt) * exp(-3.65 * cp - 3.98) * (1 - f) * (1 - f) * pow(c, 0.5 * sqrt(saturate(1 - h * a * h * a)) / cd);

    f = HairFresnel(cd * 0.5);
    sum += Bell(b * 2, sl + sv - 4 * tilt) * exp(17 * cp - 16.78) * (1 - f) * (1 - f) * f * pow(c, 0.8 / cd);
    // Seen against the light a single strand can flash far brighter than any white surface. One of ours stands for a small
    // bundle of real ones, which shade each other: without a ceiling every loose hair at the rim turns into a white line.
    return min(sum * sqrt(1 - sl * sl), 0.15);
}

// What of the player's hair a ray from the camera meets: one of our strands, or between them the sheet of the game's
// hair model they grow on (our copy of it), as a dull underlayer. The game's own hair is not in the picture (HairDraws.cs).
static const uint StrandSegments = 16;   // StrandGrowth.Segments

// How much light gets through the hair along a ray. A strand doesn't stop light: it takes some, more of the blue than of
// the red, and sends the rest on roughly forwards. So the deeper into the hair, the dimmer and the warmer.
float3 ThroughHair(float3 origin, float3 dir, uint most, float len = 30)
{
    if ((Flags & FlagStrands) == 0) return 1;
    float3 to = HairBall.xyz - origin;
    float ahead = dot(to, dir);
    float outside = dot(to, to) - HairBall.w * HairBall.w;
    if (outside > 0 && (ahead < 0 || outside > ahead * ahead)) return 1;          // the ray misses the ball
    RayDesc r;
    r.Origin = origin; r.Direction = dir; r.TMin = 0.0005; r.TMax = min(len, 30);
    RayQuery<RAY_FLAG_FORCE_NON_OPAQUE> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, MaskStrands, r);
    uint met = 0, last = 0;
    while (q.Proceed())
    {
        last = q.CandidatePrimitiveIndex();
        if (++met >= most) { q.Abort(); break; }
    }
    if (met == 0) return 1;
    float4 info = StrandSegs[last / 2], c;
    if (!CharacterTexture(asuint(info.z), info.xy, c)) c = 0.1;
    return pow(max(c.rgb, 0.003), 0.1 * met);
}

// Light arriving somewhere: solid things block it, our strands let part of it through.
float3 LightReaches(float3 origin, float3 dir, float len, uint mask)
{
    if ((Flags & FlagStrands) == 0) return Visible(origin, dir, len, mask) ? 1 : 0;
    SkipHairSheets = true;
    bool open = Visible(origin, dir, len, mask);
    SkipHairSheets = false;
    return open ? ThroughHair(origin, dir, 10, len) : 0;
}
float3 SunReaches(float3 origin, float3 dir, uint mask) { return LightReaches(origin, dir, MaxDistance, mask); }

struct HairHit { float T; float3 Along; float3 Colour; float3 Last; bool Strand; };

bool FindHair(float3 dir, float reach, out HairHit h)
{
    h = (HairHit)0;
    RayDesc r;
    r.Origin = InvView3.xyz; r.Direction = dir; r.TMin = 0.02; r.TMax = reach;
    RayQuery<RAY_FLAG_FORCE_OPAQUE> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, MaskStrands, r);
    q.Proceed();
    float4 c;
    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        uint s = q.CommittedPrimitiveIndex() / 2, v = s * 4;
        float3 p0 = (StrandVerts[v] + StrandVerts[v + 1]) * 0.5, p1 = (StrandVerts[v + 2] + StrandVerts[v + 3]) * 0.5;
        h.T = q.CommittedRayT();
        float3 along = p1 - p0;
        float f = saturate(dot(InvView3.xyz + dir * h.T - p0, along) / max(dot(along, along), 1e-12));
        h.Last = lerp(LastStrandVerts[v] + LastStrandVerts[v + 1], LastStrandVerts[v + 2] + LastStrandVerts[v + 3], f) * 0.5;
        // The direction turns smoothly from one segment to the next; each strand also leans a little its own way.
        uint k = s % StrandSegments;
        float3 before = k > 0 ? p1 - (StrandVerts[v - 4] + StrandVerts[v - 3]) * 0.5 : along;
        float3 after = k < StrandSegments - 1 ? (StrandVerts[v + 6] + StrandVerts[v + 7]) * 0.5 - p0 : along;
        uint own = Hash(s / StrandSegments + 17);
        float3 lean = float3(own & 255, (own >> 8) & 255, (own >> 16) & 255) / 127.5 - 1;
        h.Along = normalize(lerp(normalize(before + 1e-9), normalize(after + 1e-9), f) + lean * 0.06);
        float4 info = StrandSegs[s];
        if (!CharacterTexture(asuint(info.z), info.xy, c)) c = float4(CharacterColour(asuint(info.z)), 1);
        h.Colour = saturate(c.rgb * info.w);                   // w: this strand's shade
        h.Strand = true;
        return true;
    }
    RayQuery<RAY_FLAG_FORCE_NON_OPAQUE> sheet;
    sheet.TraceRayInline(World, RAY_FLAG_NONE, MaskCharacter, r);
    while (sheet.Proceed())
    {
        if (sheet.CandidateType() != CANDIDATE_NON_OPAQUE_TRIANGLE || !CharacterIsHair(sheet.CandidateGeometryIndex())) continue;
        TriangleRef t;
        t.FirstGeom = CharacterFlag; t.GeomIndex = sheet.CandidateGeometryIndex(); t.Primitive = sheet.CandidatePrimitiveIndex(); t.Bary = sheet.CandidateTriangleBarycentrics();
        // The sheets stay where the game puts them while our strands swing, so only the part that doesn't move serves as
        // underlayer: around the skull, the ears, a tail. Further down there are only strands.
        if (!CharacterIsFur(t.GeomIndex) && Head.w > 0)
        {
            float3 off = InvView3.xyz + dir * sheet.CandidateTriangleRayT() - Head.xyz;
            float high = dot(off, HeadUp.xyz), far = length(off);
            float fade = frac(dot(t.Bary, float2(12.9898, 78.233)) * 43.758 + t.Primitive * 0.618);
            if (far > Head.w * (high > 0 ? 0.32 : 0.115 + 0.03 * fade)) continue;
        }
        if (PassesAlpha(t)) sheet.CommitNonOpaqueTriangleHit();
    }
    if (sheet.CommittedStatus() != COMMITTED_TRIANGLE_HIT) return false;
    TriangleRef tr;
    COMMITTED_REF(sheet, tr)
    uint at = CharacterFirstIndex(tr.GeomIndex) + tr.Primitive * 3;
    uint i0 = CharIndices[at], i1 = CharIndices[at + 1], i2 = CharIndices[at + 2];
    float3 b = float3(1 - tr.Bary.x - tr.Bary.y, tr.Bary);
    float2 along = CharCorners[at].zw * b.x + CharCorners[at + 1].zw * b.y + CharCorners[at + 2].zw * b.z;
    h.T = sheet.CommittedRayT();
    h.Along = along.x * (CharPositions[i1] - CharPositions[i0]) + along.y * (CharPositions[i2] - CharPositions[i0]);
    h.Last = LastCharPositions[i0] * b.x + LastCharPositions[i1] * b.y + LastCharPositions[i2] * b.z;
    if (!CharacterTexture(tr.GeomIndex, FetchTriangle(tr).Uv, c)) c = float4(CharacterColour(tr.GeomIndex), 1);
    h.Colour = saturate(c.rgb);
    return true;
}

// How much shine a surface has overall, seen from this angle (fit from Ray Tracing Gems ch. 32, as NVIDIA's
// Ray Reconstruction guide asks for).
float3 ShineAlbedo(float3 f0, float alpha, float nv)
{
    float4 X = float4(1, nv, nv * nv, nv * nv * nv), Y = float4(1, alpha, alpha * alpha, alpha * alpha * alpha);
    float2x2 M1 = float2x2(0.99044, -1.28514, 1.29678, -0.755907);
    float3x3 M2 = float3x3(1, 2.92338, 59.4188, 20.3225, -27.0302, 222.592, 121.563, 626.13, 316.627);
    float2x2 M3 = float2x2(0.0365463, 3.32707, 9.0632, -9.04756);
    float3x3 M4 = float3x3(1, 3.59685, -1.36772, 9.04401, -16.3174, 9.22949, 5.56589, 19.7886, -20.2123);
    float bias = dot(mul(M1, X.xy), Y.xy) / dot(mul(M2, X.xyw), Y.xyw);
    float scale = dot(mul(M3, X.xy), Y.xy) / dot(mul(M4, X.xzw), Y.xyw);
    return f0 * max(scale, 0) + max(bias * saturate(f0.g * 50), 0);
}

// ---------------------------------------------------------------- our water (renderer-plan.md, milestone 6)

// How much of the sunlight the clouds around here take away: see CloudsTake.
void MeasureClouds()
{
    if (CloudMap.w <= 0) return;
    float through = 0;
    [unroll] for (int cy = 0; cy < 3; cy++)
    [unroll] for (int cx = 0; cx < 3; cx++)
        through += CloudMapTex.SampleLevel(LinearSamp, (InvView3.xz - CloudMap.xy) / CloudMap.z + 0.5 + float2(cx - 1, cy - 1) * 0.12, 0);
    CloudsTake = 1 - through / 9;
}

// The nearest water surface along a ray (water surfaces are see-through for every other ray).
static float2 WaterFlow = 0;      // of the water FindWater found last: metres per second towards x and z
bool FindWater(float3 from, float3 dir, float reach, out float t, out float3 ng, out float fetch)
{
    t = 0; ng = float3(0, 1, 0); fetch = 0;
    RayDesc r;
    r.Origin = from; r.Direction = dir; r.TMin = 0.001; r.TMax = reach;
    RayQuery<RAY_FLAG_CULL_OPAQUE> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, MaskWorld, r);
    while (q.Proceed())
    {
        TriangleRef c;
        c.FirstGeom = q.CandidateInstanceContributionToHitGroupIndex(); c.GeomIndex = q.CandidateGeometryIndex();
        c.Primitive = q.CandidatePrimitiveIndex(); c.Bary = q.CandidateTriangleBarycentrics();
        if (IsWaterMaterial(FetchTriangle(c).Material)) q.CommitNonOpaqueTriangleHit();
    }
    if (q.CommittedStatus() != COMMITTED_TRIANGLE_HIT) return false;
    t = q.CommittedRayT();
    TriangleRef tr;
    COMMITTED_REF(q, tr)
    TriangleData td = FetchTriangle(tr);
    fetch = Materials[td.Material].Fetch;
    ng = normalize(mul((float3x3)q.CommittedObjectToWorld3x4(), td.NormalObject) + 1e-9);
    if (dot(ng, dir) > 0) ng = -ng;
    WaterFlow = mul((float3x3)q.CommittedObjectToWorld3x4(), float3(td.Uv2.x, 0, td.Uv2.y)).xz;
    return true;
}

// Shores. One wave after the other rolls in, breaks, runs up the beach fast and slides back slowly.
struct Shore
{
    float Phase;        // of the wave at the beach now: 0 = it arrives, 0.35 = it is highest, 1 = the next arrives
    float Level;        // how high the water stands there now, metres above its resting height
    float Reach;        // the highest it gets
    float Force;        // of this wave, 0.5 to 1
    float Open;         // 0 = pond, 1 = sea
};

Shore ShoreAt(float2 x, float fetch)
{
    Shore o;
    o.Open = smoothstep(100, 3000, fetch);
    o.Reach = lerp(0.012, 0.1, o.Open);
    // Neighbouring stretches of beach are nearly in step: one long, slightly bent line.
    float turn = WaterInfo.x / lerp(3, 7.5, o.Open) + WaveNoise(x / 45) * 1.2 + WaveNoise(x / 11) * 0.12;
    o.Phase = frac(turn);
    o.Force = 0.5 + 0.5 * (Hash((uint)(int)floor(turn)) & 0xFF) / 255.0;
    float up = o.Phase < 0.35 ? sin(o.Phase / 0.35 * Pi * 0.5) : 1 - smoothstep(0.35, 1, o.Phase);
    float level = lerp(-0.6, 1, up);
    o.Level = o.Reach * level * (level > 0 ? o.Force : 1);
    // Tongues of water: each wave runs up in its own ragged line.
    float2 own = x + floor(turn) * float2(7.3, 3.1);
    o.Level += o.Reach * up * ((WaveNoise(own / 2.7) - 0.5) * 0.9 + (WaveNoise(own / 0.8) - 0.5) * 0.35);
    return o;
}

// How much foam covers a spot whose ground lies at this height (metres, from the resting water; negative = under it).
float ShoreFoam(Shore o, float2 x, float ground)
{
    float ragged = 0.75 + 0.5 * WaveNoise(x / 0.9);
    float under = (o.Level - ground) / o.Reach;                               // 0 = the water's edge
    float edge = under < 0 ? 0 : exp(-under * under * 14) * 0.95;             // the foam line at the edge
    float lace = under < 0 ? 0 : 0.65 * exp(-under * 0.6) * smoothstep(0.1, 0.35, o.Phase) * (1 - 0.5 * o.Phase);   // left behind
    // The breaker on its way in: from about half a metre of water to the beach.
    float out_ = -ground / lerp(0.06, 0.45, o.Open) + (WaveNoise(x / 6) - 0.5) * 0.12, behind = out_ - (1 - o.Phase);
    float breaker = 0.85 * smoothstep(0, 0.03, behind) * exp(-max(behind, 0) * 8) * smoothstep(1.1, 0.5, out_) * o.Force;
    return saturate(max(max(edge, lace), breaker) * ragged * lerp(0.4, 1, o.Open));
}

// Bubbles: distance to the nearest of scattered points, 0 in their middle.
float Cells(float2 x)
{
    float2 c = floor(x);
    float best = 1;
    [unroll] for (int j = -1; j <= 1; j++)
    [unroll] for (int i = -1; i <= 1; i++)
    {
        float2 g = c + float2(i, j);
        uint2 u = (uint2)(int2)g;
        uint r = Hash(u.x * 73856093u ^ u.y * 19349663u);
        float2 d = g + float2(r & 0xFFFF, r >> 16) / 65535.0 - x;
        best = min(best, dot(d, d));
    }
    return sqrt(best);
}

// Rain on water: each drop sends out a few rings that fade within half a second. Returns their slope. rain: 0 to 1.
float2 RainRings(float2 x, float rain)
{
    float2 sum = 0;
    [loop] for (int layer = 0; layer < 5; layer++)
    {
        float cell = 0.30 + 0.07 * layer;
        float2 q = x / cell + layer * float2(3.7, 8.1), c = floor(q);
        uint2 u = (uint2)(int2)c;
        uint where = Hash(u.x * 73856093u ^ u.y * 19349663u ^ (layer * 83492791u));
        float beat = WaterInfo.x / 0.65 + (where & 0xFFFF) / 65535.0, age = frac(beat);
        uint r = Hash(where + (uint)floor(beat) * 2654435761u);
        if ((r & 0xFF) / 255.0 > 0.25 + 0.75 * rain) continue;
        float2 spot = 0.4 + 0.2 * float2((r >> 8) & 0xFF, (r >> 16) & 0xFF) / 255.0;       // rings stay in their cell
        float2 d = (q - c - spot) * cell;
        float away = max(length(d), 1e-4), front = age * cell * 0.4;
        float from = (away - front) / 0.018;
        float fade = (1 - age) * (1 - age) * smoothstep(0, 0.08, age);
        sum += d / away * (0.55 * fade * cos(from * 2.6) * exp(-from * from * 0.8));
    }
    return sum;
}

// Foam: how white the water is here (0 to 1) if amount (0 to 1) of it is covered. Lace: thick where bubbles meet.
float FoamAt(float2 x, float amount, float across)
{
    float2 bent = x + 0.12 * float2(WaveNoise(x * 3 + WaterInfo.x * 0.3), WaveNoise(x.yx * 3 - WaterInfo.x * 0.25));
    float lace = saturate(Cells(bent * 4) * 0.65 + Cells(bent * 11 + 3.7) * 0.45);
    lace = saturate((lace - 0.2) / 0.55);                    // every amount from 0 to 1 shows some foam
    float sharp = 0.12 + saturate(across * 6);               // far away: its average, not its bubbles
    return smoothstep(1 - amount - sharp, 1 - amount + sharp, lerp(lace, 0.5, saturate(across * 12))) * saturate(amount * 4);
}

// One water pixel, written whole. tw: distance to the surface; bottom: to what the game drew behind it (1e6 = the sky).
void WriteWater(uint2 id, float3 viewDir, float tw, float3 ng, float fetch, float bottom, inout uint seed)
{
    MeasureClouds();
    float3 p = InvView3.xyz + viewDir * tw, V = -viewDir;
    float facing = max(dot(ng, V), 0.02);

    // What this pixel covers on the water: long and narrow at a low angle.
    float across = tw * 2 / (P22 * Height);
    float2 pixel = float2(across / max(facing, 0.03), across);
    float2 viewFlat = normalize(viewDir.xz + 1e-5);
    float gust = Gusts(p.xz);
    float2 flow = (Flags & FlagTestFlow) != 0 ? float2(0.4, 0.9) * 2 : WaterFlow;
    float speed = length(flow), age = frac(WaterInfo.x / 2.6);
    WaveOwn = lerp(1, 0.15, saturate((speed - 0.05) / 0.1));

    // The point of the moving surface that is seen here: higher water hides what lies behind it.
    float2 lean = viewDir.xz / min(viewDir.y, -0.12);
    float2 x = p.xz;
    [unroll] for (int i = 0; i < 2; i++)
    {
        WaveSum big = Waves(x, fetch, gust, viewFlat, pixel, 20);
        x = p.xz + lean * big.Height - big.Shift;
    }
    WaveSum w;
    if (speed < 0.05) w = Waves(x, fetch, gust, viewFlat, pixel, WaveCount);
    else
    {
        // A river carries its waves along. They ride with it for a few seconds, then fade into a fresh set, else bends would
        // stretch them without end. The faster, the rougher; not the wind but the bed makes these.
        float rough = 1 + min(speed, 2.5) * 0.9;
        float share = abs(age * 2 - 1);
        float2 other = float2(31.7, -17.9);
        w = Waves(x - flow * 2.6 * (age - 0.5), fetch, gust * rough, viewFlat, pixel, WaveCount);
        WaveSum v = Waves(x + other - flow * 2.6 * (frac(age + 0.5) - 0.5), fetch, gust * rough, viewFlat, pixel, WaveCount);
        float a = 1 - share, b = share, even = 1 / sqrt(a * a + b * b);
        w.Slope = (w.Slope * a + v.Slope * b) * even;
        w.Height = (w.Height * a + v.Height * b) * even;
        w.Spread = w.Spread * a + v.Spread * b;
        w.Squeeze = (w.Squeeze * a + v.Squeeze * b) * even;
        // Long ripples lie along the stream.
        float2 d = flow / speed, q = float2(dot(p.xz, d), d.x * p.z - d.y * p.x);
        float seen = saturate(1.5 - pixel.y / 0.1) * saturate(speed);
        float s0 = WaveNoise(float2((q.x - speed * WaterInfo.x) * 0.5, q.y * 2.6)), s1 = WaveNoise(float2((q.x - speed * WaterInfo.x) * 0.5, q.y * 2.6 + 0.2));
        w.Slope += float2(-d.y, d.x) * (s1 - s0) * 0.9 * seen;
    }

    // Rain: rings nearby, further off only their roughness. Not under roofs and bridges.
    if (AirInfo.z > 0.02 && Visible(p + ng * 0.05, normalize(float3(-WaterInfo.y * 0.03, 1, -WaterInfo.z * 0.03)), 60, MaskSolid))
    {
        float seen = saturate(1.6 - max(pixel.x, pixel.y) / 0.02);
        if (seen > 0) w.Slope += RainRings(p.xz, AirInfo.z) * seen;
        w.Spread += float3(1, 1, 0) * 0.006 * AirInfo.z * (1 - seen);
    }

    // The waves too small for this pixel: one of their slopes at random each frame, as likely as it is on real water.
    float g1 = sqrt(-2 * log(max(Rand(seed), 1e-6))), g2 = 2 * Pi * Rand(seed);
    float l11 = sqrt(max(w.Spread.x, 1e-7)), l21 = w.Spread.z / l11, l22 = sqrt(max(w.Spread.y - l21 * l21, 1e-7));
    float2 small = float2(l11 * cos(g2), l21 * cos(g2) + l22 * sin(g2)) * g1;
    float3 up = ng * max(1 - w.Squeeze, 0.3);
    float3 mean = normalize(up + float3(-w.Slope.x, 0, -w.Slope.y));
    float3 n = normalize(up + float3(-w.Slope.x - small.x, 0, -w.Slope.y - small.y));
    if (dot(n, V) < 0.02) n = normalize(n + V * (0.03 - dot(n, V)));
    float scatter = w.Spread.x + w.Spread.y;
    float fresnel = 0.02 + 0.98 * pow(1 - saturate(dot(mean, V)), 5) / (1 + 8 * scatter);     // the average, not this frame's: less grain

    // Reflection.
    float3 origin = p + ng * 0.03;
    float3 l = reflect(viewDir, n);
    if (dot(l, ng) < 0.01) l = normalize(l + (0.02 - 2 * min(dot(l, ng), 0)) * ng);
    float far;
    float3 reflected = TraceRadiance(origin, l, MaskSolid, seed, far, true);

    // The sun: its glitter, worked out for all slopes at once (Cox and Munk), and its light inside the water.
    float3 s = SunSample(seed);
    float3 sun = SunIrradiance() * CloudShade(p);
    if (dot(ng, s) <= 0 || !Visible(origin, s, MaxDistance, MaskSolid)) sun = 0;
    float3 h = normalize(SunDir + V);
    float3 glint = 0;
    if (h.y > 0.1)
    {
        float2 off = -h.xz / h.y + w.Slope;
        float3 c = w.Spread + float3(1, 1, 0) * 0.8 * (1 - SunCosAngle);        // + the size of the sun or moon itself
        float det = max(c.x * c.y - c.z * c.z, 1e-10);
        float chance = exp(-0.5 * (off.x * off.x * c.y - 2 * off.x * off.y * c.z + off.y * off.y * c.x) / det) / (2 * Pi * sqrt(det));
        glint = min(sun * F_Schlick(0.02, saturate(dot(V, h))) * chance / (4 * max(facing, 0.08) * h.y * h.y * h.y * h.y), 60);
    }

    // Under the surface. Open sea: clear and blue; lakes and rivers: greener, less clear.
    float sea = smoothstep(1750, 5535, fetch);
    float3 takes = lerp(float3(0.55, 0.23, 0.30), float3(0.40, 0.09, 0.055), sea);
    float3 sends = lerp(float3(0.0040, 0.0088, 0.0066), float3(0.0025, 0.014, 0.024), sea);
    float3 below = 0, through = 0;
    FirstAlbedo = 0;
    if ((bottom - tw) * facing < 40)
    {
        WaterTop = p.y; WaterFetch = fetch; WaterTakes = takes; WaterCarry = speed < 0.05 ? 0 : flow;
        float reach;
        float3 into = refract(viewDir, dot(mean, V) > 0.02 ? mean : n, 0.75);
        // Where it is shallow, start a little above the surface: our copy of the ground may be a few centimetres off, and a
        // ray that starts under it sees nothing but deep water.
        float back = (bottom - tw) * facing < 0.4 ? 0.15 : 0;
        below = TraceRadiance(p - into * back - ng * 0.01 * (back == 0), into, MaskSolid, seed, reach, false);
        reach = max(reach - back, 0);
        through = exp(-takes * reach);
        WaterTop = 1e9; WaterCarry = 0;
    }
    WaveOwn = 1;
    float3 albedo = FirstAlbedo;
    float3 lit = sun * saturate(SunDir.y) + Pi * Sky(float3(0, 1, 0));
    float3 deep = sends * lit * clamp(1 + w.Height * 1.5, 0.7, 2.5);         // light shines through the crests
    float3 under = below * through + deep * (1 - through);
    // The ground straight below.
    Shore shore = ShoreAt(p.xz, fetch);
    float deepHere = 3;
    if (tw < 250)
    {
        RayDesc r;
        r.Origin = p; r.Direction = float3(0, -1, 0); r.TMin = 0; r.TMax = deepHere;
        RayQuery<RAY_FLAG_NONE> q;
        q.TraceRayInline(World, RAY_FLAG_NONE, MaskWorld, r);
        TRACE_WITH_CUTOUTS(q)
        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT) deepHere = q.CommittedRayT();
    }
    float3 colour = reflected * fresnel + glint + under * (1 - fresnel);

    // Foam. A post, a rock, a wall or someone wading? A few short looks around, just under the surface.
    float wide = lerp(0.3, 0.8, shore.Open), nearest = wide;
    if (tw < 80 && deepHere > 0.15)
    {
        float turn = Rand(seed);
        [loop] for (int k = 0; k < 5; k++)
        {
            float2 d; sincos(2 * Pi * (k + turn) / 5, d.y, d.x);
            RayDesc r;
            r.Origin = p - float3(0, 0.07, 0); r.Direction = float3(d.x, 0, d.y); r.TMin = 0; r.TMax = nearest;
            RayQuery<RAY_FLAG_NONE> q;
            q.TraceRayInline(World, RAY_FLAG_NONE, MaskSolid, r);
            TRACE_WITH_CUTOUTS(q)
            if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT) nearest = q.CommittedRayT();
        }
    }
    float close = 1 - nearest / wide;
    float amount = lerp(0.35, 0.75, shore.Open) * close * close * (0.5 + 0.8 * WaveNoise(p.xz / 0.7 - WaterInfo.x * 0.1));
    amount = max(amount, deepHere < 3 ? ShoreFoam(shore, p.xz, -deepHere) : 0);
    amount = max(amount, 0.7 * smoothstep(0.6, 1.1, w.Squeeze) * smoothstep(1000, 4000, fetch));   // breaking crests at sea
    // White water where a stream drops fast, drawn out along it.
    if (speed > 1.1)
    {
        float2 d = flow / speed, q = float2(dot(p.xz, d) - speed * WaterInfo.x, d.x * p.z - d.y * p.x);
        amount = max(amount, 0.6 * smoothstep(1.2, 2.8, speed) * smoothstep(0.42, 0.78, WaveNoise(q * float2(0.35, 1.5)) * 0.65 + WaveNoise(q * float2(1.1, 4)) * 0.35));
    }
    float foam = ng.y > 0.8 ? FoamAt(x - flow * 2.6 * (age - 0.5), saturate(amount), pixel.x) : 0;
    if (ng.y > 0.8 && speed >= 0.05)
        foam = lerp(foam, FoamAt(x + 17.3 - flow * 2.6 * (frac(age + 0.5) - 0.5), saturate(amount), pixel.x), abs(age * 2 - 1));
    if (foam > 0.01)
    {
        float unused, lampLen;
        float3 lampDir, lampLight;
        float3 light = sun * saturate(dot(mean, s)) / Pi + TraceRadiance(origin, CosineSample(ng, Rand(seed), Rand(seed)), MaskSolid, seed, unused, false);
        if (PickLamp(origin, ng, 1, seed, lampDir, lampLen, lampLight) && Visible(origin, lampDir, lampLen, MaskSolid))
            light += lampLight * saturate(dot(ng, lampDir));
        colour = lerp(colour, 0.75 * light, foam * 0.9);
    }
    if (any(isnan(colour)) || any(isinf(colour))) colour = 0;

    // Guides for the clean-up: the surface without the random part, and how much it scatters.
    float rough = clamp(pow(scatter, 0.25), 0.05, 0.7), typical = fresnel;
    ColourOut[id] = float4(colour, 1);
    rough = lerp(rough, 0.8, foam);
    typical *= 1 - foam * 0.9;
    AlbedoOut[id] = float4(lerp(max((albedo * through + sends * Pi * (1 - through)) * (1 - typical), 0.01), 0.75, foam * 0.9), 1);
    ShineAlbedoOut[id] = float4(typical.xxx, 1);
    NormalRoughOut[id] = float4(mean, rough);
    float depth = Near / max(-tw * dot(viewDir, InvView2.xyz), 1e-3);
    DepthOut[id] = depth;
    HitDistanceOut[id] = far;
    // For the game and our haze: the surface is here, not at the bottom (or the sky). A little behind it, so that the game's
    // splashes on the water stay in front.
    HairDepthOut[id] = Near / max(-(tw * 1.003 + 0.15) * dot(viewDir, InvView2.xyz), 1e-3);
    // Where this bit of wave was a frame ago: the main waves run with the wind, as fast as their length lets them.
    float4 here = float4(p, 1), before = here;
    float U = max(length(WaterInfo.yz), 0.5);
    float peakHz = max(3.5 * 9.81 / U * pow(9.81 * max(fetch, 5) / (U * U), -0.33), 0.13 * 9.81 / U);
    before.xz -= WaterInfo.yz / U * (0.75 * 9.81 / (2 * Pi * peakHz)) * WaterInfo.w + flow * WaterInfo.w;
    float lw = dot(before, LastW);
    if (lw > 0.01)
    {
        float2 then = float2(dot(before, LastX), dot(before, LastY)) / lw;
        float3 v = float3(dot(here, ViewX), dot(here, ViewY), dot(here, ViewZ));
        float2 now = float2(v.x * P11, v.y * P22) / -v.z;
        MotionOut[id] = (then - now) * float2(0.5, -0.5);
    }
    uint was;
    Probe.InterlockedAdd(144, 1, was);
}

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (all(id == 0)) Probe.Store(148, asuint(CloudShade(InvView3.xyz)));   // for the game's lens flare
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    uint seed = Hash(id.x + Hash(id.y + Hash(Frame)));   // a new grain every frame (a repeated one looks like real detail)
    float signedDist = GameDistance[id];
    float4 g0 = GBuffer0[id], mat = Material[id];
    float3 a = Albedo[id].rgb;
    float3 smoothRaw = SmoothNormals[id].rgb;
    bool glows = false;
    float3 glow = 0;

    // Hair edges, fur and leaf edges lie over the solid surface and are partly see-through. Each frame the pixel is
    // one or the other at random, as often as the strand is solid; over the frames that becomes a soft edge.
    float solid = 0;
    bool hair = false;
    float hairDist = HairDistance[id];
    bool edgeHere = abs(signedDist) < 1e5 && hairDist < 1e5 && hairDist <= abs(signedDist) * 1.001 + 0.01;
    // The player's own hair: our strands, wherever they are in front of what the game drew.
    bool strandHit = false, sheetHit = false;
    float3 strandT = 0, hairColour = 0;
    HairOverSkyOut[id] = 0;
    HairDepthOut[id] = 0;
    if ((Flags & FlagStrands) != 0 && all((float2)id >= HairRect.xy) && all((float2)id <= HairRect.zw))
    {
        bool overSky = abs(signedDist) > 1e5;
        float reach = overSky ? 1000 : abs(signedDist) + 0.003;
        // A hat: strands lie a little higher than the sheets they grow on and would come through it.
        uint on = (uint)(g0.a * 255 + 0.5);
        float3 spot0 = InvView3.xyz + ViewDirection(id) * abs(signedDist) - Head.xyz;
        if (!overSky && signedDist < 0 && on != TypeSkin && on != TypeEye && on != TypeHair && Head.w > 0 &&
            length(spot0) < 0.17 * Head.w && dot(spot0, HeadUp.xyz) > -0.02 * Head.w) reach -= 0.011;
        // How much of the pixel is hair: the same spots every frame, so it doesn't flicker.
        uint spots = overSky ? 8 : 4, covered = 0;
        HairHit h, one;
        bool any = false;
        float nearest = 1e6;
        uint pick = Hash(Frame + id.x * 7 + id.y * 13) % spots;
        for (uint k = 0; k < spots; k++)
        {
            float2 spot = frac(float2(0.5, 0.5) + k * float2(0.7548777, 0.5698403)) - 0.5;
            if (!FindHair(ViewDirection((float2)id + spot), reach, one)) continue;
            covered++;
            nearest = min(nearest, one.T);
            if (!any || k <= pick) h = one;
            any = true;
            if (overSky ? covered == 4 && k == 3 : covered * 2 >= spots) { covered = spots; break; }     // full, or enough
        }
        // The look itself: a random spot each frame (NVIDIA's clean-up averages them). In front of the sky there is nothing
        // of ours to show between the hairs, so any hair found will do; how much shows is mixed later (HairOverSky).
        if (!overSky) any = FindHair(ViewDirection((float2)id + float2(Rand(seed), Rand(seed)) - 0.5), reach, h);
        uint was;
        Probe.InterlockedAdd(92, any ? 1 : 0, was);
        if (covered * 2 >= spots)
        {
            float d = Near / max(-nearest * dot(ViewDirection(id), InvView2.xyz), 1e-3);
            HairDepthOut[id] = overSky ? -d : d;
        }
        if (overSky) HairOverSkyOut[id] = covered / (float)spots;
        if (any)
        {
            Probe.InterlockedAdd(96, h.Strand ? 1 : 0, was);
            strandHit = true;
            sheetHit = !h.Strand;
            strandT = h.Along;
            hairColour = h.Colour;
            // Light that wandered from strand to strand comes out again too: hair is brighter than one strand.
            a = sqrt(saturate(h.Colour + 0.25 * sqrt(h.Colour)));
            mat = float4(0, 0.5, 0, 0);
            g0 = float4(0.5, 0.5, 1, TypeHair / 255.0);
            smoothRaw = g0.rgb;
            signedDist = -h.T;
            hair = true; solid = 1; edgeHere = false;
            float4 last = float4(h.Last, 1), here = float4(InvView3.xyz + ViewDirection(id) * h.T, 1);
            float w = dot(last, LastW);
            if (w > 0.01)
            {
                float2 then = float2(dot(last, LastX), dot(last, LastY)) / w;
                float3 v = float3(dot(here, ViewX), dot(here, ViewY), dot(here, ViewZ));
                float2 now = float2(v.x * P11, v.y * P22) / -v.z;
                MotionOut[id] = (then - now) * float2(0.5, -0.5);
            }
        }
    }
    bool edgeOverSky = abs(signedDist) > 1e5 && hairDist < 1e5 && !hair;
    if (edgeHere || edgeOverSky)
    {
        // The game blends this layer over middle grey (127, alpha 1): alpha - 1 is how solid it is, and the grey has to
        // come out again (it drew white outlines around every lock).
        solid = saturate((Hair2[id].a * 255 - 1) / 254);
        // In front of the sky there is nothing of ours behind it: draw it whole, and mix by how solid it is after the sky.
        if (edgeOverSky ? solid > 0.02 : Rand(seed) < solid)
        {
            // (This layer's alpha channels hold its transparency, not a material type.)
            float3 grey = 127.0 / 255 * (1 - solid);
            g0 = float4(saturate((Hair0[id].rgb - grey) / solid), 0); smoothRaw = g0.rgb;
            mat = float4(Hair1[id].rgb, 0); a = saturate((Hair2[id].rgb - grey) / solid);
            uint kind = (uint)(mat.r * 255 + 0.5);              // the game's material type; leaves and the like are no hair
            bool person = kind >= 32 && kind < 64;
            signedDist = person ? -hairDist : hairDist;
            if (!person) g0.a = 128.0 / 255;
            hair = person;
            if (edgeOverSky)
            {
                HairOverSkyOut[id] = solid;
                if (solid > 0.5) HairDepthOut[id] = -Near / max(-hairDist * dot(ViewDirection(id), InvView2.xyz), 1e-3);
            }
        }
    }
    float dist = abs(signedDist);
    uint type = hair ? TypeHair : (uint)(g0.a * 255 + 0.5);
    bool skin = type == TypeSkin, eye = type == TypeEye;

    // Our water in front of what the game drew here? What floats on it (lily pads) lies a hair below its surface.
    if ((Flags & FlagWater) != 0 && !strandHit && View <= 1)
    {
        float waterT, fetch;
        float3 waterNg, look = ViewDirection(id);
        bool found = FindWater(InvView3.xyz, look, min(dist, MaxDistance), waterT, waterNg, fetch);
        // It gives way where the water has run back for the moment (and to lily pads, on lakes).
        float edge = 0.01;
        if (found) { Shore shore = ShoreAt((InvView3.xyz + look * waterT).xz, fetch); edge = max(lerp(0.04, 0.005, shore.Open), -shore.Level); }
        if (found && (dist - waterT) * dot(waterNg, -look) > edge)
        {
            WriteWater(id, look, waterT, waterNg, fetch, dist, seed);
            return;
        }
    }

    if (dist > 1e5)   // the sky: drawn later by VolumetricEffect
    {
        ColourOut[id] = 0; AlbedoOut[id] = 0; ShineAlbedoOut[id] = 0; NormalRoughOut[id] = float4(0, 0, 1, 1);
        DepthOut[id] = 0; HitDistanceOut[id] = 0;
        return;
    }

    float3 viewDir = ViewDirection(id);
    float3 pos = InvView3.xyz + viewDir * dist, V = -viewDir;

    float3 n = normalize(g0.rgb * 2 - 1 + 1e-5);
    float3 ng = normalize(smoothRaw * 2 - 1 + 1e-5);
    if (type >= 128 && SmoothNormals[id].a > 0.004)          // glowing scenery keeps its glow where the smooth normal was
    {
        glows = true;
        glow = Shining(smoothRaw * smoothRaw);
        ng = n;
    }
    if (eye) ng = n;                                         // the game stores no smooth normal for eyes
    if (dot(ng, V) < -0.15) n = -n;                          // a surface seen from behind (cloth lining, hair): the game
    if (dot(ng, V) < 0) ng = -ng;                            // stores the direction of its front
    if (dot(n, V) < 0.01) n = normalize(n + V * (0.011 - dot(n, V)));        // bumps facing away from us
    if (strandHit)                                           // a strand is round: the side that faces us
    {
        strandT = normalize(strandT + 1e-9);
        n = normalize(V - strandT * dot(V, strandT) + 1e-6);
        ng = n;
    }

    a *= a;
    float rough = clamp(mat.g, 0.03, 1);
    // Beside water: the wave that runs up the beach, its foam, and the wet ground it leaves.
    if ((Flags & FlagWater) != 0 && type >= 128 && type != 224 && dist < 250)
    {
        float waterT, fetch;
        float3 waterNg;
        if (FindWater(pos + float3(0, 0.5, 0), float3(0, -1, 0), 0.8, waterT, waterNg, fetch) && waterNg.y > 0.8)
        {
            float above = waterT - 0.5;
            Shore shore = ShoreAt(pos.xz, fetch);
            float dry = shore.Reach * (1.5 + 0.5 * WaveNoise(pos.xz * 0.8)) + 0.01;
            float wet = 1 - smoothstep(shore.Reach * 0.5, dry, above);
            a = lerp(a, pow(a, 1.15) * 0.72, wet);
            rough = lerp(rough, min(rough, 0.35), wet);
            float film = smoothstep(0, shore.Reach * 0.12, shore.Level - above);       // water standing on it right now
            rough = lerp(rough, 0.07, film);
            n = normalize(lerp(n, ng, max(wet * 0.4, film * 0.95)));
            float foam = FoamAt(pos.xz, ShoreFoam(shore, pos.xz, above), dist * 2 / (P22 * Height) / max(dot(ng, V), 0.05)) * 0.9;
            a = lerp(a, 0.75, foam);
            rough = lerp(rough, 0.8, foam);
        }
    }
    // Rain: what it reaches gets dark and shiny, flat ground collects puddles. Scenery only; the ray up keeps roofs dry below.
    if (AirInfo.w > 0.01 && type >= 128 && type != 224 && dist < 400)
    {
        float ragged = WaveNoise(pos.xz * 1.9) - 0.5;
        float3 upwards = normalize(float3(ragged * 0.12 - WaterInfo.y * 0.02, 1, (WaveNoise(pos.zx * 1.7 + 9) - 0.5) * 0.12 - WaterInfo.z * 0.02));
        if (Visible(pos + ng * (0.04 + dist * 0.001), upwards, 80, MaskWorld))
        {
            float wet = AirInfo.w * smoothstep(-0.35, 0.45, ng.y + ragged * 0.3);
            a = lerp(a, pow(a, 1.12) * 0.66, wet * (1 - mat.b));
            rough = lerp(rough, min(rough, lerp(0.42, 0.24, ng.y > 0 ? ng.y : 0)), wet);
            // Puddles: where the ground is flat, in patches that grow the longer it rains.
            float patch = WaveNoise(pos.xz / 2.3 + 40) * 0.6 + WaveNoise(pos.xz / 0.7 + 11) * 0.28 + WaveNoise(pos.xz / 0.21) * 0.12;
            float puddle = smoothstep(0.985, 0.998, ng.y) * smoothstep(0.80 - 0.34 * AirInfo.w, 0.90 - 0.34 * AirInfo.w, patch);
            rough = lerp(rough, 0.05, puddle);
            n = normalize(lerp(n, ng, max(wet * 0.35, puddle * 0.97)));
            float size = dist * 2 / (P22 * Height) / max(dot(ng, V), 0.05), seen = saturate(1.6 - size / 0.02);
            if (seen > 0 && AirInfo.z > 0.02 && ng.y > 0.8)
            {
                float2 ring = RainRings(pos.xz, AirInfo.z) * seen * lerp(0.25 * wet, 0.8, puddle);
                n = normalize(n - float3(ring.x, 0, ring.y));
            }
            if (dot(n, V) < 0.01) n = normalize(n + V * (0.011 - dot(n, V)));
        }
    }
    bool strands = type == TypeHair;
    float tint = (skin || strands || eye) ? 0 : mat.b;                        // on skin and hair it means something else
    float3 f0 = lerp(0.04, a, tint);
    if (skin) f0 = 0.028;                                                    // measured skin
    if (strands) f0 = 0.046;
    if (eye) { f0 = 0.025; rough = 0.08; }                                   // the wet, smooth layer over the eye
    float a2 = max(rough * rough * rough * rough, 1e-5);
    float nv = saturate(dot(n, V)) + 1e-4;

    // A character's rays start on our posed copy of it, which differs slightly from the game's: from the nearest surface
    // of the same kind (hair on hair, skin on skin), so they neither start inside it nor skip what lies close above.
    bool character = signedDist < 0;
    uint mask = MaskSolid;
    float3 start = pos;
    uint copyWhose = 0, copyMesh = 0, copyPrimitive = 0;
    float2 copyBary = 0;
    float3 onCopy = 0, copyNormal = 0, strand = 0;           // the same spot on our copy (copyNormal 0 = none)
    if (character && !strandHit)
    {
        RayDesc r;
        r.Origin = InvView3.xyz; r.Direction = viewDir; r.TMin = max(dist - 0.1, 0.01); r.TMax = dist + 0.1;
        RayQuery<RAY_FLAG_FORCE_NON_OPAQUE> q;
        q.TraceRayInline(World, RAY_FLAG_NONE, MaskCharacter | MaskCrowd, r);
        float best = 1;
        TriangleRef tr = (TriangleRef)0;
        while (q.Proceed())
        {
            if (q.CandidateType() != CANDIDATE_NON_OPAQUE_TRIANGLE) continue;
            float off = abs(q.CandidateTriangleRayT() - dist);
            uint whose = q.CandidateInstanceContributionToHitGroupIndex();
            if (off >= best || (IsCrowd(whose) ? CrowdIsHair((whose & 0x1FFFFF) + q.CandidateGeometryIndex()) : CharacterIsHair(q.CandidateGeometryIndex())) != strands) continue;
            tr.FirstGeom = whose;
            best = off;
            onCopy = InvView3.xyz + viewDir * q.CandidateTriangleRayT();
            tr.GeomIndex = q.CandidateGeometryIndex(); tr.Primitive = q.CandidatePrimitiveIndex(); tr.Bary = q.CandidateTriangleBarycentrics();
        }
        if (best < 1)
        {
            start = onCopy;
            copyWhose = tr.FirstGeom; copyMesh = tr.GeomIndex; copyPrimitive = tr.Primitive; copyBary = tr.Bary;
            bool other = IsCrowd(tr.FirstGeom);
            uint at0 = 0;
            float3 c0, e1, e2;
            if (other)
            {
                float2 unusedUv;
                CrowdCorners(tr, c0, e1, e2, unusedUv);
            }
            else
            {
                at0 = CharacterFirstIndex(tr.GeomIndex) + tr.Primitive * 3;
                c0 = CharPositions[CharIndices[at0]]; e1 = CharPositions[CharIndices[at0 + 1]]; e2 = CharPositions[CharIndices[at0 + 2]];
            }
            e1 -= c0; e2 -= c0;
            copyNormal = normalize(cross(e1, e2) + 1e-12);
            if (dot(copyNormal, V) < 0) copyNormal = -copyNormal;
            if (!other)
            {
                float2 along = CharCorners[at0].zw * (1 - tr.Bary.x - tr.Bary.y) + CharCorners[at0 + 1].zw * tr.Bary.x + CharCorners[at0 + 2].zw * tr.Bary.y;
                strand = along.x * e1 + along.y * e2;
            }
            // Our copy is posed from the skeleton a moment apart from the drawn body: walking, it can be centimetres off.
            // Starting on it then starts rays inside the body (black eyes, mouth, chest). Trust it only when it lines up.
            uint was;
            uint numbers = other ? 100 : 80;                                  // the player's and everyone else's apart
            Probe.InterlockedAdd(numbers, 1, was);
            Probe.InterlockedAdd(numbers + 4, (uint)(min(best, 0.1) * 100000), was);   // 0.01 mm
            if (best > 0.015) { copyNormal = 0; start = pos; Probe.InterlockedAdd(numbers + 8, 1, was); }
            // Learn each piece's average colour, for rays that hit it where the screen doesn't show it (CharResolve.hlsl;
            // real textures come with milestone 3).
            uint piece = tr.GeomIndex;
            if ((id.x % 4) == 0 && (id.y % 4) == 0 && piece < 256 && !other)
            {
                uint3 v = (uint3)(saturate(a) * 255 + 0.5);
                uint at = piece * 32, was;
                CharColours.InterlockedAdd(at, v.r, was);
                CharColours.InterlockedAdd(at + 4, v.g, was);
                CharColours.InterlockedAdd(at + 8, v.b, was);
                CharColours.InterlockedAdd(at + 12, 1, was);
            }
        }
    }
    bool matched = dot(copyNormal, copyNormal) > 0.5;
    float3 origin = matched ? start + ng * 0.01 : start - viewDir * (dist * 0.004) + ng * (0.03 + dist * 0.001 + (character ? 0.04 : 0));
    if (strandHit) { origin = pos - viewDir * (sheetHit ? 0.001 : 0.0002); strand = strandT; }
    if (strands)
    {
        // Along the surface; straight down where the copy has no strand here.
        strand -= n * dot(n, strand);
        if (dot(strand, strand) < 1e-4) strand = float3(0, -1, 0) + n * n.y;
        strand = normalize(strand + float3(1e-5, 0, 0));
    }
    float cloud = CloudShade(pos);
    MeasureClouds();

    float3 diffuse = 0, shine = 0;
    float hitSum = 0, hitCount = 0;
    uint paths = clamp(Paths, 1, 16);
    if (strandHit) paths = (paths + 1) / 2;                  // its light is counted, not guessed: little grain
    float dull = smoothstep(0.45, 0.65, rough);              // how sure it is that no reflection can be made out
    [loop] for (uint k = 0; k < paths; k++)
    {
        // The sun (or moon): on the surface, and its highlight.
        float3 s = SunSample(seed);
        float nl = dot(n, s);
        float3 E = SunIrradiance() * cloud;
        // Skin: the light that leaves here went in nearby. Everything else: in the same spot.
        float3 inPos = pos, inN = n, inNg = ng, weight = 1;
        if (skin) weight = SkinEntry(inPos, inN, inNg, V, seed);
        float3 inOrigin = origin + (inPos - pos);

        if (strands)
        {
            float ts = dot(strand, s);
            if (strandHit)
            {
                float3 light = E * SunReaches(origin, s, mask);
                diffuse += light * sqrt(saturate(1 - ts * ts)) * (0.5 + 0.25 * nl) / Pi;
                if (!sheetHit) shine += min(light * HairShine(strand, s, V, hairColour, rough * 0.6, 1), 64);
            }
            // The game's hair ribbons (other players). Lit from behind: start on the sun's side of the lock, so light can
            // come through its edge.
            else if (Visible(nl > 0.1 ? origin : start + s * 0.08, s, MaxDistance, mask))
            {
                diffuse += E * saturate((nl + 0.35) / (1.35 * 1.35)) / Pi;
                shine += min(E * HairShine(strand, s, V, a, rough * 0.6, saturate(nl)), 64);
            }
        }
        else if (skin)
        {
            float inNl = dot(inN, s);
            if (inNl > 0 && dot(inNg, s) > -0.05) diffuse += weight * E * SunReaches(inOrigin, s, mask) * inNl / Pi;
            if (nl < 0 && matched && dot(copyNormal, s) < 0)
            {
                // Sun on the other side: how thick is the body here, straight through (ears, nostrils, fingers)? Measured
                // towards the sun instead, every rim would look paper-thin (it drew a red line along arms).
                RayDesc r;
                r.Origin = onCopy - copyNormal * 0.0005; r.Direction = -copyNormal; r.TMin = 0; r.TMax = 0.012;
                RayQuery<RAY_FLAG_FORCE_OPAQUE> q;
                q.TraceRayInline(World, RAY_FLAG_NONE, IsCrowd(copyWhose) ? MaskCrowd : MaskCharacter, r);
                q.Proceed();
                if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT &&
                    !(IsCrowd(copyWhose) ? CrowdIsHair((q.CommittedInstanceContributionToHitGroupIndex() & 0x1FFFFF) + q.CommittedGeometryIndex()) : CharacterIsHair(q.CommittedGeometryIndex())) &&
                    Visible(r.Origin - copyNormal * (q.CommittedRayT() + 0.005) + s * 0.005, s, MaxDistance, mask))
                    diffuse += E * ThroughSkin(q.CommittedRayT()) * -nl / Pi;
            }
        }
        if (!strands && nl > 0 && dot(ng, s) > -0.05)
        {
            E *= SunReaches(origin, s, mask);
            if (!skin) diffuse += E * nl / Pi;
            float3 h = normalize(s + V);
            shine += min(E * D_GGX(saturate(dot(n, h)), a2) * Vis_Smith(nl, nv, a2) * nl * F_Schlick(f0, saturate(dot(V, h))), 64);
        }

        // Lamps: one for all of them.
        float3 lampDir, lampLight;
        float lampLen;
        if (PickLamp(skin ? inPos : pos, skin ? inN : n, strands ? 0 : 1, seed, lampDir, lampLen, lampLight))
        {
            float3 from = skin ? inOrigin : origin;
            float lampNl = dot(skin ? inN : n, lampDir);
            if (strands || (lampNl > 0 && dot(skin ? inNg : ng, lampDir) > -0.05))
                lampLight *= LightReaches(from, lampDir, lampLen, mask);
            else lampLight = 0;
            if (strands)
            {
                float tl = dot(strand, lampDir);
                diffuse += lampLight * sqrt(saturate(1 - tl * tl)) * (0.5 + 0.25 * lampNl);
                if (!sheetHit) shine += min(lampLight * Pi * HairShine(strand, lampDir, V, strandHit ? hairColour : a, rough * 0.6, strandHit ? 1 : saturate(lampNl)), 32);
            }
            else
            {
                diffuse += weight * lampLight * saturate(lampNl);
                float sl = dot(n, lampDir);
                if (sl > 0)
                {
                    float3 h = normalize(lampDir + V);
                    float soft = max(a2, 4e-4);                       // the lamp is a ball of 7 cm, not a point
                    shine += min(lampLight * Pi * D_GGX(saturate(dot(n, h)), soft) * Vis_Smith(sl, nv, soft) * sl * F_Schlick(f0, saturate(dot(V, h))), 32);
                }
            }
        }

        // Sky and everything lit around it.
        float unused;
        float3 d = CosineSample(inN, Rand(seed), Rand(seed));
        if (dot(d, inNg) < 0.01) d = normalize(d - 1.02 * dot(d, inNg) * inNg);
        SkipHairSheets = strandHit;
        float3 around = TraceRadiance(inOrigin, d, mask, seed, unused, false);
        SkipHairSheets = false;
        diffuse += weight * around * (strandHit ? sqrt(ThroughHair(origin, d, 6)) : 1);   // from all around, light also finds ways past

        // Reflections. A dull surface mixes light from everywhere: what the path above found will do.
        if (!strands && !character && Rand(seed) < dull)
        {
            shine += around * ShineAlbedo(f0, rough * rough, nv);
            hitSum += unused; hitCount += 1;
            continue;
        }
        // Else: one direction picked by the roughness.
        // A strand is round: reflect off a random spot across the side we see, so reflections stretch across the strands.
        float3 nr = n;
        float nvr = nv;
        if (strands)
        {
            float across = Rand(seed) * 1.9 - 0.95;
            float3 facing = normalize(V - strand * dot(strand, V) + n * 1e-3);
            nr = normalize(facing * sqrt(1 - across * across) + cross(strand, facing) * across);
            nvr = saturate(dot(nr, V)) + 1e-4;
        }
        float3 hv = SampleGGX(nr, a2, Rand(seed), Rand(seed));
        float3 l = reflect(-V, hv);
        float nl2 = dot(nr, l), nh = saturate(dot(nr, hv)), vh = saturate(dot(V, hv));
        if (!sheetHit && nl2 > 0 && dot(l, ng) > 0)
        {
            float far;
            SkipHairSheets = strandHit;
            float3 arriving = TraceRadiance(origin, l, mask, seed, far, true);
            SkipHairSheets = false;
            if (strandHit) arriving *= sqrt(ThroughHair(origin, l, 6));
            shine += min(F_Schlick(f0, vh) * Vis_Smith(nl2, nvr, a2) * 4 * nl2 * vh / max(nh, 1e-4), 8) * arriving;
            hitSum += far; hitCount += 1;
        }
    }
    diffuse /= paths;
    shine /= paths;
    if ((Flags & FlagLightsOff) != 0) glow = 0;
    float3 colour = a * diffuse + shine + glow;
    if (View == 7 && matched)
    {
        TriangleRef on; on.FirstGeom = copyWhose; on.GeomIndex = copyMesh; on.Primitive = copyPrimitive; on.Bary = copyBary;
        float4 c;
        if (IsCrowd(copyWhose)) a = CrowdColour((copyWhose & 0x1FFFFF) + copyMesh, FetchTriangle(on).Uv).rgb;
        else a = CharacterTexture(copyMesh, FetchTriangle(on).Uv, c) ? c.rgb : float3(1, 0, 1);
    }
    if (any(isnan(colour)) || any(isinf(colour))) colour = 0;
    else if (all((id & 7) == 0))                             // how bright things around are (CoreRenderer.neon)
    {
        uint had;
        Probe.InterlockedAdd(212, 1, had);
        Probe.InterlockedAdd(216, (uint)(min(Luma(a * diffuse), 2) * 1000), had);
    }

    if (View >= 8)
    {
        // Scenery as our copy has it: 8 = colour, 9 = direction with bumps, 10 = our copy alone (where the game shows something else too). Numbers: how far from the game's own.
        colour = float3(1, 0, 1);
        RayDesc r;
        r.Origin = InvView3.xyz; r.Direction = viewDir; r.TMin = 0.05; r.TMax = View == 10 ? MaxDistance : dist * 1.02 + 0.1;
        RayQuery<RAY_FLAG_NONE> q;
        q.TraceRayInline(World, RAY_FLAG_NONE, MaskWorld, r);
        TRACE_WITH_CUTOUTS(q)
        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT && (View == 10 || (type >= 128 && abs(q.CommittedRayT() - dist) < 0.02 * dist + 0.1)))
        {
            TriangleRef tr;
            COMMITTED_REF(q, tr)
            TriangleData td = FetchTriangle(tr);
            float3 flat;
            float3x3 toWorld = (float3x3)q.CommittedObjectToWorld3x4();
            float3 smooth = ShadingNormal(td, toWorld, viewDir, flat);
            Surface s = SceneryAt(td, toWorld, smooth);
            td.AlongU = -td.AlongU;
            float3 other = SceneryAt(td, toWorld, smooth).Normal;
            colour = View == 9 ? s.Normal * 0.5 + 0.5 : s.Colour;
            float3 game = normalize(GBuffer0[id].rgb * 2 - 1 + 1e-5), old = pow(SampleMaterial(td.Material, td.Uv / max(Materials[max(td.Material, 0)].ColourScale.xy, 1e-3)).rgb, 2.2) * Materials[max(td.Material, 0)].Diffuse;
            uint was;
            if (View != 10)
            {
            Probe.InterlockedAdd(112, 1, was);
            Probe.InterlockedAdd(116, (uint)(dot(abs(sqrt(s.Colour) - Albedo[id].rgb), 1.0 / 3) * 1000), was);
            Probe.InterlockedAdd(120, (uint)(dot(abs(sqrt(old) - Albedo[id].rgb), 1.0 / 3) * 1000), was);
            Probe.InterlockedAdd(124, (uint)(acos(clamp(dot(smooth, game), -1, 1)) * 573), was);
            Probe.InterlockedAdd(128, (uint)(acos(clamp(dot(s.Normal, game), -1, 1)) * 573), was);
            Probe.InterlockedAdd(132, (uint)(acos(clamp(dot(other, game), -1, 1)) * 573), was);
            Probe.InterlockedAdd(136, (uint)(abs(s.Rough - Material[id].g) * 1000), was);
            Probe.InterlockedAdd(140, (uint)(abs(s.Tint - Material[id].b) * 1000), was);
            }
        }
    }
    if (View == 11)
    {
        // What stands between two spots on the ground and the lamp that should light them most?
        uint spot = all(id == uint2(Width * 0.5, Height * 0.85)) ? 172 : all(id == uint2(Width * 0.25, Height * 0.62)) ? 192 : 0;
        int3 cellAt = (int3)floor((pos - LampGrid.xyz) / 4);
        if (spot != 0 && LampGrid.w != 0 && all(cellAt >= 0) && all(cellAt < int3(48, 16, 48)))
        {
            uint cell = LampCells[(cellAt.z * 16 + cellAt.y) * 48 + cellAt.x];
            float most = 0, len = 0;
            float3 way = 0;
            for (uint i = 0; i < (cell & 255); i++)
            {
                Lamp l = Lamps[LampList[(cell >> 8) + i]];
                float3 to = LampFrom(l, pos) - pos;
                float d2 = max(dot(to, to), 1e-4);
                to *= rsqrt(d2);
                float w = Luma(LampAt(l, to, d2)) * saturate(dot(ng, to));
                if (w > most) { most = w; len = sqrt(d2); way = to; }
            }
            Probe.Store(spot, asuint(len));
            float from = 0.05;
            for (uint k = 0; k < 4 && most > 0; k++)
            {
                RayDesc r;
                r.Origin = pos + ng * 0.03; r.Direction = way; r.TMin = from; r.TMax = len;
                RayQuery<RAY_FLAG_NONE> q;
                q.TraceRayInline(World, RAY_FLAG_NONE, MaskWorld, r);
                TRACE_WITH_CUTOUTS(q)
                if (q.CommittedStatus() != COMMITTED_TRIANGLE_HIT) break;
                from = q.CommittedRayT() + 0.01;
                Probe.Store(spot + 4 + k * 4, (q.CommittedInstanceContributionToHitGroupIndex() + q.CommittedGeometryIndex() + 1) | (uint)min(q.CommittedRayT() * 10, 1023) << 22);
            }
        }
        // What our copy knows of glow, where the game shows some (its own number, per object, next to it).
        colour = 0;
        RayDesc r;
        r.Origin = InvView3.xyz; r.Direction = viewDir; r.TMin = 0.05; r.TMax = dist * 1.02 + 0.1;
        RayQuery<RAY_FLAG_NONE> q;
        q.TraceRayInline(World, RAY_FLAG_NONE, MaskWorld, r);
        TRACE_WITH_CUTOUTS(q)
        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
        {
            TriangleRef tr;
            COMMITTED_REF(q, tr)
            TriangleData td = FetchTriangle(tr);
            if (td.Material >= 0) colour = GlowAt(td.Material, td.Uv);
        }
        if (glows)
        {
            uint was;
            Probe.InterlockedAdd(156, 1, was);
            Probe.InterlockedAdd(160, Luma(colour) > 0.002 ? 1 : 0, was);
            Probe.InterlockedAdd(164, (uint)(Luma(smoothRaw * smoothRaw) * 100), was);
            Probe.InterlockedAdd(168, (uint)(min(Luma(colour), 100) * 100), was);
        }
    }
    if (View == 2 || View == 7) colour = a;                  // 7: the character in the colours of our copy (pink = none)
    if (View == 3) colour = n * 0.5 + 0.5;
    if (View == 4) colour = solid;
    if (View == 5) colour = diffuse;                          // all light, without the surface colours
    if (View == 6) colour = strands ? abs(strand) * 0.2 : 0;        // which way the hair runs (green = up and down)
    ColourOut[id] = float4(colour, 1);
    AlbedoOut[id] = float4(glows ? saturate(a + glow) : a, 1);       // the pattern of a sign, so that the clean-up keeps it sharp
    ShineAlbedoOut[id] = float4(ShineAlbedo(f0, rough * rough, nv), 1);
    NormalRoughOut[id] = float4(n, rough);
    DepthOut[id] = Near / max(-dist * dot(viewDir, InvView2.xyz), 1e-3);            // as the game: reversed, endless far
    HitDistanceOut[id] = hitCount > 0 ? hitSum / hitCount : 0;

    // Numbers for the CPU: the brightest solid pixel (the black test) and the middle of the screen.
    uint old;
    Probe.InterlockedMax(0, asuint(max(colour.r, max(colour.g, colour.b))), old);
    if (all(id == uint2(Width * 0.5, Height * 0.5)))
    {
        Probe.Store4(16, asuint(float4(colour, dist)));
        Probe.Store4(32, asuint(float4(diffuse, rough)));
        Probe.Store4(48, asuint(float4(SunIrradiance(), (float)type)));
        Probe.Store4(64, asuint(float4(Sky(float3(0, 1, 0)), solid)));
    }
}
