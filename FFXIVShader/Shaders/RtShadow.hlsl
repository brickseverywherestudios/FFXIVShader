// Ray-traced sun shadows, pass 1 of 3 (cs_6_5, entry "main"): one shadow ray per pixel towards a random
// point on the sun's disk (so shadows are sharp at contact and soften with distance from the caster),
// against the captured world and the posed character, with leaf/cloth cut-outs tested by texture.
// Writes 1 = lit, 0 = shadowed.
#include "RtShadowCommon.hlsli"

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    float signedDist = GameDistance[id];
    float dist = abs(signedDist);
    if (!IsSurface(dist)) { Raw[id] = 1; return; }
    bool character = signedDist < 0;

    float3 n = normalize(Normals[id].rgb * 2 - 1);
    float3 view = ViewRayWorld((id + 0.5) / float2(Width, Height));
    float3 pos = InvView3.xyz + view * dist;
    if (dot(n, SunDir) < -0.05) { Raw[id] = 0; return; }         // faces away from the sun

    // Several rays, each towards a random point on the sun's disk (per pixel and frame: interleaved
    // gradient noise + golden-angle rotation); the fraction that reaches the sun = how lit.
    float3 t1 = normalize(abs(SunDir.y) < 0.99 ? cross(SunDir, float3(0, 1, 0)) : cross(SunDir, float3(1, 0, 0)));
    float3 t2 = cross(SunDir, t1);
    float base = frac(52.9829189 * frac(dot(float2(id) + (Frame % 64) * 5.588238, float2(0.06711056, 0.00583715))));
    int samples = clamp((int)Samples, 1, 16);
    float lit = 0;
    [loop] for (int k = 0; k < samples; k++)
    {
        float r1 = frac(base + (k + 0.5) / samples);                  // stratified across the disk
        float r2 = frac(r1 * 0.618034 + (Frame % 64) * 0.7548777 + k * 0.381966);
        float radius = sqrt(r1) * ConeTan, angle = r2 * 6.2831853;
        float3 dir = normalize(SunDir + (t1 * cos(angle) + t2 * sin(angle)) * radius);

        RayDesc ray;
        // Start on the side of the surface the camera saw: pull back towards the camera (more with
        // distance: far terrain is drawn simplified by the game and depth gets coarser, so our copy can sit
        // slightly above it) plus a small push along the normal. Starting inside our ground = false shadow.
        ray.Origin = pos - view * (dist * 0.004) + n * (0.03 + dist * 0.001);
        ray.Direction = dir;
        ray.TMin = 0.02 + dist * 0.001;
        ray.TMax = MaxDistance;
        RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
        // Character pixels don't test our approximate character against itself (the game's mask covers that).
        q.TraceRayInline(World, RAY_FLAG_NONE, character ? MaskWorld : 0xFF, ray);
        TRACE_WITH_CUTOUTS(q)
        if (q.CommittedStatus() == COMMITTED_NOTHING) lit += 1;
    }
    Raw[id] = lit / samples;
}
