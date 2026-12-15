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

#define RS "CBV(b0), SRV(t0), DescriptorTable(SRV(t1, numDescriptors=4), UAV(u0), SRV(t12)), " \
           "SRV(t5), SRV(t6), SRV(t7), SRV(t8), SRV(t9), SRV(t10), SRV(t11), UAV(u1), " \
           "SRV(t13), SRV(t14), SRV(t15), UAV(u11)"

#include "RtCommon.hlsli"

static const uint FlagForceTraced = 1;
static const uint FlagAutoMatch = 2;
static const uint FlagCharacter = 8;   // the character is in the scene: detect it by ray, learn its colours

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
Texture2D<float4> Albedo : register(t12);       // gBuffers[2]: surface colour (sRGB-encoded)
StructuredBuffer<GpuLight> Lights : register(t11);
RWTexture2D<float4> Output : register(u0);
RWByteAddressBuffer Stats : register(u1);       // [0] sum game luma, [4] sum our luma (x1024), [8] count, [12] scale (float)

#include "RtShading.hlsli"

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
    if (dist > SkyDistance) return;                               // sky: no reflection
    float3 dir = ViewRayWorld((id + 0.5) / float2(Width, Height));

    // Characters don't get reflections on themselves (hair, skin). Detect by the mask and, more
    // reliably, by tracing our posed character; sample its colours while at it (every 4th pixel).
    bool character = dist < 0;
    dist = abs(dist);
    uint mesh;
    if ((Flags & FlagCharacter) != 0 && CharacterPixel(InvView3.xyz, dir, dist, mesh))
    {
        character = true;
        if ((id.x % 4) == 0 && (id.y % 4) == 0) LearnCharacterColour(mesh, Albedo[id].rgb);
    }
    if (character) return;

    float3 n = normalize(Normals[id].rgb * 2 - 1);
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
