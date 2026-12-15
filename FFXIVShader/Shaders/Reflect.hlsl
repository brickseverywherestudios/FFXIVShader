// Ray-traced reflections (cs_6_5, entry "main"). Hybrid:
//  - the game's G-buffer gives each pixel's world position (camera + view ray * distance) and normal;
//  - a mirror ray is traced against OUR captured world (so it finds things off-screen too; leaf and
//    cloth cut-outs are tested against their textures);
//  - hits the game rendered on screen use the game's own HDR colour (exact); everything else is shaded
//    by us: material texture and tint, skylight, the sun and the game's local lights (each with a
//    ray-traced shadow ray), plus material glow. Misses reflect the sky;
//  - near the screen edge the two blend smoothly, and our shading's brightness is matched to the
//    game's automatically (statistics gathered on the GPU, resolved by ReflectResolve.hlsl);
//  - strength follows Fresnel (faint looking straight down, strong at grazing angles).
// Output: rgb = reflected colour, a = blend weight (composited in DX11 as scene*(1-a) + rgb*a).

#define RS "CBV(b0), SRV(t0), DescriptorTable(SRV(t1, numDescriptors=4), UAV(u0)), " \
           "SRV(t5), SRV(t6), SRV(t7), SRV(t8), SRV(t9), SRV(t10), SRV(t11), UAV(u1)"

#include "RtCommon.hlsli"

static const uint FlagForceTraced = 1;
static const uint FlagAutoMatch = 2;
static const uint FlagLightShadows = 4;

cbuffer Params : register(b0)
{
    float P11; float P22; float Width; float Height;
    float Strength; float F0; float FloorsOnly; float MaxDistance;
    float4 InvView0; float4 InvView1; float4 InvView2; float4 InvView3;   // view -> world (row-vector)
    float4 ViewX; float4 ViewY; float4 ViewZ;                             // world -> view: (p, 1) . ViewN
    float SunStrength; float AmbientStrength; float SkyBrightness; uint LightCount;
    float LocalLightStrength; float EmissiveStrength; float SeamWidth; uint Flags;
};

struct GpuLight { float3 Position; float Range; float3 Color; float FalloffPower; };

Texture2D<float> GameDistance : register(t1);   // distance from the camera along each pixel's ray; sky = huge;
                                                // negative = character pixel (not in the world copy: don't reflect)
Texture2D<float4> Normals : register(t2);       // gBuffers[4]: world-space normal * 0.5 + 0.5
Texture2D<float4> Scene : register(t3);         // the game's HDR scene colour (before bloom)
Texture2D<float4> SunInfo : register(t4);       // 1x1: xyz = direction to the sun (world), w = 1 if known
StructuredBuffer<GpuLight> Lights : register(t11);
RWTexture2D<float4> Output : register(u0);
RWByteAddressBuffer Stats : register(u1);       // [0] sum game luma, [4] sum our luma (x1024), [8] count, [12] scale (float)

static const float SkyDistance = 1e5;

float3 ViewRayWorld(float2 uv)
{
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    float3 d = normalize(float3(ndc.x / P11, ndc.y / P22, -1));
    return normalize(d.x * InvView0.xyz + d.y * InvView1.xyz + d.z * InvView2.xyz);
}

// World position -> (screen uv, pixel, distance from camera). False if behind the camera or off-screen.
bool Project(float3 p, out float2 uv, out int2 pixel, out float dist)
{
    float4 p1 = float4(p, 1);
    float3 v = float3(dot(p1, ViewX), dot(p1, ViewY), dot(p1, ViewZ));
    dist = length(v);
    uv = 0;
    pixel = 0;
    if (v.z > -0.05) return false;
    float2 ndc = float2(v.x * P11 / -v.z, v.y * P22 / -v.z);
    if (any(abs(ndc) > 1)) return false;
    uv = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
    pixel = min(int2(uv * float2(Width, Height)), int2(Width - 1, Height - 1));
    return true;
}

// Average colour of the visible sky (16 probes across the upper screen); scene average if no sky is visible.
float3 SkyColour()
{
    float3 sky = 0, total = 0; float n = 0;
    [unroll] for (int i = 0; i < 16; i++)
    {
        int2 px = int2((i % 4 + 0.5) / 4 * Width, (i / 4 + 0.5) / 4 * Height * 0.5);
        float3 c = Scene[px].rgb;
        total += c;
        if (GameDistance[px] > SkyDistance) { sky += c; n += 1; }
    }
    return n > 0 ? sky / n : total / 16;
}

float Luma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

// True if nothing blocks the segment (leaf cut-outs let light through).
bool Unoccluded(float3 origin, float3 dir, float len)
{
    RayDesc r;
    r.Origin = origin;
    r.Direction = dir;
    r.TMin = 0.01;
    r.TMax = len;
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, 0xFF, r);
    TRACE_WITH_CUTOUTS(q)
    return q.CommittedStatus() == COMMITTED_NOTHING;
}

// Our own shading of a hit: texture * tint, lit by sky, sun and local lights (with shadow rays), plus glow.
float3 ShadeTraced(RayQuery<RAY_FLAG_NONE> q, float3 hit, float3 rayDir, float3 sky)
{
    TriangleRef tr;
    COMMITTED_REF(q, tr)
    TriangleData td = FetchTriangle(tr);
    float3 albedo = pow(SampleMaterial(td.Material, td.Uv).rgb, 2.2);   // texture is sRGB-encoded
    float3 emissive = 0;
    if (td.Material >= 0)
    {
        MaterialGpu m = Materials[td.Material];
        albedo *= m.Diffuse;
        emissive = m.Emissive;
    }
    float3 n = normalize(mul((float3x3)q.CommittedObjectToWorld3x4(), td.NormalObject));
    if (dot(n, rayDir) > 0) n = -n;                                      // face the incoming ray
    float3 origin = hit + n * 0.05;

    float3 light = sky * AmbientStrength;
    float4 s = SunInfo[int2(0, 0)];
    float ndl = s.w > 0 ? saturate(dot(n, s.xyz)) : 0;
    if (ndl > 0 && Unoccluded(origin, s.xyz, 1000))
        light += sky * SunStrength * ndl * float3(1.0, 0.93, 0.82);

    for (uint i = 0; i < LightCount; i++)
    {
        GpuLight l = Lights[i];
        float3 toLight = l.Position - hit;
        float d2 = dot(toLight, toLight);
        if (d2 >= l.Range * l.Range) continue;
        float d = sqrt(d2);
        float3 dir = toLight / max(d, 1e-3);
        float att = pow(saturate(1 - d / l.Range), l.FalloffPower) * saturate(dot(n, dir));
        if (att < 1e-3) continue;
        if ((Flags & FlagLightShadows) != 0 && !Unoccluded(origin, dir, max(d - 0.15, 0.01))) continue;
        light += l.Color * att * LocalLightStrength;
    }
    return albedo * light + emissive * EmissiveStrength;
}

float AutoScale()
{
    if ((Flags & FlagAutoMatch) == 0) return 1;
    float s = asfloat(Stats.Load(12));
    return (s > 0.01 && s < 100) ? s : 1;
}

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    Output[id] = 0;

    float dist = GameDistance[id];
    if (dist < 0 || dist > SkyDistance) return;                   // character or sky: no reflection

    float3 n = normalize(Normals[id].rgb * 2 - 1);
    float3 dir = ViewRayWorld((id + 0.5) / float2(Width, Height));
    float3 pos = InvView3.xyz + dir * dist;

    float mask = FloorsOnly > 0.5 ? smoothstep(0.6, 0.9, n.y) : 1;
    float cosV = saturate(dot(-dir, n));
    float fresnel = F0 + (1 - F0) * pow(1 - cosV, 5);
    float weight = saturate(Strength * mask * fresnel);
    if (weight < 0.002) return;

    float3 r = reflect(dir, n);
    RayDesc ray;
    ray.Origin = pos + n * 0.05;                                  // step off the surface
    ray.Direction = r;
    ray.TMin = 0.02;
    ray.TMax = MaxDistance;

    RayQuery<RAY_FLAG_NONE> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, 0xFF, ray);
    TRACE_WITH_CUTOUTS(q)

    float3 sky = SkyColour();
    float scale = AutoScale();
    float3 colour;
    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        float3 hit = ray.Origin + r * q.CommittedRayT();
        float2 uv; int2 px; float camDist;
        bool onScreen = Project(hit, uv, px, camDist) && abs(abs(GameDistance[px]) - camDist) < 0.03 * camDist + 0.15;
        if (onScreen && (Flags & FlagForceTraced) == 0)
        {
            // The game rendered this spot: use its colour, fading to ours near the screen edge.
            float3 game = Scene[px].rgb;
            float edge = min(min(uv.x, 1 - uv.x), min(uv.y, 1 - uv.y));
            float w = SeamWidth > 0 ? smoothstep(0, SeamWidth, edge) : 1;
            bool sample = (Flags & FlagAutoMatch) != 0 && edge > SeamWidth && (id.x % 8) == 0 && (id.y % 8) == 0;
            colour = game;
            if (w < 1 || sample)
            {
                float3 ours = ShadeTraced(q, hit, r, sky);
                colour = lerp(ours * scale, game, w);
                if (sample)
                {
                    // Same surface, both shadings: accumulate brightness for the automatic match.
                    Stats.InterlockedAdd(0, (uint)(min(Luma(game), 16) * 1024));
                    Stats.InterlockedAdd(4, (uint)(min(Luma(ours), 16) * 1024));
                    Stats.InterlockedAdd(8, 1);
                }
            }
        }
        else colour = ShadeTraced(q, hit, r, sky) * scale;      // hidden or off-screen: ours
    }
    else
    {
        // Missed everything: the sky. Exact if that part of the sky is on screen.
        float2 uv; int2 px; float camDist;
        colour = (Project(InvView3.xyz + r * 5000, uv, px, camDist) && GameDistance[px] > SkyDistance)
            ? Scene[px].rgb : sky * SkyBrightness;
    }
    Output[id] = float4(colour, weight);
}
