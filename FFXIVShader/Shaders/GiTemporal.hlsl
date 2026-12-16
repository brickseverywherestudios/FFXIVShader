// Ray-traced GI, pass 2 of 4: temporal accumulation (cs_6_5, entry "main"). Each pixel finds where its
// surface was last frame (re-projection with last frame's camera), checks it's the same surface (the
// distance it had then must match), and blends this frame's noisy sample into that history.
#include "GiCommon.hlsli"

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    bool even = (Frame & 1) == 0;           // even frames write A and read B; odd frames the reverse
    float dist = abs(GameDistance[id]);
    float4 current = RawGi[id];
    if (!IsSurface(dist))
    {
        if (even) { HistoryA[id] = current; InfoA[id] = float4(1e6, 0, 1, 0); }
        else      { HistoryB[id] = current; InfoB[id] = float4(1e6, 0, 1, 0); }
        LampVisOut[id] = float2(1, 0);
        return;
    }
    float3 pos = InvView3.xyz + ViewRayWorld((id + 0.5) / float2(Width, Height)) * dist;

    float4 result = current;
    float histLen = 1;
    float2 visNow = even ? InfoA[id].zw : InfoB[id].zw;  // this frame's lamp samples (Gi.hlsl)
    float2 vis = visNow;
    if (HistoryValid != 0)
    {
        float4 p1 = float4(pos, 1);
        float3 v = float3(dot(p1, PrevViewX), dot(p1, PrevViewY), dot(p1, PrevViewZ));
        if (v.z < -0.05)
        {
            float2 ndc = float2(v.x * P11 / -v.z, v.y * P22 / -v.z);
            if (all(abs(ndc) < 1))
            {
                int2 prev = min(int2(float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * float2(Width, Height)), int2(Width - 1, Height - 1));
                float4 info = even ? InfoB[prev] : InfoA[prev];
                float expected = length(pos - PrevCamPos);
                if (abs(info.x - expected) < 0.04 * expected + 0.1)      // same surface as last frame
                {
                    float4 history = even ? HistoryB[prev] : HistoryA[prev];
                    if (MaxHistory <= 256)
                    {
                        // Clamp to this frame's 5x5 neighbourhood (widened: GI samples are noisy) so a wrong
                        // or stale history can't drag in light/dark from elsewhere.
                        float4 lo = current, hi = current;
                        [unroll] for (int y = -2; y <= 2; y++)
                        [unroll] for (int x = -2; x <= 2; x++)
                        {
                            int2 p = clamp(int2(id) + int2(x, y), int2(0, 0), int2(Width - 1, Height - 1));
                            float4 c = RawGi[p];
                            lo = min(lo, c); hi = max(hi, c);
                        }
                        float4 pad = (hi - lo) * 0.25;
                        history = clamp(history, lo - pad, hi + pad);
                    }
                    histLen = min(info.y + 1, MaxHistory);
                    result = lerp(history, current, 1 / histLen);
                    vis = lerp(info.zw, visNow, 1 / histLen);
                }
            }
        }
    }
    if (even) { HistoryA[id] = result; InfoA[id] = float4(dist, histLen, vis); }
    else      { HistoryB[id] = result; InfoB[id] = float4(dist, histLen, vis); }
    LampVisOut[id] = vis;
}
