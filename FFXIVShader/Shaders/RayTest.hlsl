// DX12 inline ray tracing test (compiled with DXC as cs_6_5, entry "main").
// Traces one ray per pixel from the game camera into our own acceleration structure, stopping at
// the game's depth so our object hides correctly behind real scenery.

#define RS "RootConstants(num32BitConstants=24, b0), SRV(t0), DescriptorTable(SRV(t1), UAV(u0))"

cbuffer Camera : register(b0)
{
    float P11; float P22; float Width; float Height;
    float4 Unused;
    float4 InvView0; float4 InvView1; float4 InvView2; float4 InvView3; // view -> world (row-vector)
};

RaytracingAccelerationStructure Scene : register(t0);
Texture2D<float> GameDistance : register(t1);   // distance from the camera to the game's visible surface
RWTexture2D<float4> Output : register(u0);      // rgb = colour, a = coverage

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
    ray.TMin = 0.01;
    ray.TMax = GameDistance[id];                 // the game's own scenery occludes our object

    RayQuery<RAY_FLAG_FORCE_OPAQUE> q;
    q.TraceRayInline(Scene, RAY_FLAG_NONE, 0xFF, ray);
    q.Proceed();

    float4 result = 0;
    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        // Colour by cube face, with a grid from the barycentrics so it reads as 3D.
        uint face = q.CommittedPrimitiveIndex() / 2;
        float3 faceColours[6] = { float3(1, 0.35, 0.3), float3(0.3, 1, 0.4), float3(0.35, 0.5, 1),
                                  float3(1, 0.9, 0.3), float3(0.9, 0.4, 1), float3(0.3, 0.95, 1) };
        float2 b = q.CommittedTriangleBarycentrics();
        float grid = (frac(b.x * 4) < 0.08 || frac(b.y * 4) < 0.08) ? 0.55 : 1.0;
        result = float4(faceColours[face] * grid, 0.9);
    }
    Output[id] = result;
}
