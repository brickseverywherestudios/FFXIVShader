// Shared declarations for the ray-traced sun shadow passes (RtShadow*.hlsl). Layout: Render/Effects/RtShadowEffect.cs.
//   b0 Params (per frame)   b1 pass constants   t0 scene TLAS   t5..t10 world pools   t13..t15 character
//   t1 camera distance (negative = character, from the material type in gBuffers[0].a)   t2 normals (gBuffers[4])   t3 the game's own mask
//   u0 raw   u1/u2 history (ping-pong: x = lit, y = distance)   u3/u4 filter ping-pong   u5 output (shared)

#define RS "CBV(b0), RootConstants(num32BitConstants=4, b1), SRV(t0), " \
           "DescriptorTable(SRV(t1, numDescriptors=3), UAV(u0, numDescriptors=6)), " \
           "SRV(t5), SRV(t6), SRV(t7), SRV(t8), SRV(t9), SRV(t10), SRV(t13), SRV(t14), SRV(t15)"

#include "RtCommon.hlsli"

static const uint FlagKeepGame = 1;     // also keep the game's shadows (other players, NPCs, moving props)

cbuffer Params : register(b0)
{
    float P11; float P22; float Width; float Height;
    float4 InvView0; float4 InvView1; float4 InvView2; float4 InvView3;   // view -> world (row-vector)
    float4 PrevViewX; float4 PrevViewY; float4 PrevViewZ;                 // world -> view, last frame
    float3 PrevCamPos; uint HistoryValid;
    float3 SunDir; float ConeTan;             // towards the shadow light (world); tan of the sun's angular radius
    float MaxDistance; uint Frame; float MaxHistory; uint Flags;
    float Strength; float Samples; float2 Pad;   // Samples = shadow rays per pixel
};

cbuffer Pass : register(b1) { uint Iteration; uint StepSize; uint2 PassPad; };

Texture2D<float> GameDistance : register(t1);
Texture2D<float4> Normals : register(t2);
Texture2D<float4> GameMask : register(t3);       // the game's own shadow mask (1 = lit), in .r
RWTexture2D<float> Raw : register(u0);
RWTexture2D<float2> HistoryA : register(u1);
RWTexture2D<float2> HistoryB : register(u2);
RWTexture2D<float> FilterA : register(u3);
RWTexture2D<float> FilterB : register(u4);
RWTexture2D<float4> Output : register(u5);

static const float SkyDistance = 1e5;
bool IsSurface(float dist) { return abs(dist) < SkyDistance; }

float3 ViewRayWorld(float2 uv)
{
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    float3 d = normalize(float3(ndc.x / P11, ndc.y / P22, -1));
    return normalize(d.x * InvView0.xyz + d.y * InvView1.xyz + d.z * InvView2.xyz);
}
