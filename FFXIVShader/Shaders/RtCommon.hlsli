// Shared ray-tracing data and helpers for the captured world (layout: Render/WorldAccel.cs).
// Root signature slots: t0 = world TLAS (root SRV), t5..t10 = the pools below (root SRVs).

struct GeomInfo { uint IndexOffset; uint VertexOffset; int Material; uint Pad; };
struct MaterialGpu
{
    uint TexOffset; uint Width; uint Height; float AlphaThreshold;
    float3 Diffuse; float Pad0;      // g_DiffuseColor tint
    float3 Emissive; float Pad1;     // g_EmissiveColor glow
};

RaytracingAccelerationStructure World : register(t0);
StructuredBuffer<uint> PoolIndices : register(t5);       // model-local vertex indices, all models concatenated
StructuredBuffer<float2> PoolUvs : register(t6);
StructuredBuffer<float3> PoolPositions : register(t7);   // model space
StructuredBuffer<GeomInfo> Geoms : register(t8);         // one per mesh
StructuredBuffer<MaterialGpu> Materials : register(t9);
ByteAddressBuffer TexturePool : register(t10);           // BGRA8 texels, every texture back to back

// The triangle a ray hit: instance contribution = first mesh of its model, geometry index = which mesh.
struct TriangleRef { uint FirstGeom; uint GeomIndex; uint Primitive; float2 Bary; };

struct TriangleData
{
    float2 Uv;
    float3 NormalObject;   // geometric normal, model space (unnormalised winding as stored)
    int Material;
};

TriangleData FetchTriangle(TriangleRef t)
{
    GeomInfo g = Geoms[t.FirstGeom + t.GeomIndex];
    uint i0 = PoolIndices[g.IndexOffset + t.Primitive * 3 + 0] + g.VertexOffset;
    uint i1 = PoolIndices[g.IndexOffset + t.Primitive * 3 + 1] + g.VertexOffset;
    uint i2 = PoolIndices[g.IndexOffset + t.Primitive * 3 + 2] + g.VertexOffset;
    float w0 = 1 - t.Bary.x - t.Bary.y;
    TriangleData d;
    d.Uv = PoolUvs[i0] * w0 + PoolUvs[i1] * t.Bary.x + PoolUvs[i2] * t.Bary.y;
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
bool PassesAlpha(TriangleRef t)
{
    TriangleData d = FetchTriangle(t);
    if (d.Material < 0) return true;
    MaterialGpu m = Materials[d.Material];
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
