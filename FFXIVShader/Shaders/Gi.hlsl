// Ray-traced GI, pass 1 of 4: one cosine-weighted bounce ray per pixel (cs_6_5, entry "main").
// Hits the game rendered on screen take the game's lit colour, plus last frame's GI at that spot times
// its surface colour (so bounces accumulate over frames = multi-bounce). Hidden hits are shaded by us
// (texture, sky, sun, local lights with shadow rays, glow). Misses bring skylight. The same ray gives
// ray-traced ambient occlusion: did it hit something within AoRadius?
#include "GiCommon.hlsli"

uint Hash(uint x) { x ^= x >> 16; x *= 0x7feb352d; x ^= x >> 15; x *= 0x846ca68b; x ^= x >> 16; return x; }
float Rand(inout uint s) { s = Hash(s); return (s & 0xFFFFFF) / 16777216.0; }

bool LampVisible(float3 o, float3 d, float len, uint mask)
{
    RayDesc r;
    r.Origin = o; r.Direction = d; r.TMin = 0.01; r.TMax = len;
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, mask, r);
    TRACE_WITH_CUTOUTS(q)
    return q.CommittedStatus() == COMMITTED_NOTHING;
}

// How much of the game's lamp light reaches a surface (1 = all, 0 = all blocked): one lamp chosen by resampling
// (RIS: eight random candidates weighed by how much they would light this spot), then shadow-tested. Averaged over
// frames (GiTemporal) this is the lit fraction of the lamps' light; the relight multiplies the game's own lamp
// light by it, so brightness, colour and falloff stay exactly the game's and only the shadows are ours.
float LampVisibility(float3 p, float3 n, uint mask, inout uint seed, out float ourLuma)
{
    ourLuma = 0;
    if (LightCount == 0) return 1;
    const int Candidates = 8;
    float wSum = 0, chosenD = 0;
    float3 toLamp = 0;
    [loop] for (int k = 0; k < Candidates; k++)
    {
        GpuLight l = Lights[min((uint)(Rand(seed) * LightCount), LightCount - 1)];
        float3 d3 = l.Position - p;
        float d = length(d3);
        if (d >= l.Range) continue;
        float3 dir = d3 / max(d, 1e-3);
        float w = dot(l.Color, float3(0.2126, 0.7152, 0.0722)) * pow(saturate(1 - d / l.Range), l.FalloffPower) * saturate(dot(n, dir));
        if (w <= 1e-6) continue;
        wSum += w;
        if (Rand(seed) * wSum < w) { toLamp = dir; chosenD = d; }
    }
    if (wSum <= 0) return 1;
    ourLuma = wSum / Candidates * LightCount;          // our formula's unshadowed lamp light here (luma, estimate)
    return LampVisible(p + n * 0.02, toLamp, max(chosenD - 0.15, 0.01), mask) ? 1 : 0;
}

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
                float3 hitAlbedo = Albedo[px].rgb * Albedo[px].rgb;   // stored as its square root
                radiance += Scene[px].rgb + hitAlbedo * Output[px].rgb * Feedback;
            }
            else radiance += ShadeTraced(q, hit, dir, sky) * AutoScale();
        }
        else
        {
            radiance += ((Flags & FlagSkyMap) != 0 ? SkyMapAt(dir) : sky) * SkyBrightness;   // open sky
            open += 1;
        }
    }
    radiance /= rays;
    open /= rays;
    // How much of the lamps' light reaches this surface: this frame's sample, blended over frames by GiTemporal.
    float ourLuma;
    float vis = LampVisibility(pos - viewDir * (dist * 0.004) + n * (0.05 + dist * 0.001), n, mask, seed, ourLuma);
    if ((Frame & 1) == 0) InfoA[id] = float4(InfoA[id].xy, vis, ourLuma);
    else                  InfoB[id] = float4(InfoB[id].xy, vis, ourLuma);

    RawGi[id] = float4(min(radiance, 64), open);                        // clamp fireflies
}
