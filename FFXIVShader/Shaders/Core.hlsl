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
           "DescriptorTable(SRV(t1, numDescriptors=4), SRV(t16, numDescriptors=8), UAV(u0, numDescriptors=6)), " \
           "SRV(t5), SRV(t6), SRV(t7), SRV(t8), SRV(t9), SRV(t10), SRV(t13), SRV(t14), SRV(t15), UAV(u11), UAV(u12), " \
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
};
static const uint FlagLightsOff = 1;   // the black test: every light of ours off, solid surfaces must be exactly black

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
RWByteAddressBuffer CharColours : register(u11);     // learned character colours (Shaders/CharResolve.hlsl)
RWByteAddressBuffer Probe : register(u12);           // numbers read back on the CPU: see the end of main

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
    float3 sky = SkyMap.SampleLevel(LinearSamp, uv, 0).rgb;
    // Clouds don't swallow the sunlight they block: about a third of it comes out underneath, evenly, as the grey
    // light of an overcast day. (The drawn clouds only know light scattered once, which leaves them far too dark.)
    if (d.y > 0) sky += Luma(SunLight[int2(0, 0)].rgb) * float3(0.97, 1, 1.05) * saturate(SunDir.y) * CloudsTake * 0.35 / Pi;
    return sky;
}

float3 SunIrradiance() { return (Flags & FlagLightsOff) != 0 ? 0 : SunLight[int2(0, 0)].rgb; }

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

// Ceiling for what one random path may bring back (sunlit ground is about 1-3 here, the sky 0.1-0.3).
static const float PathClamp = 10;

// Radiance arriving along a ray: the sky if it escapes, else what the surface it hits sends back, followed over several
// bounces. firstHit: how far the first surface was (the sky: MaxDistance).
float3 TraceRadiance(float3 origin, float3 dir, uint mask, inout uint seed, out float firstHit)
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
        if ((Flags & FlagLightsOff) == 0) sum += throughput * h.Emissive;

        // Sunlight on the surface that was hit. Diffuse surface: radiance = colour / pi * irradiance.
        float3 s = SunSample(seed);
        float ndl = dot(h.Normal, s);
        if (ndl > 0 && Visible(p, s, MaxDistance, MaskWorld | MaskCharacter))
            sum += throughput * h.Albedo * SunIrradiance() * CloudShade(p) * ndl / Pi;

        throughput *= h.Albedo;          // cosine sampling: the colour is the whole weight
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
    return min(sum, PathClamp);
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

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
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
    if (abs(signedDist) < 1e5 && hairDist < 1e5 && hairDist <= abs(signedDist) * 1.001 + 0.01)
    {
        solid = saturate(Hair2[id].a);
        if (Rand(seed) < solid)
        {
            // (This layer's alpha channels hold its transparency, not a material type.)
            g0 = float4(Hair0[id].rgb, 0); mat = float4(Hair1[id].rgb, 0); a = Hair2[id].rgb; smoothRaw = g0.rgb;
            signedDist = signedDist < 0 ? -hairDist : hairDist;
            hair = true;
        }
    }
    float dist = abs(signedDist);
    uint type = hair ? 35 : (uint)(g0.a * 255 + 0.5);

    if (dist > 1e5)   // the sky: drawn later by VolumetricEffect
    {
        ColourOut[id] = 0; AlbedoOut[id] = 0; ShineAlbedoOut[id] = 0; NormalRoughOut[id] = float4(0, 0, 1, 1);
        DepthOut[id] = 0; HitDistanceOut[id] = 0;
        return;
    }

    float2 uv = (id + 0.5) / float2(Width, Height);
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    float3 dv = normalize(float3(ndc.x / P11, ndc.y / P22, -1));
    float3 viewDir = normalize(dv.x * InvView0.xyz + dv.y * InvView1.xyz + dv.z * InvView2.xyz);
    float3 pos = InvView3.xyz + viewDir * dist, V = -viewDir;

    float3 n = normalize(g0.rgb * 2 - 1 + 1e-5);
    float3 ng = normalize(smoothRaw * 2 - 1 + 1e-5);
    if (type >= 128 && SmoothNormals[id].a > 0.004)          // glowing scenery keeps its glow where the smooth normal was
    {
        glows = true;
        glow = smoothRaw * smoothRaw * EmissiveStrength;
        ng = n;
    }
    if (dot(ng, V) < -0.15) n = -n;                          // a surface seen from behind (cloth lining, hair): the game
    if (dot(ng, V) < 0) ng = -ng;                            // stores the direction of its front
    if (dot(n, V) < 0.01) n = normalize(n + V * (0.011 - dot(n, V)));        // bumps facing away from us

    a *= a;
    float rough = clamp(mat.g, 0.03, 1);
    float tint = (type == 33 || type == 35) ? 0 : mat.b;                      // on skin and hair it means something else
    float3 f0 = lerp(0.04, a, tint);
    float a2 = max(rough * rough * rough * rough, 1e-5);
    float nv = saturate(dot(n, V)) + 1e-4;

    // A character's rays start a little further out: our posed copy of it differs slightly from the game's.
    bool character = signedDist < 0;
    uint mask = MaskWorld | MaskCharacter;
    // Where the copy's surface lies in front of the game's, start from the copy's: a start inside it gets no light (it
    // drew black lines along arms and hair).
    float3 start = pos;
    if (character)
    {
        RayDesc r;
        r.Origin = InvView3.xyz; r.Direction = viewDir; r.TMin = max(dist - 0.3, 0.01); r.TMax = dist + 0.1;
        RayQuery<RAY_FLAG_FORCE_OPAQUE> q;
        q.TraceRayInline(World, RAY_FLAG_NONE, MaskCharacter, r);
        q.Proceed();
        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
        {
            if (q.CommittedRayT() < dist) start = InvView3.xyz + viewDir * q.CommittedRayT();
            // Learn each piece's average colour, for rays that hit it where the screen doesn't show it (CharResolve.hlsl;
            // real textures come with milestone 3).
            uint piece = q.CommittedGeometryIndex();
            if ((id.x % 4) == 0 && (id.y % 4) == 0 && piece < 256)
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
    float3 origin = start - viewDir * (dist * 0.004) + ng * (0.03 + dist * 0.001 + (character ? 0.04 : 0));
    float cloud = CloudShade(pos);
    if (CloudMap.w > 0)
    {
        float through = 0;
        [unroll] for (int cy = 0; cy < 3; cy++)
        [unroll] for (int cx = 0; cx < 3; cx++)
            through += CloudMapTex.SampleLevel(LinearSamp, (InvView3.xz - CloudMap.xy) / CloudMap.z + 0.5 + float2(cx - 1, cy - 1) * 0.12, 0);
        CloudsTake = 1 - through / 9;
    }

    float3 diffuse = 0, shine = 0;
    float hitSum = 0, hitCount = 0;
    uint paths = clamp(Paths, 1, 16);
    [loop] for (uint k = 0; k < paths; k++)
    {
        // The sun (or moon): on the surface, and its highlight.
        float3 s = SunSample(seed);
        float nl = dot(n, s);
        if (nl > 0 && dot(ng, s) > -0.05 && Visible(origin, s, MaxDistance, mask))
        {
            float3 E = SunIrradiance() * cloud;
            diffuse += E * nl / Pi;
            float3 h = normalize(s + V);
            shine += min(E * D_GGX(saturate(dot(n, h)), a2) * Vis_Smith(nl, nv, a2) * nl * F_Schlick(f0, saturate(dot(V, h))), 64);
        }

        // Sky and everything lit around it.
        float unused;
        float3 d = CosineSample(n, Rand(seed), Rand(seed));
        if (dot(d, ng) < 0.01) d = normalize(d - 1.02 * dot(d, ng) * ng);
        diffuse += TraceRadiance(origin, d, mask, seed, unused);

        // Reflections: one direction picked by the roughness.
        float3 hv = SampleGGX(n, a2, Rand(seed), Rand(seed));
        float3 l = reflect(-V, hv);
        float nl2 = dot(n, l), nh = saturate(dot(n, hv)), vh = saturate(dot(V, hv));
        if (nl2 > 0 && dot(l, ng) > 0)
        {
            float far;
            float3 arriving = TraceRadiance(origin, l, mask, seed, far);
            shine += min(F_Schlick(f0, vh) * Vis_Smith(nl2, nv, a2) * 4 * nl2 * vh / max(nh, 1e-4), 8) * arriving;
            hitSum += far; hitCount += 1;
        }
    }
    diffuse /= paths;
    shine /= paths;
    if ((Flags & FlagLightsOff) != 0) glow = 0;
    float3 colour = a * diffuse + shine + glow;
    if (any(isnan(colour)) || any(isinf(colour))) colour = 0;

    if (View == 2) colour = a;
    if (View == 3) colour = n * 0.5 + 0.5;
    if (View == 4) colour = solid;
    if (View == 5) colour = diffuse;                          // all light, without the surface colours
    ColourOut[id] = float4(colour, 1);
    AlbedoOut[id] = float4(glows ? 1 : a, 1);
    ShineAlbedoOut[id] = float4(ShineAlbedo(f0, rough * rough, nv), 1);
    NormalRoughOut[id] = float4(n, rough);
    DepthOut[id] = Near / max(dist * -dv.z, 1e-3);            // as the game: reversed, endless far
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
