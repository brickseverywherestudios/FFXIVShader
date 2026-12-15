// Ray-traced sun shadows, pass 2 of 3: temporal accumulation. Re-projects each surface to where it was
// last frame, checks it's the same surface (distance), clamps the history to this frame's 3x3
// neighbourhood (moving shadows don't smear) and blends.
#include "RtShadowCommon.hlsli"

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    bool even = (Frame & 1) == 0;
    float dist = abs(GameDistance[id]);
    float current = Raw[id];
    float result = current, histLen = 1;
    if (IsSurface(dist) && HistoryValid != 0)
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
                float2 h = even ? HistoryB[prev] : HistoryA[prev];
                float expected = length(pos - PrevCamPos);
                if (abs(h.y - expected) < 0.04 * expected + 0.1)
                {
                    float lo = current, hi = current;
                    [unroll] for (int y = -1; y <= 1; y++)
                    [unroll] for (int x = -1; x <= 1; x++)
                    {
                        int2 p = clamp(int2(id) + int2(x, y), int2(0, 0), int2(Width - 1, Height - 1));
                        lo = min(lo, Raw[p]); hi = max(hi, Raw[p]);
                    }
                    float history = MaxHistory > 64 ? h.x : clamp(h.x, lo, hi);   // photo mode: no clamp
                    result = lerp(history, current, 1 / MaxHistory);
                }
            }
        }
    }
    if (even) HistoryA[id] = float2(result, dist); else HistoryB[id] = float2(result, dist);
}
