// Sways one tree, bush or flag of our copy of the world the way the game sways it (cs_6_5, entry "main"). Layout:
// Render/Scene/SwayScene.cs. One dispatch per object; the result stays in its model's own space.
// The game's formula (docs/findings.md, "How the game sways leaves and flags"), for each corner with sway colour c:
//   world += wind * sin(c.g * 2 pi + timer) * c.r * strength * swing  +  up * noise * 0.05 * c.b * strength * bob

#define RS "RootConstants(num32BitConstants=24, b0), SRV(t0), SRV(t1), UAV(u0)"

cbuffer Constants : register(b0)
{
    uint From;          // first corner in the pools
    uint Count;
    uint To;            // first corner in Out
    uint Pad;
    float4 Back0;       // world direction -> the model's own: x, y, z of each (xyz)
    float4 Back1;
    float4 Back2;
    float4 Push;        // xyz = wind * strength * swing; w = this object's timer
    float4 Lift;        // xyz = up * noise * 0.05 * strength * bob
};

StructuredBuffer<float3> Positions : register(t0);   // the pooled, still corners (model space)
ByteAddressBuffer Uvs : register(t1);                // 32 bytes per corner; the last 4 hold the sway colour (r, g, b bytes)
RWStructuredBuffer<float3> Out : register(u0);

[RootSignature(RS)]
[numthreads(64, 1, 1)]
void main(uint id : SV_DispatchThreadID)
{
    if (id >= Count) return;
    float3 p = Positions[From + id];
    uint c = Uvs.Load((From + id) * 32 + 28);
    float r = (c & 0xFF) / 255.0, g = ((c >> 8) & 0xFF) / 255.0, b = ((c >> 16) & 0xFF) / 255.0;
    float3 world = Push.xyz * (sin(g * 6.2831853 + Push.w) * r) + Lift.xyz * b;
    Out[To + id] = p + float3(dot(Back0.xyz, world), dot(Back1.xyz, world), dot(Back2.xyz, world));
}
