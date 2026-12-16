// World capture depth check (cs_6_5, entry "main"). Traces our captured world from the game
// camera (with leaf/cloth cut-outs tested against their textures) and compares the hit distance
// with the game's own per-pixel distance:
//   grey   = both hit at the same distance (shaded by distance)
//   red    = both hit, but at different distances (misplaced / wrong model)
//   yellow = the game shows a surface, we hit nothing (missing in our copy, e.g. characters)
//   blue   = we hit something where the game shows sky (extra geometry in our copy)
//   cyan tint = a water surface in our copy (water is see-through for every other ray)

#define RS "RootConstants(num32BitConstants=24, b0), SRV(t0), DescriptorTable(SRV(t1), UAV(u0)), " \
           "SRV(t5), SRV(t6), SRV(t7), SRV(t8), SRV(t9), SRV(t10), SRV(t13), SRV(t14), SRV(t15), SRV(t24), SRV(t25), SRV(t33), SRV(t34), SRV(t35), SRV(t36), SRV(t37)"

#include "RtCommon.hlsli"

cbuffer Camera : register(b0)
{
    float P11; float P22; float Width; float Height;
    float Tolerance; float MaxDistance; float2 Unused;
    float4 InvView0; float4 InvView1; float4 InvView2; float4 InvView3;
};

Texture2D<float> GameDistance : register(t1);
RWTexture2D<float4> Output : register(u0);

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;

    float2 uv = (id + 0.5) / float2(Width, Height);
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    float3 dirView = normalize(float3(ndc.x / P11, ndc.y / P22, -1));
    float3 dirWorld = dirView.x * InvView0.xyz + dirView.y * InvView1.xyz + dirView.z * InvView2.xyz;

    RayDesc ray;
    ray.Origin = InvView3.xyz;
    ray.Direction = normalize(dirWorld);
    ray.TMin = 0.05;
    ray.TMax = MaxDistance;

    RayQuery<RAY_FLAG_NONE> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, 0xFF, ray);
    TRACE_WITH_CUTOUTS(q)

    float game = abs(GameDistance[id]);
    bool gameSky = game > MaxDistance;
    bool hit = q.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
    float t = hit ? q.CommittedRayT() : 1e9;

    float4 o;
    if (!hit && gameSky)       o = float4(0.15, 0.2, 0.3, 1);      // both see sky
    else if (!hit)             o = float4(1, 0.85, 0.1, 1);        // yellow: missing in ours
    else if (gameSky)          o = float4(0.2, 0.4, 1, 1);         // blue: extra in ours
    else if (abs(t - game) <= Tolerance * game + 0.05)
    {
        float shade = 0.25 + 0.75 * saturate(1 - t / 150);
        o = float4(shade.xxx, 1);                                  // grey: match
    }
    else                       o = float4(1, 0.15, 0.1, 1);        // red: wrong distance

    // Water surfaces in our copy (see-through for the trace above): cyan, brighter = nearer.
    RayQuery<RAY_FLAG_CULL_OPAQUE> wq;
    wq.TraceRayInline(World, RAY_FLAG_NONE, 0xFF, ray);
    while (wq.Proceed())
    {
        TriangleRef cand;
        cand.FirstGeom = wq.CandidateInstanceContributionToHitGroupIndex();
        cand.GeomIndex = wq.CandidateGeometryIndex();
        cand.Primitive = wq.CandidatePrimitiveIndex();
        cand.Bary = wq.CandidateTriangleBarycentrics();
        if (IsWaterMaterial(FetchTriangle(cand).Material)) wq.CommitNonOpaqueTriangleHit();
    }
    if (wq.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
        o = lerp(o, float4(0, 0.9, 1, 1), 0.6 * (0.4 + 0.6 * saturate(1 - wq.CommittedRayT() / 300)));
    Output[id] = o;
}
