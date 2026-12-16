using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace FFXIVShader.Render;

/// <summary>
/// Racial gear reshaping from <c>chara/xls/boneDeformer/human.pbd</c>. Gear is usually modelled for
/// another race (its path's cXXXX code) and the game reshapes it per bone to fit the wearer. The file
/// holds a tree of races; each node has per-bone 3x4 matrices converting from its parent race. Verified
/// offline against the game's silhouette (docs/findings.md). Format as in Meddle's PbdFile (open source).
/// </summary>
public sealed class RaceDeformer
{
    private readonly (ushort Race, ushort Link, int Offset)[] headers;
    private readonly (ushort Parent, ushort Header)[] links;
    private readonly Dictionary<int, Dictionary<string, float[]>> deformers = new();

    public RaceDeformer(byte[] pbd)
    {
        var n = BitConverter.ToInt32(pbd, 0);
        headers = new (ushort, ushort, int)[n];
        for (var i = 0; i < n; i++)
            headers[i] = (BitConverter.ToUInt16(pbd, 4 + i * 12), BitConverter.ToUInt16(pbd, 6 + i * 12), BitConverter.ToInt32(pbd, 8 + i * 12));
        links = new (ushort, ushort)[n];
        for (var i = 0; i < n; i++)
        {
            var o = 4 + n * 12 + i * 8;
            links[i] = (BitConverter.ToUInt16(pbd, o), BitConverter.ToUInt16(pbd, o + 6));
        }
        foreach (var h in headers)
        {
            if (h.Offset == 0 || deformers.ContainsKey(h.Offset)) continue;
            var d = new Dictionary<string, float[]>();
            var count = BitConverter.ToInt32(pbd, h.Offset);
            var matrices = h.Offset + 4 + count * 2 + count * 2 % 4;
            for (var b = 0; b < count; b++)
            {
                var s = h.Offset + BitConverter.ToInt16(pbd, h.Offset + 4 + b * 2);
                var e = Array.IndexOf(pbd, (byte)0, s);
                var m = new float[12];
                for (var k = 0; k < 12; k++) m[k] = BitConverter.ToSingle(pbd, matrices + b * 48 + k * 4);
                d[Encoding.ASCII.GetString(pbd, s, e - s)] = m;
            }
            deformers[h.Offset] = d;
        }
    }

    /// <summary>The race code (e.g. 801 for "c0801") in a game path, or 0.</summary>
    public static ushort RaceOf(string path)
    {
        var m = System.Text.RegularExpressions.Regex.Match(path, @"(?<![A-Za-z])c(\d{4})");
        return m.Success ? ushort.Parse(m.Groups[1].Value) : (ushort)0;
    }

    /// <summary>Deformers to apply, in order, to turn race <paramref name="from"/> into <paramref name="to"/>; null if no path.</summary>
    public List<Dictionary<string, float[]>>? Chain(ushort from, ushort to)
    {
        var list = new List<Dictionary<string, float[]>>();
        var current = to;
        for (var guard = 0; current != from; guard++)
        {
            if (guard > 32) return null;
            var hi = Array.FindIndex(headers, x => x.Race == current);
            if (hi < 0) return null;
            var h = headers[hi];
            if (h.Offset != 0 && deformers.TryGetValue(h.Offset, out var d)) list.Add(d);
            var link = links[h.Link];
            if (link.Parent == ushort.MaxValue) return null;
            current = headers[links[link.Parent].Header].Race;
        }
        list.Reverse();
        return list;
    }

    /// <summary>Reshape a model in place: per vertex and deformer, blend the bones' matrices by skin weight.</summary>
    public static void Apply(CharacterModel model, List<Dictionary<string, float[]>> chain, IReadOnlyDictionary<string, string> parentOf)
    {
        // Resolve each model bone to a matrix per deformer once (missing bone: nearest ancestor that has one).
        var resolved = new float[]?[chain.Count][];
        for (var c = 0; c < chain.Count; c++)
        {
            resolved[c] = new float[]?[model.Bones.Length];
            for (var b = 0; b < model.Bones.Length; b++)
                for (var name = model.Bones[b]; name != null; name = parentOf.GetValueOrDefault(name))
                    if (chain[c].TryGetValue(name, out var m)) { resolved[c][b] = m; break; }
        }
        foreach (var mesh in model.Meshes)
        {
            for (var v = 0; v < mesh.Positions.Length; v++)
            {
                var p = mesh.Positions[v];
                for (var c = 0; c < chain.Count; c++)
                {
                    Vector3 acc = Vector3.Zero;
                    float total = 0;
                    for (var k = 0; k < 8; k++)
                    {
                        var w = mesh.Weights[v * 8 + k];
                        if (w <= 0) continue;
                        var bone = mesh.BoneIds[v * 8 + k];
                        var m = bone < model.Bones.Length ? resolved[c][bone] : null;
                        acc += (m == null ? p : new Vector3(
                            m[0] * p.X + m[1] * p.Y + m[2] * p.Z + m[3],
                            m[4] * p.X + m[5] * p.Y + m[6] * p.Z + m[7],
                            m[8] * p.X + m[9] * p.Y + m[10] * p.Z + m[11])) * w;
                        total += w;
                    }
                    if (total > 0) p = acc / total;
                }
                mesh.Positions[v] = p;
            }
        }
    }
}
