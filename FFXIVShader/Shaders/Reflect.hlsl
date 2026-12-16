// Ray-traced reflections (cs_6_5, entry "main"). Hybrid:
//  - the game's G-buffer gives each pixel's world position (camera + view ray * distance) and normal;
//  - a mirror ray is traced against OUR captured world (so it finds things off-screen too; leaf and
//    cloth cut-outs are tested against their textures);
//  - hits the game rendered on screen use the game's own HDR colour (exact); everything else is shaded
//    by us: material texture and tint, skylight, the sun and the game's local lights (each with a
//    ray-traced shadow ray), plus material glow. Misses reflect the sky;
//  - near the screen edge the two blend smoothly, and our shading's brightness is matched to the
//    game's automatically (statistics gathered on the GPU, resolved by ReflectResolve.hlsl);
//  - strength follows Fresnel (faint looking straight down, strong at grazing angles).
// Output: rgb = reflected colour, a = blend weight (composited in DX11 as scene*(1-a) + rgb*a).

#include "ReflectCommon.hlsli"

// ---- small procedural noise for puddles and ripples
float Hash2(float2 p) { p = frac(p * float2(123.34, 456.21)); p += dot(p, p + 45.32); return frac(p.x * p.y); }
float Noise2(float2 p)
{
    float2 i = floor(p), f = frac(p);
    float2 u = f * f * (3 - 2 * f);
    return lerp(lerp(Hash2(i), Hash2(i + float2(1, 0)), u.x), lerp(Hash2(i + float2(0, 1)), Hash2(i + float2(1, 1)), u.x), u.y);
}
float Fbm2(float2 p) { return Noise2(p) * 0.55 + Noise2(p * 2.1 + 17.3) * 0.3 + Noise2(p * 4.3 + 41.7) * 0.15; }

// Gently moving water: a slightly tilted normal from two scrolling noise layers (+ rain ripples).
float3 WaterNormal(float2 xz, float rough)
{
    float e = 0.05;
    float2 a = xz * 0.35 + Time * float2(0.05, 0.03), b = xz * 0.9 - Time * float2(0.04, 0.07);
    float h0 = Noise2(a) + Noise2(b) * 0.5;
    float hx = Noise2(a + float2(e, 0)) + Noise2(b + float2(e * 2.6, 0)) * 0.5;
    float hz = Noise2(a + float2(0, e)) + Noise2(b + float2(0, e * 2.6)) * 0.5;
    float2 g = float2(hx - h0, hz - h0) / e;
    return normalize(float3(-g.x * rough, 1, -g.y * rough));
}

// Trace a reflection ray and colour it (the game's own colour where it rendered the spot, else ours).
float3 ReflectedColour(uint2 id, float3 origin, float3 r)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = r;
    ray.TMin = 0.02;
    ray.TMax = MaxDistance;
    RayQuery<RAY_FLAG_NONE> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, 0xFF, ray);
    TRACE_WITH_CUTOUTS(q)

    float3 sky = SkyColour();
    float scale = AutoScale();
    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        float3 hit = ray.Origin + r * q.CommittedRayT();
        float2 uv; int2 px; float camDist;
        bool onScreen = Project(hit, uv, px, camDist) && abs(abs(GameDistance[px]) - camDist) < 0.03 * camDist + 0.15;
        if (onScreen && (Flags & FlagForceTraced) == 0)
        {
            // The game rendered this spot: use its colour, fading to ours near the screen edge.
            float3 game = Scene[px].rgb;
            float edge = min(min(uv.x, 1 - uv.x), min(uv.y, 1 - uv.y));
            float w = SeamWidth > 0 ? smoothstep(0, SeamWidth, edge) : 1;
            bool sample = (Flags & FlagAutoMatch) != 0 && edge > SeamWidth && (id.x % 8) == 0 && (id.y % 8) == 0;
            float3 colour = game;
            if (w < 1 || sample)
            {
                float3 ours = ShadeTraced(q, hit, r, sky);
                colour = lerp(ours * scale, game, w);
                if (sample)
                {
                    // Same surface, both shadings: accumulate brightness for the automatic match.
                    Stats.InterlockedAdd(0, (uint)(min(Luma(game), 16) * 1024));
                    Stats.InterlockedAdd(4, (uint)(min(Luma(ours), 16) * 1024));
                    Stats.InterlockedAdd(8, 1);
                }
            }
            return colour;
        }
        return ShadeTraced(q, hit, r, sky) * scale;              // hidden or off-screen: ours
    }
    // Missed everything: the sky. Exact if that part of the sky is on screen.
    float2 uv; int2 px; float camDist;
    return (Project(InvView3.xyz + r * 5000, uv, px, camDist) && GameDistance[px] > SkyDistance)
        ? Scene[px].rgb : sky * SkyBrightness;
}

// Nearest water surface along the camera ray in front of the game's surface (water isn't in the
// G-buffer: the game draws it afterwards). Negative = none.
float WaterAlong(float3 dir, float maxT)
{
    if (WaterStrength <= 0) return -1;
    RayDesc ray;
    ray.Origin = InvView3.xyz;
    ray.Direction = dir;
    ray.TMin = 0.05;
    ray.TMax = maxT;
    RayQuery<RAY_FLAG_CULL_OPAQUE> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, MaskWorld, ray);
    while (q.Proceed())
    {
        TriangleRef cand;
        cand.FirstGeom = q.CandidateInstanceContributionToHitGroupIndex();
        cand.GeomIndex = q.CandidateGeometryIndex();
        cand.Primitive = q.CandidatePrimitiveIndex();
        cand.Bary = q.CandidateTriangleBarycentrics();
        if (IsWaterMaterial(FetchTriangle(cand).Material)) q.CommitNonOpaqueTriangleHit();
    }
    return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? q.CommittedRayT() : -1;
}

// GGX: sample a microfacet normal for roughness alpha (visible normals, Heitz 2018).
float3 SampleGgx(float3 n, float3 v, float alpha, float2 u)
{
    float3 t1 = normalize(abs(n.y) < 0.99 ? cross(n, float3(0, 1, 0)) : cross(n, float3(1, 0, 0)));
    float3 t2 = cross(n, t1);
    float3 vl = float3(dot(v, t1), dot(v, t2), dot(v, n));              // view in tangent space
    float3 vh = normalize(float3(alpha * vl.x, alpha * vl.y, vl.z));
    float lensq = vh.x * vh.x + vh.y * vh.y;
    float3 T1 = lensq > 0 ? float3(-vh.y, vh.x, 0) / sqrt(lensq) : float3(1, 0, 0);
    float3 T2 = cross(vh, T1);
    float r = sqrt(u.x), phi = 6.2831853 * u.y;
    float p1 = r * cos(phi), p2 = r * sin(phi);
    float s = 0.5 * (1 + vh.z);
    p2 = (1 - s) * sqrt(1 - p1 * p1) + s * p2;
    float3 nh = p1 * T1 + p2 * T2 + sqrt(max(0, 1 - p1 * p1 - p2 * p2)) * vh;
    float3 hl = normalize(float3(alpha * nh.x, alpha * nh.y, max(0, nh.z)));
    return normalize(hl.x * t1 + hl.y * t2 + hl.z * n);
}

void WriteRaw(uint2 id, float3 colour, float a, float rough)
{
    Raw[id] = float4(colour * a, a);          // premultiplied: blends linearly over time and space
    RoughTex[id] = rough;
}

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Width || id.y >= (uint)Height) return;
    WriteRaw(id, 0, 0, 0);

    float signedDist = GameDistance[id];
    float dist = abs(signedDist);
    bool sky = dist > SkyDistance;
    float3 dir = ViewRayWorld((id + 0.5) / float2(Width, Height));

    // Water surfaces (lakes, rivers, sea): a rippling mirror with water's Fresnel.
    float tw = WaterAlong(dir, sky ? MaxDistance : dist + 0.3);
    if (tw > 0)
    {
        float3 wp = InvView3.xyz + dir * tw;
        float3 wn = WaterNormal(wp.xz, 0.04 + Rain * 0.12);
        if (dot(wn, -dir) < 0.02) wn = float3(0, 1, 0);
        float cosW = saturate(dot(-dir, wn));
        float fw = 0.02 + 0.98 * pow(1 - cosW, 5);
        float3 col = ReflectedColour(id, wp + float3(0, 0.05, 0), reflect(dir, wn));
        if ((Flags & FlagDebugWater) != 0) { col = float3(1, 0, 1); fw = 0.6; }
        WriteRaw(id, col, saturate(fw * WaterStrength), 0);
        return;
    }
    if (sky) return;                                              // sky: no reflection

    // Characters don't get reflections on themselves (hair, skin). Detect by the mask and, more
    // reliably, by tracing our posed character; sample its colours while at it (every 4th pixel).
    bool character = signedDist < 0;
    uint mesh;
    if ((Flags & FlagCharacter) != 0 && CharacterPixel(InvView3.xyz, dir, dist, mesh))
    {
        character = true;
        if ((id.x % 4) == 0 && (id.y % 4) == 0) LearnCharacterColour(mesh, Albedo[id].rgb);
    }
    if (character) return;

    float3 n = normalize(Normals[id].rgb * 2 - 1);
    float3 pos = InvView3.xyz + dir * dist;
    float rough = (Flags & FlagGlossy) != 0 ? Roughness(id) : 0;
    if ((Flags & FlagDebugRough) != 0) { WriteRaw(id, rough.xxx * 4, 1, 0); return; }

    // Rain: up-facing ground gets wet (darker, glossier) and flat spots collect puddles (mirrors).
    float wet = Wetness * smoothstep(0.55, 0.9, n.y);
    float puddle = 0;
    if (wet > 0 && PuddleAmount > 0)
    {
        float field = Fbm2(pos.xz * 0.12);
        puddle = smoothstep(1 - PuddleAmount * 0.55, 1 - PuddleAmount * 0.55 + 0.08, field) * saturate(wet * 1.5) * smoothstep(0.9, 0.97, n.y);
    }
    float darken = 1 - 0.4 * wet * (1 - puddle);                  // wet surfaces look darker
    rough = lerp(rough, rough * 0.35, wet) * (1 - puddle);        // water film makes surfaces glossier

    float mask = FloorsOnly > 0.5 ? smoothstep(0.6, 0.9, n.y) : 1;
    float3 rn = puddle > 0.01 ? normalize(lerp(n, WaterNormal(pos.xz * 3, 0.02 + Rain * 0.1), puddle)) : n;

    // Glossy: reflect about a GGX microfacet normal (random per pixel and frame; averaged over time).
    float3 h = rn;
    if (rough > 0.02)
    {
        float r1 = frac(52.9829189 * frac(dot(float2(id) + (Frame % 64) * 5.588238, float2(0.06711056, 0.00583715))));
        float r2 = frac(r1 * 0.618034 + (Frame % 64) * 0.7548777 + Hash2(float2(id)) );
        h = SampleGgx(rn, -dir, max(rough * rough, 0.002), float2(r1, r2));
    }
    float3 r = reflect(dir, h);
    if (dot(r, rn) <= 0) r = reflect(dir, rn);                    // below the surface: fall back to the mirror

    float vh = saturate(dot(-dir, h));
    float schlick = pow(1 - vh, 5);
    float roughFade = 1 - smoothstep(0.55, 0.9, rough);            // very rough: the game's lighting covers it
    float weight = saturate(Strength * mask * (F0 + (1 - F0) * schlick) * roughFade);
    float water = 0.02 + 0.98 * schlick;
    weight = max(weight, max(wet * water * 0.45, puddle * water * WaterStrength));
    if (weight < 0.002 && darken > 0.999) return;

    float3 colour = weight >= 0.002 ? ReflectedColour(id, pos - dir * (dist * 0.004) + rn * (0.05 + dist * 0.001), r) : 0;
    // The composite blends scene*(1-a) + rgb*a; fold the darkening in: scene*darken*(1-w) + colour*w.
    float a = 1 - darken * (1 - weight);
    WriteRaw(id, a > 1e-4 ? colour * weight / a : 0, a, rough);
}
