// Shared ray-tracing data and helpers for the captured world (layout: Render/Scene/WorldAccel.cs).
// Root signature slots: t0 = scene TLAS (root SRV), t5..t10 = the pools below, t13..t15 = the character
// (root SRVs). The character (Render/Scene/CharacterScene.cs) is one instance with mask 0x04 whose
// InstanceContributionToHitGroupIndex is CharacterFlag; its vertices are this frame's skinned world positions.

struct GeomInfo { uint IndexOffset; uint VertexOffset; int Material; uint Pad; };
struct MaterialGpu
{
    uint TexOffset; uint Width; uint Height; float AlphaThreshold;
    float3 Diffuse; uint Flags;      // g_DiffuseColor tint; Flags bit 0 = water surface
    float3 Emissive; float Pad1;     // g_EmissiveColor glow
};

RaytracingAccelerationStructure World : register(t0);
StructuredBuffer<uint> PoolIndices : register(t5);       // model-local vertex indices, all models concatenated
StructuredBuffer<float4> PoolUvs : register(t6);         // uv, smooth normal (octahedral; (2, 2) = none)
StructuredBuffer<float3> PoolPositions : register(t7);   // model space
StructuredBuffer<GeomInfo> Geoms : register(t8);         // one per mesh
StructuredBuffer<MaterialGpu> Materials : register(t9);
ByteAddressBuffer TexturePool : register(t10);           // BGRA8 texels, every texture back to back
StructuredBuffer<uint> CharIndices : register(t13);      // character triangles (indices into CharPositions)
StructuredBuffer<float3> CharPositions : register(t14);  // character vertices this frame, world space
StructuredBuffer<uint> CharMeshStart : register(t15);    // first index of each character mesh

static const uint CharacterFlag = 0x800000;
static const uint MaskCharacter = 0x04;
static const uint MaskWorld = 0x03;

// Character hits report Material = -2 - (character mesh index); see CharacterMesh().
int CharacterMesh(int material) { return material <= -2 ? -2 - material : -1; }

// The triangle a ray hit: instance contribution = first mesh of its model, geometry index = which mesh.
struct TriangleRef { uint FirstGeom; uint GeomIndex; uint Primitive; float2 Bary; };

struct TriangleData
{
    float2 Uv;
    float3 NormalObject;   // geometric normal, model space (unnormalised winding as stored)
    float3 ShadingObject;  // smooth normal (the model's vertex normals, interpolated), model space; 0 if none
    int Material;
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

TriangleData FetchTriangle(TriangleRef t)
{
    if ((t.FirstGeom & CharacterFlag) != 0)
    {
        uint b = CharMeshStart[t.GeomIndex] + t.Primitive * 3;
        float3 c0 = CharPositions[CharIndices[b]], c1 = CharPositions[CharIndices[b + 1]], c2 = CharPositions[CharIndices[b + 2]];
        TriangleData cd;
        cd.Uv = 0;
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
    float4 u0 = PoolUvs[i0], u1 = PoolUvs[i1], u2 = PoolUvs[i2];
    d.Uv = u0.xy * w0 + u1.xy * t.Bary.x + u2.xy * t.Bary.y;
    d.ShadingObject = 0;
    if (u0.z < 1.5 && u1.z < 1.5 && u2.z < 1.5)
        d.ShadingObject = OctDecode(u0.zw) * w0 + OctDecode(u1.zw) * t.Bary.x + OctDecode(u2.zw) * t.Bary.y;
    float3 p0 = PoolPositions[i0], p1 = PoolPositions[i1], p2 = PoolPositions[i2];
    d.NormalObject = cross(p1 - p0, p2 - p0);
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
    float2 p = uv * float2(m.Width, m.Height) - 0.5;
    int2 b = (int2)floor(p);
    float2 f = p - b;
    float4 a = lerp(Texel(m, b.x, b.y), Texel(m, b.x + 1, b.y), f.x);
    float4 c = lerp(Texel(m, b.x, b.y + 1), Texel(m, b.x + 1, b.y + 1), f.x);
    return lerp(a, c, f.y);
}

// Cut-out test for a candidate hit on a non-opaque mesh (leaves, cloth edges).
static const uint MaterialWater = 1;

bool IsWaterMaterial(int material) { return material >= 0 && (Materials[material].Flags & MaterialWater) != 0; }

bool PassesAlpha(TriangleRef t)
{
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
