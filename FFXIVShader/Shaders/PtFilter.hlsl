// Path tracer, Phase 3: denoiser (cs_6_5, entry "main"). Layout: Render/Effects/PathTracerEffect.cs.
// An edge-aware "a-trous" blur of the path tracer's diffuse light, run 4 times with taps 1, 2, 4 and 8 pixels
// apart (a 5x5 kernel each time, so it reaches ~30 pixels). Light isn't blurred across depth or normal edges.
// How much it blurs depends on how many frames the pixel's average holds (DiffuseOut.a, PathTrace.hlsl): a pixel
// with a long history (camera still) is nearly left alone; a just-uncovered one (1 frame) is blurred fully.
// The history itself (AccDiffuseA/B) is never blurred: only the picture handed to the relight.
// Ping-pong: iteration 0 reads Main and writes Temp, 1 Temp -> Main, 2 Main -> Temp, 3 Temp -> Main.

#define RS "RootConstants(num32BitConstants=4, b0), DescriptorTable(SRV(t1, numDescriptors=2), UAV(u0, numDescriptors=2))"

cbuffer Pass : register(b0) { uint Width; uint Height; uint StepSize; uint Iteration; };

Texture2D<float> GameDistance : register(t1);   // camera distance; sky = 1e6; negative = character
Texture2D<float4> Normals : register(t2);       // gBuffers[0]: world normal WITH the normal map (what the light used), so
                                                // the blur keeps bumps and fabric folds
RWTexture2D<float4> Main : register(u0);        // DiffuseOut (shared with DX11): rgb light, a = frames averaged
RWTexture2D<float4> Temp : register(u1);

float4 Source(int2 p) { return (Iteration & 1) == 0 ? Main[p] : Temp[p]; }
void Write(int2 p, float4 v) { if ((Iteration & 1) == 0) Temp[p] = v; else Main[p] = v; }

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= Width || id.y >= Height) return;
    float4 c = Source(id);
    float dist = abs(GameDistance[id]);
    // Blur strength from the history length: 1 frame = full, ~12 frames = a third, 64+ = almost none.
    float spread = saturate(4.0 / max(c.a, 1));
    if (GameDistance[id] < 0) spread *= 0.5;                            // characters: keep their detail
    if (dist > 1e5 || spread < 0.03) { Write(id, c); return; }
    bool character = GameDistance[id] < 0;
    float3 n = Normals[id].rgb * 2 - 1;

    const float kernel[3] = { 3.0 / 8.0, 1.0 / 4.0, 1.0 / 16.0 };
    float3 sum = 0;
    float weight = 0;
    [unroll] for (int y = -2; y <= 2; y++)
    [unroll] for (int x = -2; x <= 2; x++)
    {
        int2 p = int2(id) + int2(x, y) * (int)StepSize;
        if (any(p < 0) || p.x >= (int)Width || p.y >= (int)Height) continue;
        float sd = GameDistance[p];
        float d = abs(sd);
        if (d > 1e5 || (sd < 0) != character) continue;                  // sky; character vs scenery
        float3 np = Normals[p].rgb * 2 - 1;
        float w = kernel[abs(x)] * kernel[abs(y)]
                * exp(-abs(d - dist) / (0.02 * dist + 0.05))              // depth edges
                * pow(saturate(dot(n, np)), 64);                          // normal edges (bumps too)
        if (x != 0 || y != 0) w *= spread;
        sum += Source(p).rgb * w;
        weight += w;
    }
    Write(id, float4(weight > 0 ? sum / weight : c.rgb, c.a));
}
