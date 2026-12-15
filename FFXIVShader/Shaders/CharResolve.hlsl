// Character colour learning, resolve step (cs_6_5, entry "main"), once per frame before tracing.
// Reflect/GI sample the game's albedo (gBuffers[2]) wherever a camera ray hits our posed character
// where the game drew it, adding colour sums per character mesh (RtShading.hlsli: LearnCharacterColour).
// Here each mesh's sums become a running average: the colour used when a ray hits that mesh off-screen.
// Layout per mesh (32 bytes): uint3 sums (0..255 per sample) + uint count | float3 colour + valid flag.

#define RS "RootConstants(num32BitConstants=4, b0), UAV(u11)"

cbuffer Constants : register(b0) { uint Reset; uint3 Pad; };
RWByteAddressBuffer CharColours : register(u11);

[RootSignature(RS)]
[numthreads(64, 1, 1)]
void main(uint id : SV_DispatchThreadID)
{
    if (id >= 256) return;
    uint o = id * 32;
    if (Reset != 0)
    {
        CharColours.Store4(o, uint4(0, 0, 0, 0));
        CharColours.Store4(o + 16, uint4(0, 0, 0, 0));
        return;
    }
    uint4 s = CharColours.Load4(o);
    if (s.w >= 8)
    {
        float3 sample = float3(s.xyz) / (255.0 * s.w);
        float4 current = asfloat(CharColours.Load4(o + 16));
        float3 colour = current.w > 0 ? lerp(current.rgb, sample, 0.15) : sample;
        CharColours.Store4(o + 16, asuint(float4(colour, 1)));
    }
    CharColours.Store4(o, uint4(0, 0, 0, 0));
}
