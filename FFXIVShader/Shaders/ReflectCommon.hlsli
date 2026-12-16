// Shared declarations for the ray-traced reflection passes (Reflect*.hlsl). Layout: Render/Effects/ReflectionEffect.cs.

#define RS "CBV(b0), SRV(t0), DescriptorTable(SRV(t1, numDescriptors=4), UAV(u0), SRV(t12), SRV(t16), UAV(u2, numDescriptors=6)), " \
           "SRV(t5), SRV(t6), SRV(t7), SRV(t8), SRV(t9), SRV(t10), SRV(t11), UAV(u1), " \
           "SRV(t13), SRV(t14), SRV(t15), UAV(u11)"

#include "RtCommon.hlsli"

static const uint FlagForceTraced = 1;
static const uint FlagAutoMatch = 2;
static const uint FlagCharacter = 8;   // the character is in the scene: detect it by ray, learn its colours
static const uint FlagGlossy = 16;     // rough surfaces get blurred (GGX) reflections from the game's roughness
static const uint FlagDebugWater = 32; // tint detected water magenta
static const uint FlagDebugRough = 64; // show the roughness used (grey)
static const uint FlagInvertRough = 128;

cbuffer Params : register(b0)
{
    float P11; float P22; float Width; float Height;
    float Strength; float F0; float FloorsOnly; float MaxDistance;
    float4 InvView0; float4 InvView1; float4 InvView2; float4 InvView3;   // view -> world (row-vector)
    float4 ViewX; float4 ViewY; float4 ViewZ;                             // world -> view: (p, 1) . ViewN
    float SunStrength; float AmbientStrength; float SkyBrightness; uint LightCount;
    float LocalLightStrength; float EmissiveStrength; float SeamWidth; uint Flags;
    float Wetness; float Time; float PuddleAmount; float WaterStrength;   // rain wetness 0..1; seconds
    float Rain; uint Frame; uint RoughChannel; float RoughScale;          // rain now; frame; gBuffers[1] channel 0..3
    float4 PrevViewX; float4 PrevViewY; float4 PrevViewZ;                 // world -> view, last frame
    float3 PrevCamPos; uint HistoryValid;
};

struct GpuLight { float3 Position; float Range; float3 Color; float FalloffPower; };

Texture2D<float> GameDistance : register(t1);   // distance from the camera along each pixel's ray; sky = huge;
                                                // negative = character pixel (not in the world copy: don't reflect)
Texture2D<float4> Normals : register(t2);       // gBuffers[4]: world-space normal * 0.5 + 0.5
Texture2D<float4> Scene : register(t3);         // the game's HDR scene colour (before bloom)
Texture2D<float4> SunInfo : register(t4);       // 1x1: xyz = direction to the sun (world), w = 1 if known
Texture2D<float4> Albedo : register(t12);       // gBuffers[2]: surface colour, stored as its square root
StructuredBuffer<GpuLight> Lights : register(t11);
Texture2D<float4> MaterialParams : register(t16); // gBuffers[1]: per-material parameters (roughness in one channel)
RWTexture2D<float4> Output : register(u0);      // final (shared with DX11): rgb, a = blend weight
RWTexture2D<float4> Raw : register(u2);         // this frame's trace: premultiplied (rgb * a, a)
RWTexture2D<float4> HistoryA : register(u3);    // accumulated, premultiplied (ping-pong)
RWTexture2D<float4> HistoryB : register(u4);
RWTexture2D<float2> InfoA : register(u5);       // x = camera distance when written, y = history length
RWTexture2D<float2> InfoB : register(u6);
RWTexture2D<float> RoughTex : register(u7);     // roughness used per pixel (water / puddles = 0)
RWByteAddressBuffer Stats : register(u1);       // [0] sum game luma, [4] sum our luma (x1024), [8] count, [12] scale (float)

#include "RtShading.hlsli"

// Surface roughness from the game's material buffer (0 = mirror, 1 = fully rough).
float Roughness(uint2 id)
{
    float4 m = MaterialParams[id];
    float r = RoughChannel == 0 ? m.r : RoughChannel == 1 ? m.g : RoughChannel == 2 ? m.b : m.a;
    if ((Flags & FlagInvertRough) != 0) r = 1 - r;
    return saturate(r * RoughScale);
}

float AutoScale()
{
    if ((Flags & FlagAutoMatch) == 0) return 1;
    float s = asfloat(Stats.Load(12));
    return (s > 0.01 && s < 100) ? s : 1;
}

