// Shared ray-tracing data and helpers for the captured world (layout: Render/Scene/WorldAccel.cs).
// Root signature slots: t0 = scene TLAS (root SRV), t5..t10 = the pools below, t13..t15 = the character
// (root SRVs). The character (Render/Scene/CharacterScene.cs) is one instance with mask 0x04 whose
// InstanceContributionToHitGroupIndex is CharacterFlag; its vertices are this frame's skinned world positions.

struct GeomInfo { uint IndexOffset; uint VertexOffset; int Material; uint Pad; };
struct MaterialGpu
{
    uint TexOffset; uint Width; uint Height; float AlphaThreshold;
    float3 Diffuse; uint Flags;      // g_DiffuseColor tint; Flags bit 0 = water surface
    float3 Emissive; float Fetch;    // g_EmissiveColor glow; water: metres the wind blows over it
    uint Surface; uint SurfaceSize;  // r, g = bumps, b = roughness, a = tint of the shine. Sizes: width | height << 16, 0 = none
    uint Colour2; uint Colour2Size;  // second layer, painted over the first by the vertices' alpha
    uint Surface2; uint Surface2Size; float2 Bumpiness;
    float3 Diffuse2; uint Glow;      // Glow: place + 1 of the glow picture (size of the colour picture); 0 = none
    float4 ColourScale; float4 SurfaceScale;   // how often the pictures repeat: first layer xy, second zw
};

RaytracingAccelerationStructure World : register(t0);
StructuredBuffer<uint> PoolIndices : register(t5);       // model-local vertex indices, all models concatenated
StructuredBuffer<float4> PoolUvs : register(t6);         // 2 per vertex: uv, smooth normal (octahedral; (2, 2) = none); second uv, share of the second layer, 0
StructuredBuffer<float3> PoolPositions : register(t7);   // model space
StructuredBuffer<GeomInfo> Geoms : register(t8);         // one per mesh
StructuredBuffer<MaterialGpu> Materials : register(t9);
ByteAddressBuffer TexturePool : register(t10);           // BGRA8 texels, every texture back to back
StructuredBuffer<uint> CharIndices : register(t13);      // character triangles (indices into CharPositions)
StructuredBuffer<float3> CharPositions : register(t14);  // character vertices this frame, world space
StructuredBuffer<uint> CharMeshStart : register(t15);    // first index of each character mesh; top bit = hair

StructuredBuffer<float4> CharCorners : register(t24);    // per triangle corner: uv, strand direction along the two edges
// Everyone else (Render/Scene/CrowdScene.cs): instance mask 0x10, contribution = CrowdFlag | first mesh.
struct CrowdMesh { uint IndexStart; uint VertexFirst; uint TexAt; uint TexSize; uint Flags; uint Pad; };   // Flags: flat colour, hair << 31
StructuredBuffer<CrowdMesh> CrowdMeshes : register(t33);
StructuredBuffer<uint> CrowdIndices : register(t34);
StructuredBuffer<float3> CrowdPositions : register(t35);  // this frame, world space
StructuredBuffer<float2> CrowdUvs : register(t36);
ByteAddressBuffer CrowdTextures : register(t37);          // BGRA, colour as its square root
static const uint CrowdFlag = 0x200000;

ByteAddressBuffer CharTextures : register(t25);          // real colours per mesh (layout: CharacterTextures.Pack)

static const uint CharacterFlag = 0x800000;
static const uint StrandFlag = 0x400000;            // hair strands (Render/Scene/StrandHair.cs), instance mask 0x08
static const uint MaskStrands = 0x08;
static const uint MaskCharacter = 0x04;
static const uint MaskWorld = 0x03;
static const uint MaskCrowd = 0x10;
static const uint MaskSolid = 0x17;        // all of the above but our strands

// Character hits report Material = -2 - (character mesh index); see CharacterMesh().
int CharacterMesh(int material) { return material <= -2 && material > -1000 ? -2 - material : -1; }
int CrowdMeshOf(int material) { return material <= -1000 ? -1000 - material : -1; }   // ... everyone else's -1000 - mesh

float4 CrowdColour(uint mesh, float2 uv)
{
    CrowdMesh m = CrowdMeshes[mesh];
    uint c = m.Flags | 0xFF000000;
    if (m.TexSize != 0)
    {
        int2 size = int2(m.TexSize & 0xFFFF, m.TexSize >> 16), p = ((int2)floor(uv * size) % size + size) % size;
        c = CrowdTextures.Load((m.TexAt + p.y * size.x + p.x) * 4);
    }
    float4 t = float4((c >> 16) & 0xFF, (c >> 8) & 0xFF, c & 0xFF, c >> 24) / 255.0;
    t.rgb *= t.rgb;
    return t;
}
bool CrowdIsHair(uint mesh) { return (CrowdMeshes[mesh].Flags >> 31) != 0; }

uint CharacterFirstIndex(uint mesh) { return CharMeshStart[mesh] & 0x1FFFFFFF; }
bool CharacterIsFur(uint mesh) { return (CharMeshStart[mesh] & 0x40000000) != 0; }   // a tail
bool CharacterIsHair(uint mesh) { return (CharMeshStart[mesh] >> 31) != 0; }

// The triangle a ray hit: instance contribution = first mesh of its model, geometry index = which mesh.
struct TriangleRef { uint FirstGeom; uint GeomIndex; uint Primitive; float2 Bary; };

struct TriangleData
{
    float2 Uv;
    float3 NormalObject;   // geometric normal, model space (unnormalised winding as stored)
    float3 ShadingObject;  // smooth normal (the model's vertex normals, interpolated), model space; 0 if none
    int Material;
    float2 Uv2; float Second;                  // scenery: second uv, share of the second layer
    float3 AlongU; float3 AlongV;              // scenery: right and up in the picture, model space (for bumps)
};

float3 OctDecode(float2 e)
{
    float3 n = float3(e.x, e.y, 1 - abs(e.x) - abs(e.y));
    if (n.z < 0) n.xy = (1 - abs(n.yx)) * float2(n.x >= 0 ? 1 : -1, n.y >= 0 ? 1 : -1);
    return normalize(n);
}

// The normal to light a hit with: the smooth one, facing the side the ray came from (the geometric normal
// decides the side), or the triangle's own where the model has none or they disagree badly.
float3 ShadingNormal(TriangleData td, float3x3 toWorld, float3 rayDir, out float3 geometric)
{
    geometric = normalize(mul(toWorld, td.NormalObject));
    if (dot(geometric, rayDir) > 0) geometric = -geometric;
    if (dot(td.ShadingObject, td.ShadingObject) < 1e-6) return geometric;
    float3 n = normalize(mul(toWorld, td.ShadingObject));
    if (dot(n, geometric) < 0) n = -n;
    return dot(n, geometric) > 0.2 ? n : geometric;
}

bool IsCrowd(uint contribution) { return (contribution & 0xE00000) == CrowdFlag; }

void CrowdCorners(TriangleRef t, out float3 c0, out float3 c1, out float3 c2, out float2 uv)
{
    CrowdMesh m = CrowdMeshes[(t.FirstGeom & 0x1FFFFF) + t.GeomIndex];
    uint b = m.IndexStart + t.Primitive * 3;
    uint i0 = CrowdIndices[b] + m.VertexFirst, i1 = CrowdIndices[b + 1] + m.VertexFirst, i2 = CrowdIndices[b + 2] + m.VertexFirst;
    c0 = CrowdPositions[i0]; c1 = CrowdPositions[i1]; c2 = CrowdPositions[i2];
    uv = CrowdUvs[i0] * (1 - t.Bary.x - t.Bary.y) + CrowdUvs[i1] * t.Bary.x + CrowdUvs[i2] * t.Bary.y;
}

TriangleData FetchTriangle(TriangleRef t)
{
    if (IsCrowd(t.FirstGeom))
    {
        TriangleData o = (TriangleData)0;
        float3 o0, o1, o2;
        CrowdCorners(t, o0, o1, o2, o.Uv);
        o.NormalObject = cross(o1 - o0, o2 - o0);
        o.ShadingObject = 0;
        o.Material = -1000 - (int)((t.FirstGeom & 0x1FFFFF) + t.GeomIndex);
        return o;
    }
    if ((t.FirstGeom & CharacterFlag) != 0)
    {
        uint b = CharacterFirstIndex(t.GeomIndex) + t.Primitive * 3;
        float3 c0 = CharPositions[CharIndices[b]], c1 = CharPositions[CharIndices[b + 1]], c2 = CharPositions[CharIndices[b + 2]];
        TriangleData cd = (TriangleData)0;
        cd.Uv = CharCorners[b].xy * (1 - t.Bary.x - t.Bary.y) + CharCorners[b + 1].xy * t.Bary.x + CharCorners[b + 2].xy * t.Bary.y;
        cd.NormalObject = cross(c1 - c0, c2 - c0);   // identity instance transform: already world space
        cd.ShadingObject = 0;
        cd.Material = -2 - (int)t.GeomIndex;
        return cd;
    }
    GeomInfo g = Geoms[t.FirstGeom + t.GeomIndex];
    uint i0 = PoolIndices[g.IndexOffset + t.Primitive * 3 + 0] + g.VertexOffset;
    uint i1 = PoolIndices[g.IndexOffset + t.Primitive * 3 + 1] + g.VertexOffset;
    uint i2 = PoolIndices[g.IndexOffset + t.Primitive * 3 + 2] + g.VertexOffset;
    float w0 = 1 - t.Bary.x - t.Bary.y;
    TriangleData d;
    float4 u0 = PoolUvs[i0 * 2], u1 = PoolUvs[i1 * 2], u2 = PoolUvs[i2 * 2];
    float4 more = PoolUvs[i0 * 2 + 1] * w0 + PoolUvs[i1 * 2 + 1] * t.Bary.x + PoolUvs[i2 * 2 + 1] * t.Bary.y;
    d.Uv2 = more.xy;
    d.Second = more.z;
    d.Uv = u0.xy * w0 + u1.xy * t.Bary.x + u2.xy * t.Bary.y;
    d.ShadingObject = 0;
    if (u0.z < 1.5 && u1.z < 1.5 && u2.z < 1.5)
        d.ShadingObject = OctDecode(u0.zw) * w0 + OctDecode(u1.zw) * t.Bary.x + OctDecode(u2.zw) * t.Bary.y;
    float3 p0 = PoolPositions[i0], p1 = PoolPositions[i1], p2 = PoolPositions[i2];
    d.NormalObject = cross(p1 - p0, p2 - p0);
    float2 a = u1.xy - u0.xy, b = u2.xy - u0.xy;
    float turn = a.x * b.y - b.x * a.y < 0 ? -1 : 1;
    d.AlongU = ((p1 - p0) * b.y - (p2 - p0) * a.y) * turn;
    d.AlongV = ((p1 - p0) * b.x - (p2 - p0) * a.x) * turn;      // against v: the bumps' green points up the picture (measured)
    d.Material = g.Material;
    return d;
}

float4 Texel(MaterialGpu m, int x, int y)
{
    x = ((x % (int)m.Width) + m.Width) % m.Width;     // wrap
    y = ((y % (int)m.Height) + m.Height) % m.Height;
    uint c = TexturePool.Load((m.TexOffset + y * m.Width + x) * 4);
    return float4((c >> 16) & 0xFF, (c >> 8) & 0xFF, c & 0xFF, c >> 24) / 255.0;   // BGRA in memory
}

// Bilinear sample of a material's diffuse texture (sRGB-encoded colour, linear alpha). White if none.
float4 SampleMaterial(int material, float2 uv)
{
    if (material < 0) return float4(0.6, 0.6, 0.6, 1);
    MaterialGpu m = Materials[material];
    if (m.Width == 0) return float4(0.6, 0.6, 0.6, 1);
    float2 p = uv * m.ColourScale.xy * float2(m.Width, m.Height) - 0.5;
    int2 b = (int2)floor(p);
    float2 f = p - b;
    float4 a = lerp(Texel(m, b.x, b.y), Texel(m, b.x + 1, b.y), f.x);
    float4 c = lerp(Texel(m, b.x, b.y + 1), Texel(m, b.x + 1, b.y + 1), f.x);
    return lerp(a, c, f.y);
}

// One of a material's other pictures, nearest pixel.
float4 Picture(uint at, uint size, float2 uv)
{
    int2 s = int2(size & 0xFFFF, size >> 16), p = ((int2)floor(uv * s) % s + s) % s;
    uint c = TexturePool.Load((at + p.y * s.x + p.x) * 4);
    return float4((c >> 16) & 0xFF, (c >> 8) & 0xFF, c & 0xFF, c >> 24) / 255.0;
}

// What a spot of scenery shines with by itself.
float3 GlowAt(int material, float2 uv)
{
    MaterialGpu m = Materials[material];
    if (m.Glow == 0 || m.Width == 0) return m.Emissive;
    float3 g = Picture(m.Glow - 1, m.Width | m.Height << 16, uv * m.ColourScale.xy).rgb;
    return m.Emissive * g * g;
}

struct Surface { float3 Colour; float3 Normal; float Rough; float Tint; };

// What a spot of scenery is made of, the way the game's bg.shpk mixes its two layers (docs/findings.md, "Scenery surfaces").
// smooth: the normal without bumps, world space.
Surface SceneryAt(TriangleData td, float3x3 toWorld, float3 smooth)
{
    Surface s;
    s.Normal = smooth; s.Rough = 0.7; s.Tint = 0;
    float3 colour = SampleMaterial(td.Material, td.Uv).rgb;
    if (td.Material < 0) { s.Colour = colour * colour; return s; }
    MaterialGpu m = Materials[td.Material];
    colour *= m.Diffuse;
    float share = m.Colour2Size != 0 ? saturate(td.Second) : 0;
    if (share > 0) colour = lerp(colour, Picture(m.Colour2, m.Colour2Size, td.Uv2 * m.ColourScale.zw).rgb * m.Diffuse2, share);
    s.Colour = colour * colour;
    float4 one = float4(0.5, 0.5, 0.7, 0), two;
    if (m.SurfaceSize != 0) one = Picture(m.Surface, m.SurfaceSize, td.Uv * m.SurfaceScale.xy);
    two = one;
    if (share > 0 && m.Surface2Size != 0) two = Picture(m.Surface2, m.Surface2Size, td.Uv2 * m.SurfaceScale.zw);
    float4 mixed = lerp(one, two, share);
    s.Rough = mixed.b;
    s.Tint = mixed.a;
    float2 bump = lerp((one.rg - 0.5) * m.Bumpiness.x, (two.rg - 0.5) * m.Bumpiness.y, share);
    float3 u = mul(toWorld, td.AlongU), v = mul(toWorld, td.AlongV);
    if (dot(u, u) > 1e-16 && dot(v, v) > 1e-16)
        s.Normal = normalize(normalize(u) * bump.x + normalize(v) * bump.y + smooth * sqrt(max(0.25 - dot(mixed.rg - 0.5, mixed.rg - 0.5), 1e-6)));
    return s;
}

// Cut-out test for a candidate hit on a non-opaque mesh (leaves, cloth edges).
static const uint MaterialWater = 1;

bool IsWaterMaterial(int material) { return material >= 0 && (Materials[material].Flags & MaterialWater) != 0; }

// A character mesh's real colour (linear) and how solid it is. False if it has no picture.
bool CharacterTexture(uint mesh, float2 uv, out float4 colour)
{
    uint4 h = CharTextures.Load4(mesh * 16);
    colour = 1;
    if ((h.z & 1) == 0) return false;
    int2 size = int2(h.y & 0xFFFF, h.y >> 16);
    float2 p = uv * size - 0.5;
    int2 b = (int2)floor(p);
    float2 f = p - b;
    float4 sum = 0;
    [unroll] for (int i = 0; i < 4; i++)
    {
        int2 o = int2(i & 1, i >> 1), q = ((b + o) % size + size) % size;
        uint c = CharTextures.Load((h.x + q.y * size.x + q.x) * 4);
        float4 t = float4((c >> 16) & 0xFF, (c >> 8) & 0xFF, c & 0xFF, c >> 24) / 255.0;
        t.rgb *= t.rgb;
        sum += t * (o.x ? f.x : 1 - f.x) * (o.y ? f.y : 1 - f.y);
    }
    colour = sum;
    return true;
}

// Set while following light that meets our strands: the sheets they grow on don't count then, or hair would shade twice.
static bool SkipHairSheets = false;
// Set while asking whether light arrives: hair takes some light and passes the rest on, fair hair nearly all of it. The sheets
// of hair (everyone else's, or the player's without strands) would else stamp hard black shapes on faces.
static bool HairLetsLight = false;
float HairStops(float4 c) { return c.a * (HairLetsLight ? 1 - pow(saturate(dot(c.rgb, float3(0.2126, 0.7152, 0.0722))), 0.25) * 0.95 : 1); }

bool PassesAlpha(TriangleRef t)
{
    if ((t.FirstGeom & StrandFlag) != 0)
    {
        // A strand passes most light on (it is thin and partly see-through): it stops a shadow ray 4 times in 10.
        uint h = t.Primitive * 0x9E3779B1u ^ asuint(t.Bary.x) * 0x85EBCA77u;
        h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12;
        return (h & 0xFFFF) < 0.4 * 65536;
    }
    if (IsCrowd(t.FirstGeom))
    {
        uint mesh = (t.FirstGeom & 0x1FFFFF) + t.GeomIndex;
        if (!CrowdIsHair(mesh)) return true;
        uint h = asuint(t.Bary.x) * 0x9E3779B1u ^ asuint(t.Bary.y) * 0x85EBCA77u ^ t.Primitive * 0xC2B2AE3Du;
        h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12;
        return (h & 0xFFFF) < HairStops(CrowdColour(mesh, FetchTriangle(t).Uv)) * 65536;
    }
    if ((t.FirstGeom & CharacterFlag) != 0)
    {
        if (!CharacterIsHair(t.GeomIndex)) return true;
        if (SkipHairSheets) return false;
        uint h = asuint(t.Bary.x) * 0x9E3779B1u ^ asuint(t.Bary.y) * 0x85EBCA77u ^ t.Primitive * 0xC2B2AE3Du;
        h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12;
        // Between the strands there are gaps: light passes as often as the hair's texture is see-through there.
        float4 c;
        return !CharacterTexture(t.GeomIndex, FetchTriangle(t).Uv, c) || (h & 0xFFFF) < HairStops(c) * 65536;
    }
    TriangleData d = FetchTriangle(t);
    if (d.Material < 0) return true;
    MaterialGpu m = Materials[d.Material];
    if ((m.Flags & MaterialWater) != 0) return false;            // rays pass through water surfaces
    if (m.AlphaThreshold <= 0 || m.Width == 0) return true;
    return SampleMaterial(d.Material, d.Uv).a >= m.AlphaThreshold;
}

// Run a RayQuery to completion, committing non-opaque candidates only where their texture isn't cut out.
#define TRACE_WITH_CUTOUTS(q)                                                                       \
    while (q.Proceed())                                                                             \
    {                                                                                               \
        if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)                                     \
        {                                                                                           \
            TriangleRef cand_;                                                                      \
            cand_.FirstGeom = q.CandidateInstanceContributionToHitGroupIndex();                     \
            cand_.GeomIndex = q.CandidateGeometryIndex();                                           \
            cand_.Primitive = q.CandidatePrimitiveIndex();                                          \
            cand_.Bary = q.CandidateTriangleBarycentrics();                                         \
            if (PassesAlpha(cand_)) q.CommitNonOpaqueTriangleHit();                                 \
        }                                                                                           \
    }

// The committed (closest) hit of a finished RayQuery, as a TriangleRef.
#define COMMITTED_REF(q, tr)                                                                        \
    tr.FirstGeom = q.CommittedInstanceContributionToHitGroupIndex();                                \
    tr.GeomIndex = q.CommittedGeometryIndex();                                                      \
    tr.Primitive = q.CommittedPrimitiveIndex();                                                     \
    tr.Bary = q.CommittedTriangleBarycentrics();
