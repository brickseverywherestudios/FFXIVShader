// Ray-traced GI, pass 3 of 4: edge-aware "a-trous" denoise (cs_6_5, entry "main"), run 4 times with
// step sizes 1, 2, 4, 8. A 5x5 blur whose taps are spread StepSize pixels apart, weighted down across
// depth and normal edges so light doesn't bleed between surfaces. Iteration 0 reads the accumulated
// history; the others ping-pong between FilterA and FilterB; the last writes Output (shared with DX11).
#include "GiCommon.hlsli"

float4 Source(int2 p)
{
    if (Iteration == 0) return (Frame & 1) == 0 ? HistoryA[p] : HistoryB[p];
    return (Iteration & 1) ? FilterA[p] : FilterB[p];
}

void Write(int2 p, float4 v)
{
    if (Iteration == 3)            Output[p] = v;
    else if ((Iteration & 1) == 0) FilterA[p] = v;
    else                           FilterB[p] = v;
}

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    float dist = abs(GameDistance[id]);
    if (!IsSurface(dist)) { Write(id, float4(0, 0, 0, 1)); return; }
    float3 n = Normals[id].rgb * 2 - 1;

    const float kernel[3] = { 3.0 / 8.0, 1.0 / 4.0, 1.0 / 16.0 };
    float4 sum = 0;
    float weight = 0;
    [unroll] for (int y = -2; y <= 2; y++)
    [unroll] for (int x = -2; x <= 2; x++)
    {
        int2 p = int2(id) + int2(x, y) * (int)StepSize;
        if (any(p < 0) || p.x >= (int)Width || p.y >= (int)Height) continue;
        float d = abs(GameDistance[p]);
        if (!IsSurface(d)) continue;
        float3 np = Normals[p].rgb * 2 - 1;
        float w = kernel[abs(x)] * kernel[abs(y)]
                * exp(-abs(d - dist) / (0.03 * dist + 0.05))          // depth edges
                * pow(saturate(dot(n, np)), 16);                       // normal edges
        sum += Source(p) * w;
        weight += w;
    }
    Write(id, weight > 0 ? sum / weight : Source(id));
}
