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
    float3 pos = InvView3.xyz + ViewRayWorld((id + 0.5) / float2(Width, Height)) * dist;
    if (dot(n, SunDir) < -0.05) { Raw[id] = 0; return; }         // faces away from the sun

    // A point on the sun's disk: per-pixel, per-frame random (interleaved gradient noise + golden angle).
    float r1 = frac(52.9829189 * frac(dot(float2(id) + Frame * 5.588238, float2(0.06711056, 0.00583715))));
    float r2 = frac(r1 * 0.618034 + (Frame % 64) * 0.7548777);
    float3 t1 = normalize(abs(SunDir.y) < 0.99 ? cross(SunDir, float3(0, 1, 0)) : cross(SunDir, float3(1, 0, 0)));
    float3 t2 = cross(SunDir, t1);
    float radius = sqrt(r1) * ConeTan, angle = r2 * 6.2831853;
    float3 dir = normalize(SunDir + (t1 * cos(angle) + t2 * sin(angle)) * radius);

    RayDesc ray;
    ray.Origin = pos + n * (0.03 + dist * 0.0015);                 // step off the surface (our copy differs slightly)
    ray.Direction = dir;
    ray.TMin = 0.02;
    ray.TMax = MaxDistance;
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    // Character pixels don't test our approximate character against itself (the game's mask covers that).
    q.TraceRayInline(World, RAY_FLAG_NONE, character ? MaskWorld : 0xFF, ray);
    TRACE_WITH_CUTOUTS(q)
    Raw[id] = q.CommittedStatus() == COMMITTED_NOTHING ? 1 : 0;
}
