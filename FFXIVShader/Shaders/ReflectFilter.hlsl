// Ray-traced reflections, pass 3: roughness-aware blur (cs_6_5, entry "main"), then the final output.
// Glossy reflections are blurred over a radius growing with roughness, without crossing depth or
// normal edges or mixing very different roughness. Values are premultiplied (rgb * a, a); the output
// is the plain (rgb, a) the DX11 composite blends with.
#include "ReflectCommon.hlsli"

float4 Accumulated(int2 p) { return (Frame & 1) == 0 ? HistoryA[p] : HistoryB[p]; }

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    float rough = RoughTex[id];
    float4 sum = Accumulated(id);
    if (rough > 0.05)
    {
        float dist = abs(GameDistance[id]);
        float3 n = Normals[id].rgb * 2 - 1;
        float step = max(1, rough * 5);
        float weight = 1;
        [unroll] for (int y = -2; y <= 2; y++)
        [unroll] for (int x = -2; x <= 2; x++)
        {
            if (x == 0 && y == 0) continue;
            int2 p = int2(id) + int2(round(float2(x, y) * step));
            if (any(p < 0) || p.x >= (int)Width || p.y >= (int)Height) continue;
            float d = abs(GameDistance[p]);
            float3 np = Normals[p].rgb * 2 - 1;
            float w = exp(-0.25 * (x * x + y * y))
                    * exp(-abs(d - dist) / (0.02 * dist + 0.05))
                    * pow(saturate(dot(n, np)), 16)
                    * saturate(1 - abs(RoughTex[p] - rough) * 4);
            sum += Accumulated(p) * w;
            weight += w;
        }
        sum /= weight;
    }
    Output[id] = float4(sum.a > 1e-4 ? sum.rgb / sum.a : 0, sum.a);
}
