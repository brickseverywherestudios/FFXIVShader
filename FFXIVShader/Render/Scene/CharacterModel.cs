using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace FFXIVShader.Render;

/// <summary>
/// Minimal reader for FFXIV .mdl files, including Dawntrail's version 6 (character models), which the
/// Lumina bundled with Dalamud can't parse (v6 added NeckMorphCount / BoneTableArrayCountTotal to the
/// model header and changed bone tables to an "offset + count" layout). Reads only what ray tracing
/// needs from the highest LOD: per-mesh positions, UVs, skinning (bone indices + weights, mapped to bone
/// names through the mesh's bone table), triangle indices and material index.
/// Layout cross-checked against Penumbra.GameData's MdlFile (open source).
/// </summary>
public sealed class CharacterModel
{
    public sealed class Mesh
    {
        public Vector3[] Positions = Array.Empty<Vector3>();
        public Vector2[] Uvs = Array.Empty<Vector2>();
        /// <summary>Up to 8 influences per vertex: bone (index into <see cref="Bones"/>) and weight.</summary>
        public ushort[] BoneIds = Array.Empty<ushort>();   // vertexCount * 8
        public float[] Weights = Array.Empty<float>();     // vertexCount * 8
        public ushort[] Indices = Array.Empty<ushort>();
        public int Material;
    }

    public uint Version;
    public string[] Bones = Array.Empty<string>();
    public string[] Materials = Array.Empty<string>();
    public List<Mesh> Meshes = new();
    /// <summary>Every draw the game can make of this model, all detail levels: part or whole mesh (start, index count).</summary>
    public List<(uint Start, uint Count, int Material)> Draws = new();
    /// <summary>Where each of <see cref="Meshes"/> (the nearest detail level) lies in the index buffer.</summary>
    public List<(uint Start, uint Count)> Near = new();
    /// <summary>Per mesh of <see cref="Meshes"/>: its parts, as ranges of that mesh's own indices, and the attributes (bits) that must all be on.</summary>
    public List<List<(uint Start, uint Count, uint Attributes)>> Parts = new();

    private const int FileHeaderSize = 0x44;
    private const int ElementsPerDeclaration = 17;

    private enum Usage : byte { Position = 0, BlendWeights = 1, BlendIndices = 2, Normal = 3, Uv = 4 }

    public static CharacterModel Parse(byte[] d)
    {
        var m = new CharacterModel();
        int U16(int o) => BitConverter.ToUInt16(d, o);
        uint U32(int o) => BitConverter.ToUInt32(d, o);

        // ---- file header (0x44 bytes)
        m.Version = U32(0);
        var declarationCount = U16(12);
        var vertexOffset0 = U32(16);   // VertexOffset[3] at 16
        var indexOffset0 = U32(28);    // IndexOffset[3] at 28
        var p = FileHeaderSize;

        // ---- vertex declarations: one per mesh, 17 elements of 8 bytes
        var declarations = new List<(byte Stream, byte Offset, byte Type, byte Usage, byte UsageIndex)[]>();
        for (var i = 0; i < declarationCount; i++)
        {
            var els = new List<(byte, byte, byte, byte, byte)>();
            for (var e = 0; e < ElementsPerDeclaration; e++)
            {
                var o = p + e * 8;
                if (d[o] == 255) break;
                els.Add((d[o], d[o + 1], d[o + 2], d[o + 3], d[o + 4]));
            }
            declarations.Add(els.ToArray());
            p += ElementsPerDeclaration * 8;
        }

        // ---- strings
        var stringCount = U16(p);
        var stringSize = (int)U32(p + 4);
        p += 8;
        var stringBase = p;
        var stringAt = new Dictionary<uint, string>();
        for (int i = 0, s = 0; i < stringCount; i++)
        {
            var end = Array.IndexOf(d, (byte)0, stringBase + s);
            stringAt[(uint)s] = Encoding.UTF8.GetString(d, stringBase + s, end - (stringBase + s));
            s = end - stringBase + 1;
        }
        p += stringSize;

        // ---- model header (56 bytes, v5 and v6 share the size; v6 reuses spare bytes)
        var h = p;
        int meshCount = U16(h + 4), attributeCount = U16(h + 6), submeshCount = U16(h + 8), materialCount = U16(h + 10);
        int boneCount = U16(h + 12), boneTableCount = U16(h + 14);
        int elementIdCount = U16(h + 24), terrainShadowMeshCount = d[h + 26];
        var flags2 = d[h + 27];
        int terrainShadowSubmeshCount = U16(h + 38);
        int boneTableArrayCountTotal = U16(h + 44);
        p += 56;

        p += elementIdCount * 32;                       // element ids
        var lod0 = p;                                   // LOD structs (3 x 60)
        int lod0MeshIndex = U16(lod0), lod0MeshCount = U16(lod0 + 2);
        p += 3 * 60;
        if ((flags2 & 0x10) != 0) p += 3 * 40;          // extra LODs

        var meshBase = p;
        p += meshCount * 36;
        p += attributeCount * 4;
        p += terrainShadowMeshCount * 20;
        for (var mi = 0; mi < meshCount; mi++)
        {
            var o = meshBase + mi * 36;
            m.Draws.Add((U32(o + 16), U32(o + 4), U16(o + 8)));
            // ... or any run of neighbouring parts: the game draws what isn't hidden (by a hat) in as few pieces as it can.
            int partsFrom = U16(o + 10), partsTo = Math.Min(partsFrom + U16(o + 12), submeshCount);
            for (var si = partsFrom; si < partsTo; si++)
            {
                uint sum = 0;
                for (var sj = si; sj < partsTo; sj++)
                {
                    sum += U32(p + sj * 16 + 4);
                    m.Draws.Add((U32(p + si * 16), sum, U16(o + 8)));
                }
            }
            if (mi < lod0MeshIndex || mi >= lod0MeshIndex + lod0MeshCount) continue;
            m.Near.Add((U32(o + 16), U32(o + 4)));
            var parts = new List<(uint, uint, uint)>();
            for (var si = partsFrom; si < partsTo; si++) parts.Add((U32(p + si * 16) - U32(o + 16), U32(p + si * 16 + 4), U32(p + si * 16 + 8)));
            if (parts.Count == 0) parts.Add((0, U32(o + 4), 0));
            m.Parts.Add(parts);
        }
        p += submeshCount * 16;
        p += terrainShadowSubmeshCount * 12;

        m.Materials = new string[materialCount];
        for (var i = 0; i < materialCount; i++) m.Materials[i] = stringAt.GetValueOrDefault(U32(p + i * 4), "");
        p += materialCount * 4;
        m.Bones = new string[boneCount];
        for (var i = 0; i < boneCount; i++) m.Bones[i] = stringAt.GetValueOrDefault(U32(p + i * 4), "");
        p += boneCount * 4;

        // ---- bone tables
        var boneTables = new ushort[boneTableCount][];
        if (m.Version >= 0x01000006)
        {
            for (var i = 0; i < boneTableCount; i++)
            {
                var hdr = p + i * 4;
                int offset = U16(hdr), count = U16(hdr + 2);
                var arr = new ushort[count];
                for (var b = 0; b < count; b++) arr[b] = (ushort)U16(hdr + offset * 4 + b * 2);
                boneTables[i] = arr;
            }
        }
        else
        {
            for (var i = 0; i < boneTableCount; i++)
            {
                var t = p + i * 132;
                var count = (int)U32(t + 128);
                var arr = new ushort[count];
                for (var b = 0; b < count; b++) arr[b] = (ushort)U16(t + b * 2);
                boneTables[i] = arr;
            }
        }

        // ---- LOD 0 meshes
        for (var mi = lod0MeshIndex; mi < lod0MeshIndex + lod0MeshCount && mi < meshCount; mi++)
        {
            var o = meshBase + mi * 36;
            int vertexCount = U16(o);
            var indexCount = (int)U32(o + 4);
            int materialIndex = U16(o + 8), boneTableIndex = U16(o + 14);
            var startIndex = (int)U32(o + 16);
            var streamOffsets = new[] { U32(o + 20), U32(o + 24), U32(o + 28) };
            var strides = new[] { d[o + 32], d[o + 33], d[o + 34] };
            var decl = mi < declarations.Count ? declarations[mi] : Array.Empty<(byte, byte, byte, byte, byte)>();
            var table = boneTableIndex < boneTables.Length ? boneTables[boneTableIndex] : Array.Empty<ushort>();

            var mesh = new Mesh
            {
                Material = materialIndex,
                Positions = new Vector3[vertexCount],
                Uvs = new Vector2[vertexCount],
                BoneIds = new ushort[vertexCount * 8],
                Weights = new float[vertexCount * 8],
                Indices = new ushort[indexCount],
            };
            for (var v = 0; v < vertexCount; v++)
            {
                foreach (var (stream, offset, type, usage, usageIndex) in decl)
                {
                    var at = (int)(vertexOffset0 + streamOffsets[stream] + offset + v * strides[stream]);
                    var val = Read(d, at, type);
                    switch ((Usage)usage)
                    {
                        case Usage.Position when usageIndex == 0:
                            mesh.Positions[v] = new Vector3(val.X, val.Y, val.Z);
                            break;
                        case Usage.Uv when usageIndex == 0:
                            mesh.Uvs[v] = new Vector2(val.X, val.Y);
                            break;
                        case Usage.BlendWeights when usageIndex < 2:
                            for (var k = 0; k < 4; k++) mesh.Weights[v * 8 + usageIndex * 4 + k] = val[k];
                            break;
                        case Usage.BlendIndices when usageIndex < 2:
                            for (var k = 0; k < 4; k++)
                            {
                                var local = (int)val[k];
                                mesh.BoneIds[v * 8 + usageIndex * 4 + k] = local < table.Length ? table[local] : (ushort)0;
                            }
                            break;
                    }
                }
            }
            var ib = (int)(indexOffset0 + startIndex * 2);
            for (var i = 0; i < indexCount; i++) mesh.Indices[i] = (ushort)U16(ib + i * 2);
            m.Meshes.Add(mesh);
        }
        return m;
    }

    private static Vector4 Read(byte[] d, int at, byte type) => type switch
    {
        0 => new Vector4(BitConverter.ToSingle(d, at), 0, 0, 1),                                                  // Single1
        1 => new Vector4(BitConverter.ToSingle(d, at), BitConverter.ToSingle(d, at + 4), 0, 1),                    // Single2
        2 => new Vector4(BitConverter.ToSingle(d, at), BitConverter.ToSingle(d, at + 4), BitConverter.ToSingle(d, at + 8), 1), // Single3
        3 => new Vector4(BitConverter.ToSingle(d, at), BitConverter.ToSingle(d, at + 4), BitConverter.ToSingle(d, at + 8), BitConverter.ToSingle(d, at + 12)),
        5 => new Vector4(d[at], d[at + 1], d[at + 2], d[at + 3]),                                                  // UByte4
        8 => new Vector4(d[at] / 255f, d[at + 1] / 255f, d[at + 2] / 255f, d[at + 3] / 255f),                     // NByte4
        6 => new Vector4(BitConverter.ToInt16(d, at), BitConverter.ToInt16(d, at + 2), 0, 1),                      // Short2
        7 => new Vector4(BitConverter.ToInt16(d, at), BitConverter.ToInt16(d, at + 2), BitConverter.ToInt16(d, at + 4), BitConverter.ToInt16(d, at + 6)),
        9 => new Vector4(BitConverter.ToInt16(d, at) / 32767f, BitConverter.ToInt16(d, at + 2) / 32767f, 0, 1),    // NShort2
        10 => new Vector4(BitConverter.ToInt16(d, at) / 32767f, BitConverter.ToInt16(d, at + 2) / 32767f,
                          BitConverter.ToInt16(d, at + 4) / 32767f, BitConverter.ToInt16(d, at + 6) / 32767f),
        13 => new Vector4((float)BitConverter.ToHalf(d, at), (float)BitConverter.ToHalf(d, at + 2), 0, 1),         // Half2
        14 => new Vector4((float)BitConverter.ToHalf(d, at), (float)BitConverter.ToHalf(d, at + 2),
                          (float)BitConverter.ToHalf(d, at + 4), (float)BitConverter.ToHalf(d, at + 6)),           // Half4
        16 => new Vector4(BitConverter.ToUInt16(d, at), BitConverter.ToUInt16(d, at + 2), 0, 1),                   // UShort2
        17 => new Vector4(BitConverter.ToUInt16(d, at), BitConverter.ToUInt16(d, at + 2),
                          BitConverter.ToUInt16(d, at + 4), BitConverter.ToUInt16(d, at + 6)),                     // UShort4
        _ => Vector4.Zero,
    };
}
