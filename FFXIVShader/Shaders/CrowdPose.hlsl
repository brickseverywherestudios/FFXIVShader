// Bends the bodies of everyone but the player, every frame (cs_6_5, entry "main"). Layout: Render/Scene/CrowdScene.cs.
// One dispatch per body; the result is in world space.

#define RS "RootConstants(num32BitConstants=4, b0), SRV(t0), SRV(t1), UAV(u0)"

cbuffer Constants : register(b0) { uint First; uint Count; uint FirstBone; uint Pad; };

struct RestVertex { float3 P; uint Bones[4]; uint Weights[2]; };   // 8 bones (16 bit each) and their weights (8 bit each)
struct Bone { float4 X; float4 Y; float4 Z; };                     // model space at rest -> world now

StructuredBuffer<RestVertex> Rest : register(t0);
StructuredBuffer<Bone> Bones : register(t1);
RWStructuredBuffer<float3> Positions : register(u0);

[RootSignature(RS)]
[numthreads(64, 1, 1)]
void main(uint id : SV_DispatchThreadID)
{
    if (id >= Count) return;
    RestVertex v = Rest[First + id];
    float4 p = float4(v.P, 1);
    float3 sum = 0;
    float total = 0;
    [unroll] for (uint k = 0; k < 8; k++)
    {
        float w = (v.Weights[k >> 2] >> ((k & 3) * 8)) & 0xFF;
        if (w <= 0) continue;
        Bone b = Bones[FirstBone + ((v.Bones[k >> 1] >> ((k & 1) * 16)) & 0xFFFF)];
        sum += float3(dot(p, b.X), dot(p, b.Y), dot(p, b.Z)) * w;
        total += w;
    }
    if (total <= 0)
    {
        Bone b = Bones[FirstBone];
        sum = float3(dot(p, b.X), dot(p, b.Y), dot(p, b.Z));
        total = 1;
    }
    Positions[First + id] = sum / total;
}
