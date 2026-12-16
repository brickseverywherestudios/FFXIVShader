// Every strand follows its three nearest guide hairs (cs_6_5, entry "main"), after StrandSim.hlsl moved those: it keeps its
// own place in the hairstyle and is carried as far as they were, at the same distance from the root.

#define RS "CBV(b0), SRV(t0), SRV(t1), SRV(t2), SRV(t3), UAV(u0), UAV(u1)"
#include "StrandCommon.hlsli"

struct Link { uint A; uint B; uint C; float Wa; float Wb; float Wc; };
StructuredBuffer<Link> Links : register(t3);
RWStructuredBuffer<float4> Place : register(u0);   // every strand point (world), for Strands.hlsl
RWStructuredBuffer<float4> Off : register(u1);     // the guides' movement (StrandSim.hlsl); only read here

float3 Carried(uint guide, float along)
{
    uint g = guide * (Last + 1);
    float f = saturate(along / max(Off[g + Last].w, 1e-5)) * Last;
    uint i = min((uint)f, (uint)Last - 1);
    return lerp(Off[g + i].xyz, Off[g + i + 1].xyz, f - i);
}

[RootSignature(RS)]
[numthreads(16, 1, 1)]
void main(uint id : SV_DispatchThreadID)
{
    if (id >= StrandCount) return;
    uint first = id * (Last + 1);
    float3 style[Last + 1];
    Style(first, style);
    bool fuzz = Points[first].Fuzz > 0.5;
    Link l = Links[id];
    float3 at = style[0];
    float along = 0;
    Place[first] = float4(at, 0);
    [loop] for (int k = 1; k <= Last; k++)
    {
        float size = length(style[k] - style[k - 1]);
        along += size;
        float3 p = style[k] + Carried(l.A, along) * l.Wa + Carried(l.B, along) * l.Wb + Carried(l.C, along) * l.Wc;
        if (!fuzz) p = OutOfBody(p, style[k]);
        at += Unit(p - at) * size;
        Place[first + k] = float4(at, 0);
    }
}
