// Ray-traced sun shadows, pass 3 of 3: edge-aware blur (a-trous, step 1 then 2) to clean the penumbra
// noise without blurring across depth/normal edges. The last iteration combines with the game's mask
// (always on character pixels; everywhere if "keep the game's shadows") and writes the shared output.
#include "RtShadowCommon.hlsli"

float Source(int2 p)
{
    if (Iteration == 0) return ((Frame & 1) == 0 ? HistoryA[p] : HistoryB[p]).x;
    return FilterA[p];
}

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    float signedDist = GameDistance[id];
    float dist = abs(signedDist);
    float result;
    if (!IsSurface(dist)) result = 1;
    else
    {
        float3 n = Normals[id].rgb * 2 - 1;
        const float kernel[3] = { 3.0 / 8.0, 1.0 / 4.0, 1.0 / 16.0 };
        float sum = 0, weight = 0;
        [unroll] for (int y = -2; y <= 2; y++)
        [unroll] for (int x = -2; x <= 2; x++)
        {
            int2 p = int2(id) + int2(x, y) * (int)StepSize;
            if (any(p < 0) || p.x >= (int)Width || p.y >= (int)Height) continue;
            float d = abs(GameDistance[p]);
            if (!IsSurface(d)) continue;
            float3 np = Normals[p].rgb * 2 - 1;
            float w = kernel[abs(x)] * kernel[abs(y)] * exp(-abs(d - dist) / (0.02 * dist + 0.03)) * pow(saturate(dot(n, np)), 32);
            sum += Source(p) * w;
            weight += w;
        }
        result = weight > 0 ? sum / weight : Source(id);
    }
    if (Iteration == 0) { FilterA[id] = result; return; }

    float game = GameMask[id].r;
    bool character = signedDist < 0;
    float ours = lerp(game, result, Strength);
    if (character || (Flags & FlagKeepGame) != 0) ours = min(ours, game);
    Output[id] = float4(ours, ours, ours, 1);
}
