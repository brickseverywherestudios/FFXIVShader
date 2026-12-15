// Ray-traced reflections, pass 2: temporal accumulation for glossy pixels (cs_6_5, entry "main").
// Rough surfaces sample a different direction every frame; this averages them over time: re-project
// the surface to last frame, check it's the same surface (distance), clamp the history to this frame's
// 3x3 neighbourhood (no smearing), blend. Mirror-like pixels (roughness ~0) are passed straight through.
// HistoryValid = 0 (no history) or the longest history allowed in frames.
#include "ReflectCommon.hlsli"

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    bool even = (Frame & 1) == 0;
    float4 current = Raw[id];
    float rough = RoughTex[id];
    float dist = abs(GameDistance[id]);
    float4 result = current;
    float histLen = 1;
    if (rough > 0.03 && HistoryValid != 0 && dist < SkyDistance)
    {
        float3 pos = InvView3.xyz + ViewRayWorld((id + 0.5) / float2(Width, Height)) * dist;
        float4 p1 = float4(pos, 1);
        float3 v = float3(dot(p1, PrevViewX), dot(p1, PrevViewY), dot(p1, PrevViewZ));
        if (v.z < -0.05)
        {
            float2 ndc = float2(v.x * P11 / -v.z, v.y * P22 / -v.z);
            if (all(abs(ndc) < 1))
            {
                int2 prev = min(int2(float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * float2(Width, Height)), int2(Width - 1, Height - 1));
                float2 info = even ? InfoB[prev] : InfoA[prev];
                float expected = length(pos - PrevCamPos);
                if (abs(info.x - expected) < 0.04 * expected + 0.1)
                {
                    float4 lo = current, hi = current;
                    [unroll] for (int y = -1; y <= 1; y++)
                    [unroll] for (int x = -1; x <= 1; x++)
                    {
                        int2 p = clamp(int2(id) + int2(x, y), int2(0, 0), int2(Width - 1, Height - 1));
                        lo = min(lo, Raw[p]); hi = max(hi, Raw[p]);
                    }
                    float4 history = even ? HistoryB[prev] : HistoryA[prev];
                    if (HistoryValid <= 64) history = clamp(history, lo, hi);     // photo mode: no clamp
                    float maxLen = min(lerp(2.0, 24.0, saturate((rough - 0.03) * 3)) * (HistoryValid > 64 ? 32 : 1), (float)HistoryValid);
                    histLen = min(info.y + 1, max(maxLen, 1));
                    result = lerp(history, current, 1 / histLen);
                }
            }
        }
    }
    if (even) { HistoryA[id] = result; InfoA[id] = float2(dist, histLen); }
    else      { HistoryB[id] = result; InfoB[id] = float2(dist, histLen); }
}
