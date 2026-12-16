// The shape of the hair strands for ray tracing, every frame (cs_6_5, entry "main"), after StrandSim.hlsl moved them.
// Layout: Render/Scene/StrandHair.cs. Every segment becomes one thin ribbon (4 corners), which StrandHair builds into a
// BLAS. Each strand is turned its own way around itself, so from any side some show their face and some their edge; twice
// the width makes up for it.

#define RS "RootConstants(num32BitConstants=4, b0), UAV(u1), SRV(t2), UAV(u0)"

cbuffer Constants : register(b0) { uint SegmentCount; uint PerStrand; float Wider; uint Pad; };   // Wider: fewer strands are shown, each this much wider

struct StrandPoint { uint FirstIndex; float B1; float B2; float OffN; float OffB; float Radius; float Fuzz; float Pad; };

RWStructuredBuffer<float4> Place : register(u1);       // only read here
StructuredBuffer<StrandPoint> Points : register(t2);
RWStructuredBuffer<float3> Verts : register(u0);

[RootSignature(RS)]
[numthreads(64, 1, 1)]
void main(uint id : SV_DispatchThreadID)
{
    if (id >= SegmentCount) return;
    uint strand = id / PerStrand, v = id * 4;
    float turn = frac(strand * 0.618034) * 3.14159;
    int k = id % PerStrand, first = strand * (PerStrand + 1), last = PerStrand;
    [unroll] for (int e = 0; e < 2; e++)
    {
        int i = k + e;
        float3 at = Place[first + i].xyz;
        float3 t = Place[first + min(i + 1, last)].xyz - Place[first + max(i - 1, 0)].xyz;
        t = dot(t, t) > 1e-14 ? normalize(t) : float3(0, -1, 0);
        float3 side = normalize(cross(t, abs(t.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0))), up = cross(side, t);
        float3 wide = (side * cos(turn) + up * sin(turn)) * (Points[first + i].Radius * 2 * Wider);
        Verts[v + e * 2] = at - wide;
        Verts[v + e * 2 + 1] = at + wide;
    }
}
