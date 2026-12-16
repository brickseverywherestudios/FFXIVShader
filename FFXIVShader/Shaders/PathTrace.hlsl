// Path tracer, Phase 1: the reference picture (cs_6_5, entry "main"). Layout: Render/Effects/PathTracerEffect.cs.
//
// For every pixel the game drew, the visible surface comes from the game's G-buffer (exact: position, bumpy
// normal, colour, roughness, metal). From there we follow light paths through our 3D copy of the world:
//  - Sun (or moon): aimed at directly, a random point on its disk, with a shadow ray (soft shadows).
//  - Sky: the sky map (our sky seen through our clouds) wherever a path escapes.
//  - Bounces: each hit surface is lit by the sun, one of the game's lamps (shadowed) and its own glow, and the
//    path carries on in a random direction (several bounces; long paths are cut at random, unbiased).
//  - Shine: a second path from the visible surface in a direction picked by its roughness (GGX), plus the sun's
//    highlight aimed at directly.
// Lamps lighting the VISIBLE surface: the game's own light times our lamp visibility (GI pass), added by the
// relight; here only their highlights (FlagSurfaceLamps). Glowing pixels keep the game's light unchanged.
//
// Outputs, accumulated over frames; while the camera moves each pixel follows its surface to where it was last
// frame (re-projection) and keeps a shorter history (Phase 3):
//  DiffuseOut: light arriving at the surface, as the radiance a white surface would send back (what the game's
//              LightDiffuse holds before it is multiplied by the surface colour).
//  SpecularOut: the shine leaving the surface towards the camera (what LightSpecular holds).

#define RS "CBV(b0), SRV(t0), " \
           "DescriptorTable(SRV(t1, numDescriptors=4), SRV(t16, numDescriptors=5), UAV(u0, numDescriptors=6)), " \
           "SRV(t5), SRV(t6), SRV(t7), SRV(t8), SRV(t9), SRV(t10), SRV(t11), SRV(t13), SRV(t14), SRV(t15), UAV(u11), UAV(u12), " \
           "StaticSampler(s0, filter=FILTER_MIN_MAG_MIP_LINEAR, addressU=TEXTURE_ADDRESS_WRAP, addressV=TEXTURE_ADDRESS_CLAMP, addressW=TEXTURE_ADDRESS_CLAMP)"

#include "RtCommon.hlsli"

cbuffer Params : register(b0)
{
    float P11; float P22; float Width; float Height;
    float4 InvView0; float4 InvView1; float4 InvView2; float4 InvView3;   // view -> world (row-vector)
    float4 ViewX; float4 ViewY; float4 ViewZ;                             // world -> view
    float3 SunDir; float SunCosAngle;                                     // towards the sun/moon; cos of its radius
    uint Frame; uint Bounces; uint LightCount; uint Flags;
    float HistoryWeight; float Samples; float LocalLightStrength; float EmissiveStrength;
    float MaxDistance; float FireflyClamp; uint DebugView; float ShineStrength;
    uint2 ProbePixel; uint2 ProbePad;
    float4 CloudMap;   // the cloud shadow map: centre x, z, size, strength (0 = off)
    float4 PrevViewX; float4 PrevViewY; float4 PrevViewZ;   // world -> view, the frame the history was written
    float3 PrevCamPos; uint HistoryValid;
    float MaxHistory; uint Moving; uint OccluderCount; float StillFrames;   // frames at most; 1 = moving; cylinders
    float3 GameShadowDir; float GameShadowPad;   // towards the game's shadow light (it casts character shadows along this)
    float4 Occluders[48];   // other characters (not in our 3D copy) as upright cylinders: feet xyz, height
};

static const uint FlagCharacter = 8;   // the character is in the scene
static const uint FlagSelfShadow = 16; // the character shadows itself
static const uint FlagSurfaceLamps = 32; // the game's lamps on the visible surface are ours too (else the game's)

struct GpuLight { float3 Position; float Range; float3 Color; float FalloffPower; };

Texture2D<float> GameDistance : register(t1);   // camera distance; sky = 1e6; negative = character
Texture2D<float4> SmoothNormals : register(t2); // gBuffers[4]: without normal map (to leave surfaces cleanly)
Texture2D<float4> GBuffer0 : register(t3);      // rgb = normal with normal map, a = material type / 255
Texture2D<float4> Albedo : register(t4);        // gBuffers[2]: sqrt(surface colour)
Texture2D<float4> Material : register(t16);     // gBuffers[1]: g = roughness, b = metal
Texture2D<float4> SkyMap : register(t17);       // 128x64 longitude x latitude, +Y up
Texture2D<float4> SunLight : register(t18);     // 1x1: irradiance of the sun/moon (above the clouds)
Texture2D<float> CloudMapTex : register(t19);   // how much sun the clouds let through, seen from above
Texture2D<float4> GameMask : register(t20);     // the game's own sun-shadow mask this frame (.r, 1 = lit)
SamplerState LinearSamp : register(s0);
StructuredBuffer<GpuLight> Lights : register(t11);

// History, ping-pong: even frames write A and read B, odd frames the reverse. Diffuse a = the camera distance when
// written (to tell the same surface), specular a = how many frames the average holds.
RWTexture2D<float4> AccDiffuseA : register(u0);
RWTexture2D<float4> AccSpecularA : register(u1);
RWTexture2D<float4> DiffuseOut : register(u2);
RWTexture2D<float4> SpecularOut : register(u3);
RWTexture2D<float4> AccDiffuseB : register(u4);
RWTexture2D<float4> AccSpecularB : register(u5);
RWByteAddressBuffer CharColours : register(u11);  // learned character colours (Shaders/CharResolve.hlsl)
RWByteAddressBuffer Probe : register(u12);        // diagnostics: the values at one pixel (ProbePixel), read back on the CPU

static const float Pi = 3.14159265;
// Ceiling for one sample of bounced light (sunlit ground is about 1-3; the sky 0.1-0.3): stops rare paths that
// find something very bright from becoming specks. Direct sunlight is not limited by it.
static const float IndirectClamp = 6;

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

float3 Sky(float3 d)
{
    float2 uv = float2(atan2(d.z, d.x) / (2 * Pi) + 0.5, acos(clamp(d.y, -1, 1)) / Pi);
    return SkyMap.SampleLevel(LinearSamp, uv, 0).rgb;
}

float3 SunIrradiance() { return SunLight[int2(0, 0)].rgb; }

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
    TRACE_WITH_CUTOUTS(q)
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

struct Hit { float3 Position; float3 Normal; float3 Albedo; float3 Emissive; };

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
    int charMesh = CharacterMesh(td.Material);
    if (charMesh >= 0) h.Albedo = CharacterColour(charMesh);
    else
    {
        float3 tex = SampleMaterial(td.Material, td.Uv).rgb;
        h.Albedo = pow(tex, 2.2);                       // textures are sRGB-encoded
        if (td.Material >= 0)
        {
            MaterialGpu m = Materials[td.Material];
            h.Albedo *= m.Diffuse;
            h.Emissive = m.Emissive * EmissiveStrength;
        }
    }
    int2 px; float camDist;
    if (Project(h.Position, px, camDist) && abs(abs(GameDistance[px]) - camDist) < 0.02 * camDist + 0.1)
    {
        float3 a = Albedo[px].rgb;
        h.Albedo = a * a;                               // the game's own colour (dyes, decals, blended terrain)
    }
    h.Albedo = min(h.Albedo, 0.95);                     // nothing reflects everything (keeps paths finite)
    return h;
}

bool LampVisible(float3 o, float3 d, float len, uint mask) { return Visible(o, d, len, mask); }

// One of the game's lamps at a surface, chosen by resampling (RIS): eight random candidates weighed by how much
// they would light this spot (unshadowed), one kept with that probability, then shadow-tested. Returns the light
// as the radiance a white surface sends back (the game's lamp units, like the relight's), and the direction to
// the lamp (for its highlight). Exact on average.
float3 LampSample(float3 p, float3 n, uint mask, inout uint seed, out float3 toLamp)
{
    toLamp = 0;
    if (LightCount == 0 || LocalLightStrength <= 0) return 0;
    const int Candidates = 8;
    float wSum = 0, chosenW = 0, chosenD = 0;
    float3 chosenC = 0;
    [loop] for (int k = 0; k < Candidates; k++)
    {
        GpuLight l = Lights[min((uint)(Rand(seed) * LightCount), LightCount - 1)];
        float3 d3 = l.Position - p;
        float d = length(d3);
        if (d >= l.Range) continue;
        float3 dir = d3 / max(d, 1e-3);
        float3 c = l.Color * pow(saturate(1 - d / l.Range), l.FalloffPower) * saturate(dot(n, dir));
        float w = dot(c, float3(0.2126, 0.7152, 0.0722));
        if (w <= 1e-6) continue;
        wSum += w;
        if (Rand(seed) * wSum < w) { chosenC = c; chosenW = w; toLamp = dir; chosenD = d; }
    }
    if (wSum <= 0) return 0;
    if (!LampVisible(p + n * 0.02, toLamp, max(chosenD - 0.15, 0.01), mask)) return 0;
    return chosenC / chosenW * (wSum / Candidates) * LightCount * LocalLightStrength;
}

float3 LampLight(float3 p, float3 n, uint mask, inout uint seed) { float3 unused; return LampSample(p, n, mask, seed, unused); }

// Is this spot near another character's feet? They are not in our 3D copy, so their shadows would be missing; the
// game draws them (soft but the right shape) into its own shadow mask, always close to their feet. There the
// game's mask is used for the sun (a little of the game's softer shadow of other things nearby comes along).
bool NearOtherCharacter(float3 p)
{
    [loop] for (uint i = 0; i < OccluderCount; i++)
    {
        float4 c = Occluders[i];
        float2 dxz = p.xz - c.xz;
        if (dot(dxz, dxz) < 4 && p.y > c.y - 1.0 && p.y < c.y + c.w) return true;
    }
    return false;
}

// Radiance arriving along a ray: the sky if it escapes, else what the surface it hits sends back, following
// the path for several bounces.
float3 TraceRadiance(float3 origin, float3 dir, uint mask, inout uint seed)
{
    float3 sum = 0, throughput = 1;
    [loop] for (uint bounce = 0; bounce < Bounces; bounce++)
    {
        RayDesc ray;
        ray.Origin = origin; ray.Direction = dir; ray.TMin = 0.01; ray.TMax = MaxDistance;
        RayQuery<RAY_FLAG_NONE> q;
        q.TraceRayInline(World, RAY_FLAG_NONE, mask, ray);
        TRACE_WITH_CUTOUTS(q)
        if (q.CommittedStatus() != COMMITTED_TRIANGLE_HIT) { sum += throughput * Sky(dir); break; }

        Hit h = SurfaceAt(q, origin, dir);
        float3 p = h.Position + h.Normal * 0.02;
        sum += throughput * h.Emissive;

        // Direct light at the hit: sun and one lamp. Diffuse surface: radiance = colour / pi * irradiance.
        float3 direct = 0;
        float3 s = SunSample(seed);
        float ndl = dot(h.Normal, s);
        if (ndl > 0 && Visible(p, s, MaxDistance, MaskWorld | MaskCharacter)) direct += SunIrradiance() * CloudShade(p) * ndl / Pi;
        direct += LampLight(p, h.Normal, MaskWorld | MaskCharacter, seed);
        sum += throughput * h.Albedo * direct;

        // Carry on (cosine sampling: the colour is the whole weight).
        throughput *= h.Albedo;
        if (bounce >= 1)
        {
            float keep = saturate(max(throughput.r, max(throughput.g, throughput.b)) * 1.5);
            if (Rand(seed) >= keep) break;
            throughput /= max(keep, 1e-3);
        }
        origin = p;
        dir = CosineSample(h.Normal, Rand(seed), Rand(seed));
        mask = MaskWorld | MaskCharacter;
    }
    return sum;
}

// GGX (Trowbridge-Reitz) pieces. a2 = roughness^4 (alpha = roughness^2, as the game's own lighting).
float D_GGX(float nh, float a2) { float d = nh * nh * (a2 - 1) + 1; return a2 / (Pi * d * d); }
float Vis_Smith(float nl, float nv, float a2)   // G / (4 nl nv), height-correlated
{
    return 0.5 / (nl * sqrt(nv * nv * (1 - a2) + a2) + nv * sqrt(nl * nl * (1 - a2) + a2));
}
float3 F_Schlick(float3 f0, float vh) { return f0 + (1 - f0) * pow(1 - vh, 5); }

// A half vector from the GGX distribution (pdf = D * nh).
float3 SampleGGX(float3 n, float a2, float u1, float u2)
{
    float cosT = sqrt((1 - u1) / (1 + (a2 - 1) * u1)), sinT = sqrt(max(0, 1 - cosT * cosT)), phi = 2 * Pi * u2;
    float3 t, b; Basis(n, t, b);
    return normalize(t * (sinT * cos(phi)) + b * (sinT * sin(phi)) + n * cosT);
}

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    float signedDist = GameDistance[id];
    float dist = abs(signedDist);
    if (dist > 1e5)
    {
        if ((Frame & 1) == 0) { AccDiffuseA[id] = 0; AccSpecularA[id] = 0; } else { AccDiffuseB[id] = 0; AccSpecularB[id] = 0; }
        DiffuseOut[id] = 0; SpecularOut[id] = 0; return;
    }

    float2 uv = (id + 0.5) / float2(Width, Height);
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    float3 dv = normalize(float3(ndc.x / P11, ndc.y / P22, -1));
    float3 viewDir = normalize(dv.x * InvView0.xyz + dv.y * InvView1.xyz + dv.z * InvView2.xyz);
    float3 pos = InvView3.xyz + viewDir * dist;
    float4 g0 = GBuffer0[id];
    float3 n = normalize(g0.rgb * 2 - 1);                       // with bumps: shading
    float3 ng = normalize(SmoothNormals[id].rgb * 2 - 1);      // smooth: where rays start
    if (dot(ng, -viewDir) < 0) ng = -ng;
    if (dot(n, -viewDir) < 0) n = normalize(n - 1.01 * dot(n, -viewDir) * -viewDir);   // bumps facing away
    uint type = (uint)(g0.a * 255 + 0.5);
    float4 mat = Material[id];
    float rough = clamp(mat.g, 0.03, 1);
    // gBuffers[1].b tints the shine towards the surface colour (the game's F0 = lerp(0.04, colour, b)), except on
    // skin (33) and hair (35), where it means something else (findings.md).
    float metal = (type == 33 || type == 35) ? 0 : mat.b;
    float3 a = Albedo[id].rgb; a *= a;
    float3 f0 = lerp(0.04, a, metal);
    float a2 = max(rough * rough * rough * rough, 1e-5);
    float3 V = -viewDir;
    float nv = saturate(dot(n, V)) + 1e-4;

    // Rays from a character skip our (slightly different) copy of it, unless it should shadow itself: then they
    // start a little further out, so the small mismatch doesn't shadow the surface they start on.
    bool character = signedDist < 0;
    bool selfShadow = character && (Flags & FlagSelfShadow) != 0;
    uint mask = character && !selfShadow ? MaskWorld : (MaskWorld | MaskCharacter);
    // Start on the visible side, pulled towards the camera more with distance (as GI): far terrain in our copy
    // differs slightly from the game's.
    float3 origin = pos - viewDir * (dist * 0.004) + ng * (0.03 + dist * 0.001) + (selfShadow ? ng * 0.04 : 0);
    float cloud = CloudShade(pos);

    if (DebugView == 1) { float3 c = Sky(n); DiffuseOut[id] = float4(c, 1); SpecularOut[id] = 0; return; }
    if (DebugView == 7)
    {
        // Other characters' shadows: red where a ray along the game's shadow light passes one of their cylinders
        // (brightness = the game's mask there); grey elsewhere.
        bool hit = OccluderCount > 0 && !character && NearOtherCharacter(pos);
        float gm = GameMask[id].r;
        DiffuseOut[id] = float4(hit ? float3(1, 0.1, 0.1) * (0.1 + gm) : gm.xxx, 1); SpecularOut[id] = 0; return;
    }
    if (DebugView == 2) { DiffuseOut[id] = float4(SunIrradiance() * saturate(dot(n, SunDir)) / Pi, 1); SpecularOut[id] = 0; return; }

    uint seed = Hash(id.x * 1973 + id.y * 9277 + Frame * 26699);
    if (DebugView == 3 || DebugView == 4)
    {
        // 3: is the sun visible (white) or blocked (black); 4: does a random sky ray escape.
        float3 d = DebugView == 3 ? SunSample(seed) : CosineSample(n, Rand(seed), Rand(seed));
        float vis = Visible(origin, d, MaxDistance, mask) ? 1 : 0;
        bool evenD = (Frame & 1) == 0;
        float3 prev = (evenD ? AccDiffuseB[id] : AccDiffuseA[id]).rgb;
        float3 acc = lerp(prev, vis.xxx, HistoryWeight);
        if (evenD) AccDiffuseA[id] = float4(acc, 1); else AccDiffuseB[id] = float4(acc, 1);
        DiffuseOut[id] = float4(acc, 1); SpecularOut[id] = 0;
        return;
    }
    // History: where this surface was last frame (the same pixel while the camera is still). Things that move on
    // their own (your idle animation, NPCs) are caught by the distance check: there the average starts over;
    // characters keep a little (they breathe and sway all the time).
    bool even = (Frame & 1) == 0;
    float4 prevD = 0, prevS = 0;
    float count = 0;
    bool sameSurface = false;
    if (HistoryValid != 0)
    {
        float4 p1 = float4(pos, 1);
        float3 pv = float3(dot(p1, PrevViewX), dot(p1, PrevViewY), dot(p1, PrevViewZ));
        if (pv.z < -0.05)
        {
            float2 pn = float2(pv.x * P11 / -pv.z, pv.y * P22 / -pv.z);
            if (all(abs(pn) < 1))
            {
                int2 prev = min(int2(float2(pn.x * 0.5 + 0.5, 0.5 - pn.y * 0.5) * float2(Width, Height)), int2(Width - 1, Height - 1));
                prevD = even ? AccDiffuseB[prev] : AccDiffuseA[prev];
                prevS = even ? AccSpecularB[prev] : AccSpecularA[prev];
                float expected = length(pos - PrevCamPos);
                float tolerance = character ? 0.05 * expected + 0.05 : 0.01 * expected + 0.02;
                if (abs(prevD.a - expected) <= tolerance) { count = prevS.a; sameSurface = true; }
                else if (character) count = min(prevS.a, 3);
            }
        }
    }

    // Speed while moving (Phase 3): trace half the pixels each frame (a checkerboard that swaps every frame); the
    // other half keep their history this frame, and the denoiser evens it out.
    if (Moving != 0 && sameSurface && ((id.x + id.y + Frame) & 1) != 0)
    {
        if (even) { AccDiffuseA[id] = float4(prevD.rgb, dist); AccSpecularA[id] = float4(0, 0, 0, count); }
        else      { AccDiffuseB[id] = float4(prevD.rgb, dist); AccSpecularB[id] = float4(0, 0, 0, count); }
        DiffuseOut[id] = float4(prevD.rgb, count);
        SpecularOut[id] = 0;
        return;
    }
    // The shine is only used from a still camera (the relight takes it then): not traced while moving.
    bool shine = Moving == 0;

    int samples = clamp((int)Samples, 1, 8);
    float3 diffuse = 0, specular = 0, sunPart = 0;
    [loop] for (int k = 0; k < samples; k++)
    {
        // Sun: diffuse and its highlight, aimed at directly.
        float3 s = SunSample(seed);
        float nl = dot(n, s);
        if (nl > 0 && dot(ng, s) > -0.05 && Visible(origin, s, MaxDistance, mask))
        {
            float3 E = SunIrradiance() * cloud;
            if (OccluderCount > 0 && !character && NearOtherCharacter(pos)) E *= GameMask[id].r;
            diffuse += E * nl / Pi;
            sunPart += E * nl / Pi;
            if (shine)
            {
                float3 h = normalize(s + V);
                float spec = D_GGX(saturate(dot(n, h)), a2) * Vis_Smith(nl, nv, a2) * nl;
                specular += min(E * spec * F_Schlick(f0, saturate(dot(V, h))), FireflyClamp);
            }
        }

        // The game's lamps' highlights on this surface, shadowed (their diffuse light is the game's own, times our
        // lamp visibility, added by the relight).
        if (shine && (Flags & FlagSurfaceLamps) != 0)
        {
            float3 toLamp;
            float3 lamp = LampSample(origin, n, mask, seed, toLamp);
            float nlL = dot(n, toLamp);
            if (nlL > 0 && any(lamp > 0))
            {
                float3 hL = normalize(toLamp + V);
                float specL = D_GGX(saturate(dot(n, hL)), a2) * Vis_Smith(nlL, nv, a2) * Pi;   // lamp already has its N.L
                specular += min(lamp * specL * F_Schlick(f0, saturate(dot(V, hL))), FireflyClamp);
            }
        }

        // Sky and bounced light (cosine sampling: the average arriving radiance is the answer).
        float3 d = CosineSample(n, Rand(seed), Rand(seed));
        if (dot(d, ng) < 0.01) d = normalize(d - 1.02 * dot(d, ng) * ng);
        diffuse += min(TraceRadiance(origin, d, mask, seed), IndirectClamp);

        // Shine from everything else: one direction from the roughness.
        if (!shine) continue;
        float3 hv = SampleGGX(n, a2, Rand(seed), Rand(seed));
        float3 l = reflect(-V, hv);
        float nl2 = dot(n, l), nh = saturate(dot(n, hv)), vh = saturate(dot(V, hv));
        if (nl2 > 0 && dot(l, ng) > 0)
        {
            // weight = F * G * vh / (nh * nv), with G = Vis * 4 nl nv
            float3 w = F_Schlick(f0, vh) * Vis_Smith(nl2, nv, a2) * 4 * nl2 * vh / max(nh, 1e-4);
            specular += min(w * TraceRadiance(origin, l, mask, seed), IndirectClamp);
        }
    }
    if (DebugView == 5) diffuse = sunPart;
    if (DebugView == 6) diffuse -= sunPart;
    diffuse /= samples;   // NOT x (1 - metal): the game's lighting only uses that channel to tint the shine
    specular *= ShineStrength / samples;

    if (all(id == ProbePixel))
    {
        Probe.Store4(0, asuint(float4(SunIrradiance(), sunPart.x)));
        Probe.Store4(16, asuint(float4(diffuse, specular.x)));
        Probe.Store4(32, asuint(float4(n, dot(n, SunDir))));
        Probe.Store4(48, asuint(float4(ng, dist)));
        Probe.Store4(64, asuint(float4(SunDir, metal)));
        Probe.Store4(80, asuint(float4(Sky(float3(0, 1, 0)), (float)type)));
    }

    float maxHist = character ? min(MaxHistory, 64) : MaxHistory;
    count = min(count + 1, maxHist);
    float wgt = 1 / count;
    // The shine starts over whenever the camera stops (it isn't traced while moving): its average holds only the
    // frames since then.
    float wgtS = Moving != 0 ? 1 : max(wgt, 1.0 / max(StillFrames, 1));
    float3 accD = lerp(prevD.rgb, diffuse, wgt);
    float3 accS = lerp(prevS.rgb, specular, wgtS);
    if (even) { AccDiffuseA[id] = float4(accD, dist); AccSpecularA[id] = float4(accS, count); }
    else      { AccDiffuseB[id] = float4(accD, dist); AccSpecularB[id] = float4(accS, count); }
    DiffuseOut[id] = float4(accD, count);
    SpecularOut[id] = float4(accS, 1);
}
