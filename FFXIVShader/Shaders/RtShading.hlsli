// Shared hit shading for ray-traced effects (reflections, GI). The including shader must declare, before
// including this file: the cbuffer fields P11, P22, Width, Height, ViewX/ViewY/ViewZ (world -> view),
// SunStrength, AmbientStrength, LightCount, LocalLightStrength, EmissiveStrength, Flags; and the
// resources GameDistance, Scene, SunInfo, Lights (see Reflect.hlsl / GiCommon.hlsli). Needs RtCommon.hlsli.

#ifndef FLAG_LIGHT_SHADOWS
#define FLAG_LIGHT_SHADOWS 4
#endif

static const float SkyDistance = 1e5;

RWByteAddressBuffer CharColours : register(u11);   // learned character colours (Shaders/CharResolve.hlsl)

// Our posed character at this game pixel? Traces the camera ray against the character only and checks
// that it lands where the game drew the pixel (finds which of its meshes it is).
bool CharacterPixel(float3 camPos, float3 dir, float dist, out uint mesh)
{
    mesh = 0;
    RayDesc r;
    r.Origin = camPos;
    r.Direction = dir;
    r.TMin = max(dist * 0.9 - 0.3, 0.02);
    r.TMax = dist * 1.1 + 0.3;
    RayQuery<RAY_FLAG_FORCE_OPAQUE> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, MaskCharacter, r);
    while (q.Proceed()) { }
    if (q.CommittedStatus() != COMMITTED_TRIANGLE_HIT) return false;
    if (abs(q.CommittedRayT() - dist) > 0.03 * dist + 0.08) return false;
    mesh = q.CommittedGeometryIndex();
    return true;
}

// Add one sample of the game's surface colour (gBuffers[2], stored as its square root) to a character mesh.
void LearnCharacterColour(uint mesh, float3 albedoSrgb)
{
    if (mesh >= 256) return;
    uint3 v = (uint3)(saturate(albedoSrgb * albedoSrgb) * 255 + 0.5);   // gBuffers[2] holds the square root
    uint o = mesh * 32, unused;
    CharColours.InterlockedAdd(o, v.r, unused);
    CharColours.InterlockedAdd(o + 4, v.g, unused);
    CharColours.InterlockedAdd(o + 8, v.b, unused);
    CharColours.InterlockedAdd(o + 12, 1, unused);
}

float3 CharacterColour(uint mesh)
{
    float4 c = asfloat(CharColours.Load4(min(mesh, 255) * 32 + 16));
    return c.w > 0 ? c.rgb : float3(0.3, 0.3, 0.3);   // until learned: neutral grey
}

float3 ViewRayWorld(float2 uv)
{
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    float3 d = normalize(float3(ndc.x / P11, ndc.y / P22, -1));
    return normalize(d.x * InvView0.xyz + d.y * InvView1.xyz + d.z * InvView2.xyz);
}

// World position -> (screen uv, pixel, distance from camera). False if behind the camera or off-screen.
bool Project(float3 p, out float2 uv, out int2 pixel, out float dist)
{
    float4 p1 = float4(p, 1);
    float3 v = float3(dot(p1, ViewX), dot(p1, ViewY), dot(p1, ViewZ));
    dist = length(v);
    uv = 0;
    pixel = 0;
    if (v.z > -0.05) return false;
    float2 ndc = float2(v.x * P11 / -v.z, v.y * P22 / -v.z);
    if (any(abs(ndc) > 1)) return false;
    uv = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
    pixel = min(int2(uv * float2(Width, Height)), int2(Width - 1, Height - 1));
    return true;
}

// Average colour of the visible sky (16 probes across the upper screen); scene average if no sky is visible.
float3 SkyColour()
{
    // GI passes a remembered sky colour next to the sun direction (2x1); elsewhere this reads 0 (1x1 texture).
    float4 remembered = SunInfo[int2(1, 0)];
    if (remembered.w > 0.5) return remembered.rgb;
    float3 sky = 0, total = 0; float n = 0;
    [unroll] for (int i = 0; i < 16; i++)
    {
        int2 px = int2((i % 4 + 0.5) / 4 * Width, (i / 4 + 0.5) / 4 * Height * 0.5);
        float3 c = Scene[px].rgb;
        total += c;
        if (GameDistance[px] > SkyDistance) { sky += c; n += 1; }
    }
    return n > 0 ? sky / n : total / 16;
}

float Luma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

// True if nothing blocks the segment (leaf cut-outs let light through).
bool Unoccluded(float3 origin, float3 dir, float len)
{
    RayDesc r;
    r.Origin = origin;
    r.Direction = dir;
    r.TMin = 0.01;
    r.TMax = len;
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    q.TraceRayInline(World, RAY_FLAG_NONE, 0xFF, r);
    TRACE_WITH_CUTOUTS(q)
    return q.CommittedStatus() == COMMITTED_NOTHING;
}

// Our own shading of a hit: texture * tint, lit by sky, sun and local lights (with shadow rays), plus glow.
float3 ShadeTraced(RayQuery<RAY_FLAG_NONE> q, float3 hit, float3 rayDir, float3 sky)
{
    TriangleRef tr;
    COMMITTED_REF(q, tr)
    TriangleData td = FetchTriangle(tr);
    float3 albedo = pow(SampleMaterial(td.Material, td.Uv).rgb, 2.2);   // texture is sRGB-encoded
    float3 emissive = 0;
    int charMesh = CharacterMesh(td.Material);
    if (charMesh >= 0) albedo = CharacterColour(charMesh);
    else if (td.Material >= 0)
    {
        MaterialGpu m = Materials[td.Material];
        albedo *= m.Diffuse;
        emissive = m.Emissive;
    }
    float3 geometric;
    float3 n = ShadingNormal(td, (float3x3)q.CommittedObjectToWorld3x4(), rayDir, geometric);   // smooth, facing the ray
    float3 origin = hit + geometric * 0.05;

    float3 light = sky * AmbientStrength;
    float4 s = SunInfo[int2(0, 0)];
    float ndl = s.w > 0 ? saturate(dot(n, s.xyz)) : 0;
    if (ndl > 0 && Unoccluded(origin, s.xyz, 1000))
    {
        // GI passes the sun's irradiance from the sky model as texel 2 (w = 1); elsewhere this reads 0.
        float4 sunLight = SunInfo[int2(2, 0)];
        light += (sunLight.w > 0.5 ? sunLight.rgb / 3.14159265 : sky * SunStrength * float3(1.0, 0.93, 0.82)) * ndl;
    }

    for (uint i = 0; i < LightCount; i++)
    {
        GpuLight l = Lights[i];
        float3 toLight = l.Position - hit;
        float d2 = dot(toLight, toLight);
        if (d2 >= l.Range * l.Range) continue;
        float d = sqrt(d2);
        float3 dir = toLight / max(d, 1e-3);
        float att = pow(saturate(1 - d / l.Range), l.FalloffPower) * saturate(dot(n, dir));
        if (att < 1e-3) continue;
        if ((Flags & FLAG_LIGHT_SHADOWS) != 0 && !Unoccluded(origin, dir, max(d - 0.15, 0.01))) continue;
        light += l.Color * att * LocalLightStrength;
    }
    return albedo * light + emissive * EmissiveStrength;
}

