// Automatic brightness match for ray-traced reflections (cs_6_5, entry "main"), run once per frame
// before Reflect.hlsl. Reflect.hlsl accumulated, for a sparse grid of pixels whose reflection hit is
// visible on screen, the game's brightness and our shading's brightness of the same surface. This
// turns their ratio into a smoothly adjusted scale for our shading, then clears the sums.
// Same root signature as Reflect.hlsl (only u1 is used).

#define RS "CBV(b0), SRV(t0), DescriptorTable(SRV(t1, numDescriptors=4), UAV(u0)), " \
           "SRV(t5), SRV(t6), SRV(t7), SRV(t8), SRV(t9), SRV(t10), SRV(t11), UAV(u1)"

RWByteAddressBuffer Stats : register(u1);

[RootSignature(RS)]
[numthreads(1, 1, 1)]
void main()
{
    uint game = Stats.Load(0);
    uint ours = Stats.Load(4);
    uint count = Stats.Load(8);
    float scale = asfloat(Stats.Load(12));
    if (!(scale > 0.01 && scale < 100)) scale = 1;
    if (count > 50 && ours > 0)
        scale = lerp(scale, clamp((float)game / (float)ours, 0.05, 20.0), 0.1);   // ease towards the measured ratio
    Stats.Store3(0, uint3(0, 0, 0));
    Stats.Store(12, asuint(scale));
}
