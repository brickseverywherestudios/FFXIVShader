// Shared declarations for the ray-traced GI passes (Gi*.hlsl). Layout matches Render/GiEffect.cs.
//   b0  Params (per frame)      b1  Pass constants (per dispatch)
//   t0  world TLAS              t1..t4 distance, normals, scene, sun   t12 albedo (gBuffers[2])
//   t5..t10 world pools         t11 local lights                       u10 brightness-match stats
//   t13..t15 character geometry u11 learned character colours
//   u0 raw GI   u1/u2 history (ping-pong)   u3/u4 history info   u5/u6 filter ping-pong   u7 output (shared)

#define RS "CBV(b0), RootConstants(num32BitConstants=4, b1), SRV(t0), " \
           "DescriptorTable(SRV(t1, numDescriptors=4), SRV(t12), UAV(u0, numDescriptors=8)), " \
           "SRV(t5), SRV(t6), SRV(t7), SRV(t8), SRV(t9), SRV(t10), SRV(t11), UAV(u10), " \
           "SRV(t13), SRV(t14), SRV(t15), UAV(u11)"

#include "RtCommon.hlsli"

static const uint FlagAutoMatch = 2;
static const uint FlagCharacter = 8;   // the character is in the scene

cbuffer Params : register(b0)
{
    float P11; float P22; float Width; float Height;
    float4 InvView0; float4 InvView1; float4 InvView2; float4 InvView3;   // view -> world (row-vector)
    float4 ViewX; float4 ViewY; float4 ViewZ;                             // world -> view (this frame)
    float4 PrevViewX; float4 PrevViewY; float4 PrevViewZ;                 // world -> view (last frame)
    float3 PrevCamPos; uint HistoryValid;
    float SunStrength; float AmbientStrength; float SkyBrightness; uint LightCount;
    float LocalLightStrength; float EmissiveStrength; float Feedback; uint Flags;
    uint Frame; float MaxHistory; float AoRadius; float MaxDistance;
    float RaysPerPixel; float3 Unused3;
};

cbuffer Pass : register(b1) { uint Iteration; uint StepSize; uint2 PassPad; };

struct GpuLight { float3 Position; float Range; float3 Color; float FalloffPower; };

Texture2D<float> GameDistance : register(t1);   // camera distance per pixel; sky = huge; negative = character
Texture2D<float4> Normals : register(t2);       // gBuffers[4]: world normal * 0.5 + 0.5
Texture2D<float4> Scene : register(t3);         // the game's HDR scene (before bloom)
Texture2D<float4> SunInfo : register(t4);       // 1x1: direction to the sun (world), w = 1 if known
Texture2D<float4> Albedo : register(t12);       // gBuffers[2]: surface colour (sRGB-encoded)
StructuredBuffer<GpuLight> Lights : register(t11);

RWTexture2D<float4> RawGi : register(u0);        // this frame's 1-sample estimate: rgb = incoming light, a = open-sky AO
RWTexture2D<float4> HistoryA : register(u1);
RWTexture2D<float4> HistoryB : register(u2);
RWTexture2D<float2> InfoA : register(u3);        // x = camera distance when written, y = history length
RWTexture2D<float2> InfoB : register(u4);
RWTexture2D<float4> FilterA : register(u5);
RWTexture2D<float4> FilterB : register(u6);
RWTexture2D<float4> Output : register(u7);       // denoised GI, shared with DX11
RWByteAddressBuffer Stats : register(u10);

#include "RtShading.hlsli"

bool IsSurface(float dist) { return abs(dist) < 1e5; }

float AutoScale()
{
    if ((Flags & FlagAutoMatch) == 0) return 1;
    float s = asfloat(Stats.Load(12));
    return (s > 0.01 && s < 100) ? s : 1;
}
