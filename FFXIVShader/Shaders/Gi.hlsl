// Ray-traced GI, pass 1 of 4: one cosine-weighted bounce ray per pixel (cs_6_5, entry "main").
// Hits the game rendered on screen take the game's lit colour, plus last frame's GI at that spot times
// its surface colour (so bounces accumulate over frames = multi-bounce). Hidden hits are shaded by us
// (texture, sky, sun, local lights with shadow rays, glow). Misses bring skylight. The same ray gives
// ray-traced ambient occlusion: did it hit something within AoRadius?
#include "GiCommon.hlsli"

uint Hash(uint x) { x ^= x >> 16; x *= 0x7feb352d; x ^= x >> 15; x *= 0x846ca68b; x ^= x >> 16; return x; }
float Rand(inout uint s) { s = Hash(s); return (s & 0xFFFFFF) / 16777216.0; }

float3 CosineSample(float3 n, float u1, float u2)
{
    float r = sqrt(u1), phi = 6.2831853 * u2;
    float3 t = abs(n.y) < 0.99 ? normalize(cross(n, float3(0, 1, 0))) : normalize(cross(n, float3(1, 0, 0)));
    float3 b = cross(n, t);
    return normalize(t * (r * cos(phi)) + b * (r * sin(phi)) + n * sqrt(max(0, 1 - u1)));
}

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    float dist = abs(GameDistance[id]);
    if (!IsSurface(dist)) { RawGi[id] = float4(0, 0, 0, 1); return; }

    float3 n = normalize(Normals[id].rgb * 2 - 1);
    float3 viewDir = ViewRayWorld((id + 0.5) / float2(Width, Height));
    float3 pos = InvView3.xyz + viewDir * dist;

    // A character pixel: its bounce ray must not hit our (slightly different) copy of the character
    // itself. Also sample the character's colours (every 4th pixel) for off-screen hits.
    uint mask = 0xFF;
    uint mesh;
    if ((Flags & FlagCharacter) != 0 && CharacterPixel(InvView3.xyz, viewDir, dist, mesh))
    {
        mask = MaskWorld;
        if ((id.x % 4) == 0 && (id.y % 4) == 0) LearnCharacterColour(mesh, Albedo[id].rgb);
    }
    else if (GameDistance[id] < 0) mask = MaskWorld;

    uint seed = Hash(id.x * 1973 + id.y * 9277 + Frame * 26699);
    float3 sky = SkyColour();
    int rays = clamp((int)RaysPerPixel, 1, 8);
    float3 radiance = 0;
    float open = 0;
    [loop] for (int k = 0; k < rays; k++)
    {
        float3 dir = CosineSample(n, Rand(seed), Rand(seed));
        RayDesc ray;
        // Start on the visible side (see RtShadow.hlsl): pulled towards the camera more with distance, so
        // rays don't start inside our slightly different copy of far terrain (black AO speckles).
        ray.Origin = pos - viewDir * (dist * 0.004) + n * (0.05 + dist * 0.001);
        ray.Direction = dir;
        ray.TMin = 0.02 + dist * 0.001;
        ray.TMax = MaxDistance;
        RayQuery<RAY_FLAG_NONE> q;
        q.TraceRayInline(World, RAY_FLAG_NONE, mask, ray);
        TRACE_WITH_CUTOUTS(q)

        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
        {
            float t = q.CommittedRayT();
            open += smoothstep(0, AoRadius, t);          // soft AO: nearer blockers occlude more
            float3 hit = ray.Origin + dir * t;
            float2 uv; int2 px; float camDist;
            if (Project(hit, uv, px, camDist) && abs(abs(GameDistance[px]) - camDist) < 0.03 * camDist + 0.15)
            {
                // The game lit this spot (direct light). Add our previous GI there: light bouncing again.
                float3 hitAlbedo = pow(Albedo[px].rgb, 2.2);
                radiance += Scene[px].rgb + hitAlbedo * Output[px].rgb * Feedback;
            }
            else radiance += ShadeTraced(q, hit, dir, sky) * AutoScale();
        }
        else
        {
            radiance += sky * SkyBrightness;                             // open sky
            open += 1;
        }
    }
    radiance /= rays;
    open /= rays;

    RawGi[id] = float4(min(radiance, 64), open);                        // clamp fireflies
}
