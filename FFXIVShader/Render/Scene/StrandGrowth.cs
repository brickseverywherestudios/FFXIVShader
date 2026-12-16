using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace FFXIVShader.Render;

/// <summary>
/// A hair texture as strands need it: how solid the hair is, and which way the painted strands run. The direction is
/// read from the painting (locks are painted curved and diagonal; neither texture axis follows them).
/// </summary>
public sealed class HairPicture
{
    public int Width, Height;
    public byte[] Solid = Array.Empty<byte>();
    /// <summary>Per pixel, unit length in pixels, without a front or back end.</summary>
    public Vector2[] Flow = Array.Empty<Vector2>();

    /// <param name="paint">The painted strands (hair mask, alpha channel), 0..255.</param>
    public static HairPicture From(int width, int height, byte[] solid, byte[] paint)
    {
        var p = new HairPicture { Width = width, Height = height, Solid = solid, Flow = new Vector2[width * height] };
        // Structure tensor: brightness changes most ACROSS strands. Averaged over a small neighbourhood, plus a little of
        // a wide one that fills in where nothing is painted.
        var t = new Vector3[width * height];
        Parallel.For(0, height, y =>
        {
            int y0 = Math.Max(y - 1, 0), y1 = Math.Min(y + 1, height - 1);
            for (var x = 0; x < width; x++)
            {
                int x0 = Math.Max(x - 1, 0), x1 = Math.Min(x + 1, width - 1);
                float A(int i, int j) => paint[j * width + i];
                var gx = A(x1, y0) + 2 * A(x1, y) + A(x1, y1) - A(x0, y0) - 2 * A(x0, y) - A(x0, y1);
                var gy = A(x0, y1) + 2 * A(x, y1) + A(x1, y1) - A(x0, y0) - 2 * A(x, y0) - A(x1, y0);
                t[y * width + x] = new Vector3(gx * gx, gx * gy, gy * gy);
            }
        });
        var near = Blur(t, width, height, Math.Max(2, width / 256));
        var far = Blur(t, width, height, Math.Max(6, width / 48));
        for (var i = 0; i < t.Length; i++)
        {
            var s = near[i] + far[i] * 0.02f;
            var across = 0.5f * MathF.Atan2(2 * s.Y, s.X - s.Z);
            p.Flow[i] = new Vector2(-MathF.Sin(across), MathF.Cos(across));
        }
        return p;
    }

    /// <summary>Three box blurs, close to a Gaussian.</summary>
    private static Vector3[] Blur(Vector3[] source, int w, int h, int radius)
    {
        var a = (Vector3[])source.Clone();
        var b = new Vector3[a.Length];
        for (var pass = 0; pass < 3; pass++)
        {
            Parallel.For(0, h, y =>
            {
                var sum = Vector3.Zero;
                for (var x = -radius; x <= radius; x++) sum += a[y * w + Math.Clamp(x, 0, w - 1)];
                for (var x = 0; x < w; x++)
                {
                    b[y * w + x] = sum / (2 * radius + 1);
                    sum += a[y * w + Math.Min(x + radius + 1, w - 1)] - a[y * w + Math.Max(x - radius, 0)];
                }
            });
            Parallel.For(0, w, x =>
            {
                var sum = Vector3.Zero;
                for (var y = -radius; y <= radius; y++) sum += b[Math.Clamp(y, 0, h - 1) * w + x];
                for (var y = 0; y < h; y++)
                {
                    a[y * w + x] = sum / (2 * radius + 1);
                    sum += b[Math.Min(y + radius + 1, h - 1) * w + x] - b[Math.Max(y - radius, 0) * w + x];
                }
            });
        }
        return a;
    }

    private int At(Vector2 uv)
    {
        int x = (int)((uv.X - MathF.Floor(uv.X)) * Width), y = (int)((uv.Y - MathF.Floor(uv.Y)) * Height);
        return Math.Min(y, Height - 1) * Width + Math.Min(x, Width - 1);
    }

    public float SolidAt(Vector2 uv) => Solid[At(uv)] / 255f;
    /// <summary>Along the painted strands, as a step in texture coordinates.</summary>
    public Vector2 FlowAt(Vector2 uv) { var f = Flow[At(uv)]; return new Vector2(f.X / Width, f.Y / Height); }
}

/// <summary>
/// Grows hair strands on the game's hair ribbons (docs/renderer-plan.md, "Strand hair"). No graphics code here, so it can
/// be checked outside the game.
///  - Long hair: a strand follows the painted direction both ways until the hair ends; clumps of 5-10.
///  - Fuzz (ears, tail: pieces moved by those bones): short strands that stand up from the skin.
/// </summary>
public static class StrandGrowth
{
    public const int Segments = 16;                  // per strand
    public const int LongStrands = 40000, FuzzStrands = 14000;
    private const float LongRadius = 0.00007f, FuzzRadius = 0.00005f;   // metres (real hair: 0.03-0.05 mm)
    private const float Step = 0.002f;               // walking step, metres
    private const float MinLength = 0.012f;

    /// <summary>One point of a strand: where on our copy (a triangle and a spot in it) and how far off its surface.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public uint FirstIndex;                      // the triangle: its first entry in the character's index buffer
        public float B1, B2;                         // spot in it (weights of its 2nd and 3rd corner)
        public float OffN, OffB;                     // off the surface (outwards) / sideways, metres
        public float Radius;
        public float Fuzz;                           // 1 = short fur, 0 = long hair (how it moves)
        public float Pad;
    }

    /// <summary>Per segment, for Core.hlsl: where on the hair picture (its colour), which mesh, its strand's shade.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Segment
    {
        public Vector2 Uv;
        public uint Mesh;
        public float Tone;
    }

    /// <summary>Which three guide hairs a strand moves with, and how much (StrandPose.hlsl).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Link
    {
        public uint A, B, C;                         // numbers in the list of guides
        public float Wa, Wb, Wc;
    }

    public const int LongGuides = 500, FuzzGuides = 300;

    /// <summary>
    /// Hair moves in locks, so only some strands are simulated: guides, spread over the hairstyle (the middle strand of
    /// each group of strands that lie together from root to tip). Every other strand follows its nearest three. Fuzz
    /// follows only fuzz.
    /// </summary>
    /// <param name="rest">Every strand point in the hairstyle's rest pose.</param>
    public static (uint[] Guides, Link[] Links) Group(Point[] points, Vector3[] rest)
    {
        const int P = Segments + 1;
        var count = points.Length / P;
        var links = new Link[count];
        var guides = new List<uint>();
        Span<int> parts = stackalloc int[2] { LongGuides, FuzzGuides };
        for (var part = 0; part < 2; part++)
        {
            var mine = new List<int>();
            for (var s = 0; s < count; s++) if (points[s * P].Fuzz > 0.5f == (part == 1)) mine.Add(s);
            if (mine.Count == 0) continue;
            // A strand as four places along it: strands are close when they are close everywhere.
            Vector3[] At(int s) => new[] { rest[s * P], rest[s * P + P / 3], rest[s * P + P * 2 / 3], rest[s * P + P - 1] };
            var place = mine.ConvertAll(At).ToArray();
            static float Far(Vector3[] a, Vector3[] b) =>
                Vector3.DistanceSquared(a[0], b[0]) * 0.5f + Vector3.DistanceSquared(a[1], b[1]) + Vector3.DistanceSquared(a[2], b[2]) + Vector3.DistanceSquared(a[3], b[3]);
            var n = Math.Min(parts[part], mine.Count);
            var random = new Random(99);
            var centre = new Vector3[n][];
            for (var i = 0; i < n; i++) centre[i] = place[random.Next(place.Length)];
            var own = new int[place.Length];
            for (var round = 0; round < 5; round++)
            {
                Parallel.For(0, place.Length, i =>
                {
                    var best = float.MaxValue;
                    for (var j = 0; j < n; j++) { var f = Far(place[i], centre[j]); if (f < best) { best = f; own[i] = j; } }
                });
                var sum = new Vector3[n][];
                var members = new int[n];
                for (var j = 0; j < n; j++) sum[j] = new Vector3[4];
                for (var i = 0; i < place.Length; i++) { members[own[i]]++; for (var q = 0; q < 4; q++) sum[own[i]][q] += place[i][q]; }
                for (var j = 0; j < n; j++) if (members[j] > 0) { for (var q = 0; q < 4; q++) sum[j][q] /= members[j]; centre[j] = sum[j]; }
            }
            var pick = new int[n];
            Parallel.For(0, n, j =>
            {
                var best = float.MaxValue;
                for (var i = 0; i < place.Length; i++) { var f = Far(place[i], centre[j]); if (f < best) { best = f; pick[j] = i; } }
            });
            var offset = (uint)guides.Count;
            foreach (var i in pick) guides.Add((uint)mine[i]);
            Parallel.For(0, place.Length, i =>
            {
                Span<float> d = stackalloc float[4] { 1e9f, 1e9f, 1e9f, 1e9f };
                Span<int> who = stackalloc int[4];
                for (var j = 0; j < n; j++)
                {
                    var f = MathF.Sqrt(Far(place[i], place[pick[j]]));
                    for (var q = 0; q < 4; q++)
                        if (f < d[q]) { for (var r = 3; r > q; r--) { d[r] = d[r - 1]; who[r] = who[r - 1]; } d[q] = f; who[q] = j; break; }
                }
                // Fading to nothing at the fourth nearest: no jump where the three nearest change.
                Span<float> w = stackalloc float[3];
                float total = 0;
                for (var q = 0; q < 3; q++) { var a = Math.Max(0, 1 - d[q] / Math.Max(d[3], 1e-6f)); w[q] = a * a + 1e-5f; total += w[q]; }
                links[mine[i]] = new Link { A = offset + (uint)who[0], B = offset + (uint)who[1], C = offset + (uint)who[2], Wa = w[0] / total, Wb = w[1] / total, Wc = w[2] / total };
            });
        }
        return (guides.ToArray(), links);
    }

    /// <summary>The strands' points on the unposed model (no lift or curl; only used to group them).</summary>
    public static Vector3[] RestPoints(List<Source> sources, Point[] points)
    {
        var result = new Vector3[points.Length];
        Parallel.For(0, points.Length, i =>
        {
            var p = points[i];
            foreach (var s in sources)
            {
                if (p.FirstIndex < s.FirstIndex || p.FirstIndex >= s.FirstIndex + s.Indices.Length) continue;
                var t = (int)(p.FirstIndex - s.FirstIndex);
                result[i] = s.Positions[s.Indices[t]] * (1 - p.B1 - p.B2) + s.Positions[s.Indices[t + 1]] * p.B1 + s.Positions[s.Indices[t + 2]] * p.B2;
            }
        });
        return result;
    }

    public sealed class Source
    {
        public Vector3[] Positions = Array.Empty<Vector3>();
        public Vector2[] Uvs = Array.Empty<Vector2>();
        public ushort[] Indices = Array.Empty<ushort>();
        public bool[] Fuzz = Array.Empty<bool>();    // per vertex: moved by an ear or tail bone
        public bool[]? Hidden;                       // per triangle: hidden by a hat
        public HairPicture? Picture;
        public uint FirstIndex;                      // where its triangles start in the merged index buffer
        public uint MeshIndex;
    }

    /// <summary>Per vertex: is its strongest bone an ear or the tail?</summary>
    public static bool[] FuzzVertices(CharacterModel model, CharacterModel.Mesh mesh)
    {
        var fuzzBone = new bool[model.Bones.Length];
        for (var b = 0; b < fuzzBone.Length; b++)
            fuzzBone[b] = model.Bones[b].StartsWith("j_mimi") || model.Bones[b].StartsWith("n_sippo") || model.Bones[b].StartsWith("j_zer");
        var result = new bool[mesh.Positions.Length];
        for (var v = 0; v < result.Length; v++)
        {
            float best = 0;
            for (var k = 0; k < 8; k++)
                if (mesh.Weights[v * 8 + k] > best && mesh.BoneIds[v * 8 + k] < fuzzBone.Length)
                {
                    best = mesh.Weights[v * 8 + k];
                    result[v] = fuzzBone[mesh.BoneIds[v * 8 + k]];
                }
        }
        return result;
    }

    public static (Point[] Points, Segment[] Segments, string Summary) Grow(List<Source> sources)
    {
        var points = new List<Point>();
        var segs = new List<Segment>();
        var random = new Random(1234);
        var ribbons = new List<(Ribbons Long, Ribbons Fuzz)>();
        double longArea = 0, fuzzArea = 0;
        foreach (var s in sources)
        {
            var r = (new Ribbons(s, false), new Ribbons(s, true));
            ribbons.Add(r);
            longArea += r.Item1.Area;
            fuzzArea += r.Item2.Area;
        }
        int longMade = 0, fuzzMade = 0;
        foreach (var (hair, fuzz) in ribbons)
        {
            var want = longArea > 0 ? (int)(LongStrands * hair.Area / longArea) : 0;
            for (int attempts = 0, here = 0; here < want && attempts < want * 80; attempts++)
            {
                if (!hair.Seed(random, out var tri, out var uv)) continue;
                var path = hair.Walk(tri, uv, 0, random);
                if (path == null) continue;
                var length = path[^1].S;
                // Every seed grows the whole strand through it: long locks would get too many. Keeping strands as often as
                // 4 cm / their length spreads them evenly.
                if (length < MinLength || random.NextDouble() > Math.Min(1, 0.04 / length)) continue;
                var grew = AddClump(hair, path, random, points, segs);
                here += grew;
                longMade += grew;
            }
            want = fuzzArea > 0 ? (int)(FuzzStrands * fuzz.Area / fuzzArea) : 0;
            for (int attempts = 0, here = 0; here < want && attempts < want * 20; attempts++)
            {
                if (!fuzz.Seed(random, out var tri, out var uv)) continue;
                var path = fuzz.Walk(tri, uv, 0.004f + (float)random.NextDouble() * 0.008f);
                if (path == null || path.Count < 2) continue;
                AddFuzz(fuzz, path, random, points, segs);
                here++;
                fuzzMade++;
            }
        }
        // In random order, so that showing only the first half from further away thins the hair evenly.
        var count = segs.Count / Segments;
        var order = new int[count];
        for (var i = 0; i < count; i++) order[i] = i;
        random.Shuffle(order);
        var mixedPoints = new Point[points.Count];
        var mixedSegs = new Segment[segs.Count];
        for (var i = 0; i < count; i++)
        {
            points.CopyTo(order[i] * (Segments + 1), mixedPoints, i * (Segments + 1), Segments + 1);
            segs.CopyTo(order[i] * Segments, mixedSegs, i * Segments, Segments);
        }
        return (mixedPoints, mixedSegs, $"{longMade:N0} long strands and {fuzzMade:N0} of fuzz ({segs.Count:N0} segments)");
    }

    private static (int Tri, float B1, float B2, float S) Nearest(List<(int Tri, float B1, float B2, float S)> path, float s, ref int j)
    {
        while (j + 1 < path.Count && path[j + 1].S <= s) j++;
        return j + 1 < path.Count && path[j + 1].S - s < s - path[j].S ? path[j + 1] : path[j];
    }

    /// <summary>
    /// A clump of 5-10 strands along one path: side by side across 1.5-3 mm at the root, coming together towards the tip.
    /// Each strand a slightly different shade; now and then one lies further out (loose).
    /// </summary>
    private static int AddClump(Ribbons r, List<(int Tri, float B1, float B2, float S)> path, Random random, List<Point> points, List<Segment> segs)
    {
        var length = path[^1].S;
        var count = random.Next(5, 11);
        var lift = (float)random.NextDouble() * 0.0025f;                    // which layer of the lock, up to 2.5 mm out
        var phase = (float)(random.NextDouble() * Math.PI * 2);
        var curl = (float)(random.NextDouble() * 0.0006);                   // waviness of the clump
        var spread = 0.0008f + (float)random.NextDouble() * 0.0008f;        // half its width at the root
        for (var n = 0; n < count; n++)
        {
            var side = (float)(random.NextDouble() * 2 - 1) * spread;
            var own = (float)(random.NextDouble() * 2 - 1) * 0.0002f;
            var loose = random.NextDouble() < 0.06 ? (float)random.NextDouble() * 0.004f : 0;
            var tone = 0.75f + (float)random.NextDouble() * 0.5f;
            var j = 0;
            for (var k = 0; k <= Segments; k++)
            {
                var t = k / (float)Segments;
                var at = Nearest(path, length * t, ref j);
                points.Add(new Point
                {
                    FirstIndex = r.Source.FirstIndex + (uint)at.Tri * 3, B1 = at.B1, B2 = at.B2,
                    OffN = lift + own + loose * t * t,
                    OffB = side * (1 - 0.7f * t) + curl * MathF.Sin(phase + t * 9),
                    Radius = LongRadius * MathF.Min(1, 2.5f * (1.15f - t)),
                });
                if (k < Segments) segs.Add(new Segment { Uv = r.Uv(at.Tri, at.B1, at.B2), Mesh = r.Source.MeshIndex, Tone = tone });
            }
        }
        return count;
    }

    /// <summary>One short hair: rises from the skin, then bends over along the painted fur.</summary>
    private static void AddFuzz(Ribbons r, List<(int Tri, float B1, float B2, float S)> path, Random random, List<Point> points, List<Segment> segs)
    {
        var length = path[^1].S;
        var rise = length * (0.25f + (float)random.NextDouble() * 0.3f);
        var bend = (float)(random.NextDouble() * 2 - 1) * length * 0.15f;
        var tone = 0.75f + (float)random.NextDouble() * 0.5f;
        var j = 0;
        for (var k = 0; k <= Segments; k++)
        {
            var t = k / (float)Segments;
            var at = Nearest(path, length * t, ref j);
            points.Add(new Point
            {
                FirstIndex = r.Source.FirstIndex + (uint)at.Tri * 3, B1 = at.B1, B2 = at.B2,
                OffN = rise * MathF.Sin(t * MathF.PI * 0.5f), OffB = bend * t * t,
                Radius = FuzzRadius * (1.05f - t), Fuzz = 1,
            });
            if (k < Segments) segs.Add(new Segment { Uv = r.Uv(at.Tri, at.B1, at.B2), Mesh = r.Source.MeshIndex, Tone = tone });
        }
    }

    /// <summary>The ribbons of one hair mesh (its long hair or its fuzz): walking along the painted strands.</summary>
    private sealed class Ribbons
    {
        public readonly Source Source;
        public readonly double Area;
        private readonly int count;
        private readonly double[] cumulative;
        private readonly Vector3[] alongU, alongV;   // metres per texture unit
        private readonly int[] neighbours;           // 3 per triangle, -1 = none
        private readonly bool fuzz;
        private readonly Vector4[] around;           // per triangle: a ball around it
        private readonly int[] piece;                // which separate sheet a triangle belongs to
        private readonly Vector3 anchor;             // fuzz points away from here (where the ear or tail is attached)

        public Ribbons(Source s, bool fuzz)
        {
            Source = s;
            this.fuzz = fuzz;
            count = s.Indices.Length / 3;
            cumulative = new double[count];
            alongU = new Vector3[count];
            alongV = new Vector3[count];
            neighbours = new int[count * 3];
            var edges = new Dictionary<long, int>();
            double sum = 0;
            var others = Vector3.Zero;
            var top = new Vector3(0, -99, -99);
            var otherCount = 0;
            for (var v = 0; v < s.Positions.Length; v++)
            {
                if (!s.Fuzz[v]) { others += s.Positions[v]; otherCount++; }
                if (s.Positions[v].Z > top.Z) top = s.Positions[v];
            }
            // Ears: away from the middle of the hair. A tail has no other hair: away from its front end.
            anchor = otherCount > s.Positions.Length / 4 ? others / otherCount : top;
            for (var t = 0; t < count; t++)
            {
                int a = s.Indices[t * 3], b = s.Indices[t * 3 + 1], c = s.Indices[t * 3 + 2];
                Vector3 e1 = s.Positions[b] - s.Positions[a], e2 = s.Positions[c] - s.Positions[a];
                Vector2 t1 = s.Uvs[b] - s.Uvs[a], t2 = s.Uvs[c] - s.Uvs[a];
                var det = t1.X * t2.Y - t2.X * t1.Y;
                var mine = (s.Fuzz[a] ? 1 : 0) + (s.Fuzz[b] ? 1 : 0) + (s.Fuzz[c] ? 1 : 0) >= 2 == fuzz;
                if (mine && MathF.Abs(det) > 1e-12f && s.Hidden?[t] != true)
                {
                    sum += Vector3.Cross(e1, e2).Length() * 0.5;
                    alongU[t] = (e1 * t2.Y - e2 * t1.Y) / det;
                    alongV[t] = (e2 * t1.X - e1 * t2.X) / det;
                }
                cumulative[t] = sum;
                for (var k = 0; k < 3; k++)
                {
                    neighbours[t * 3 + k] = -1;
                    int p = s.Indices[t * 3 + k], q = s.Indices[t * 3 + (k + 1) % 3];
                    var key = (long)Math.Min(p, q) << 20 | (uint)Math.Max(p, q);
                    if (edges.TryGetValue(key, out var other))
                    {
                        neighbours[t * 3 + k] = other / 3;
                        neighbours[other] = t;
                    }
                    else edges[key] = t * 3 + k;
                }
            }
            Area = sum;
            around = new Vector4[count];
            for (var t = 0; t < count; t++)
            {
                Vector3 a = s.Positions[s.Indices[t * 3]], b = s.Positions[s.Indices[t * 3 + 1]], c = s.Positions[s.Indices[t * 3 + 2]], m = (a + b + c) / 3;
                around[t] = new Vector4(m, MathF.Sqrt(Math.Max(Vector3.DistanceSquared(a, m), Math.Max(Vector3.DistanceSquared(b, m), Vector3.DistanceSquared(c, m)))));
            }
            piece = new int[count];
            Array.Fill(piece, -1);
            var todo = new Stack<int>();
            for (var t = 0; t < count; t++)
            {
                if (piece[t] >= 0) continue;
                todo.Push(t);
                piece[t] = t;
                while (todo.TryPop(out var x))
                    for (var k = 0; k < 3; k++)
                        if (neighbours[x * 3 + k] is >= 0 and var n && piece[n] < 0) { piece[n] = t; todo.Push(n); }
            }
        }

        public Vector2 Uv(int t, float b1, float b2) =>
            Source.Uvs[Source.Indices[t * 3]] * (1 - b1 - b2) + Source.Uvs[Source.Indices[t * 3 + 1]] * b1 + Source.Uvs[Source.Indices[t * 3 + 2]] * b2;

        private Vector3 Position(int t, float b1, float b2) =>
            Source.Positions[Source.Indices[t * 3]] * (1 - b1 - b2) + Source.Positions[Source.Indices[t * 3 + 1]] * b1 + Source.Positions[Source.Indices[t * 3 + 2]] * b2;

        private float Solid(Vector2 uv) => Source.Picture?.SolidAt(uv) ?? 1;

        /// <summary>A random spot, as often as there is area and hair.</summary>
        public bool Seed(Random random, out int tri, out Vector2 uv)
        {
            tri = 0;
            uv = default;
            if (Area <= 0) return false;
            tri = Array.BinarySearch(cumulative, random.NextDouble() * Area);
            if (tri < 0) tri = ~tri;
            tri = Math.Min(tri, count - 1);
            float r1 = MathF.Sqrt((float)random.NextDouble()), r2 = (float)random.NextDouble();
            uv = Uv(tri, r1 * (1 - r2), r1 * r2);
            return alongU[tri] != Vector3.Zero && random.NextDouble() < Solid(uv);
        }

        private bool Bary(int t, Vector2 uv, out float b1, out float b2)
        {
            Vector2 u0 = Source.Uvs[Source.Indices[t * 3]], t1 = Source.Uvs[Source.Indices[t * 3 + 1]] - u0, t2 = Source.Uvs[Source.Indices[t * 3 + 2]] - u0, d = uv - u0;
            var det = t1.X * t2.Y - t2.X * t1.Y;
            b1 = b2 = 0;
            if (MathF.Abs(det) < 1e-14f) return false;
            b1 = (d.X * t2.Y - t2.X * d.Y) / det;
            b2 = (t1.X * d.Y - d.X * t1.Y) / det;
            const float e = -1e-4f;
            return b1 >= e && b2 >= e && 1 - b1 - b2 >= e;
        }

        /// <summary>The triangle holding <paramref name="uv"/>: this one or one up to two steps across its edges.</summary>
        private bool Locate(ref int t, Vector2 uv, out float b1, out float b2)
        {
            if (Bary(t, uv, out b1, out b2)) return true;
            for (var k = 0; k < 3; k++)
            {
                var n = neighbours[t * 3 + k];
                if (n >= 0 && Bary(n, uv, out b1, out b2)) { t = n; return true; }
            }
            for (var k = 0; k < 3; k++)
            {
                var n = neighbours[t * 3 + k];
                if (n < 0) continue;
                for (var l = 0; l < 3; l++)
                {
                    var n2 = neighbours[n * 3 + l];
                    if (n2 >= 0 && n2 != t && Bary(n2, uv, out b1, out b2)) { t = n2; return true; }
                }
            }
            return false;
        }

        /// <summary>
        /// A hairstyle is made of sheets that meet or overlap like roof tiles. From the end of one: the closest sheet within
        /// 6 mm of where the hair goes next, with hair running the same way.
        /// </summary>
        private bool NextSheet(ref int tri, ref Vector2 uv, ref Vector2 dir, (int Tri, float B1, float B2) end)
        {
            var going = InSpace(tri, dir);
            if (going.LengthSquared() < 1e-16f) return false;
            going = Vector3.Normalize(going);
            var at = Position(end.Tri, end.B1, end.B2) + going * 0.003f;
            var best = 0.006f;
            var found = false;
            for (var t = 0; t < count; t++)
            {
                var ball = around[t];
                if (Vector3.DistanceSquared(at, new Vector3(ball.X, ball.Y, ball.Z)) > (ball.W + best) * (ball.W + best)) continue;
                if (alongU[t] == Vector3.Zero || piece[t] == piece[end.Tri]) continue;
                Vector3 a = Source.Positions[Source.Indices[t * 3]], b = Source.Positions[Source.Indices[t * 3 + 1]], c = Source.Positions[Source.Indices[t * 3 + 2]];
                Vector3 e1 = b - a, e2 = c - a, n = Vector3.Cross(e1, e2), v = at - a;
                var nn = n.LengthSquared();
                if (nn < 1e-18f) continue;
                float b1 = Vector3.Dot(Vector3.Cross(v, e2), n) / nn, b2 = Vector3.Dot(Vector3.Cross(e1, v), n) / nn;
                b1 = Math.Clamp(b1, 0.01f, 0.97f);
                b2 = Math.Clamp(b2, 0.01f, 0.99f - b1);
                var gap = Vector3.Distance(at, a + e1 * b1 + e2 * b2);
                if (gap >= best) continue;
                var q = Uv(t, b1, b2);
                if (Solid(q) < 0.5f) continue;
                var f = Flow(q);
                var way = InSpace(t, f);
                if (way.LengthSquared() < 1e-16f) continue;
                var same = Vector3.Dot(Vector3.Normalize(way), going);
                if (MathF.Abs(same) < 0.6f) continue;
                best = gap;
                tri = t;
                uv = q;
                dir = same < 0 ? -f : f;
                found = true;
            }
            return found;
        }

        private Vector3 InSpace(int t, Vector2 d) => alongU[t] * d.X + alongV[t] * d.Y;

        /// <summary>
        /// Follow the painted strands from a spot until the hair ends, both ways (long hair) or only outwards for
        /// <paramref name="reach"/> metres (fuzz). Ordered root to tip; S = distance from the root, metres.
        /// </summary>
        public List<(int Tri, float B1, float B2, float S)>? Walk(int tri, Vector2 uv, float reach = 0, Random? random = null)
        {
            if (!Bary(tri, uv, out var sb1, out var sb2)) return null;
            var all = new List<(int Tri, float B1, float B2)> { (tri, sb1, sb2) };
            Span<bool> cut = stackalloc bool[2];             // at the start and end of the list: does the sheet just stop there?
            for (var side = 0; side < (reach > 0 ? 1 : 2); side++)
            {
                var t = tri;
                var p = uv;
                var d = Flow(p);
                if (reach > 0)
                {
                    if (Vector3.Dot(InSpace(t, d), Position(tri, sb1, sb2) - anchor) < 0) d = -d;
                }
                else if (side == 1) { d = -d; all.Reverse(); (cut[0], cut[1]) = (cut[1], cut[0]); }
                float gone = 0;
                var crossed = 0;
                for (var steps = 0; steps < 400; steps++)
                {
                    var here = Flow(p);
                    if (Vector2.Dot(here, d) < 0) here = -here;                    // keep going the same way
                    var speed = InSpace(t, here).Length();
                    if (speed < 1e-6f) break;
                    var step = reach > 0 ? reach / 6 : Step;
                    var q = p + here * (step / speed);
                    var from = t;
                    var outside = !Locate(ref t, q, out var b1, out var b2);
                    if (outside)
                    {
                        t = from;
                        cut[1] = Solid(p) > 0.5f;
                        // The sheet just stops: go on along the sheet that continues this hair, if there is one.
                        if (cut[1] && reach <= 0 && crossed++ < 4 && NextSheet(ref t, ref p, ref d, all[^1]))
                        {
                            Bary(t, p, out b1, out b2);
                            all.Add((t, b1, b2));
                            cut[1] = false;
                            continue;
                        }
                    }
                    if (outside || alongU[t] == Vector3.Zero || Solid(q) < 0.1f) break;
                    d = here;
                    p = q;
                    all.Add((t, b1, b2));
                    gone += step;
                    if (reach > 0 && gone >= reach) break;
                }
            }
            if (random != null)
            {
                // A hairstyle is made of sheets that overlap like roof tiles. Where one just stops, real hair goes on under or
                // over the next: go on straight for a bit, each strand differently far (or they all end in one line).
                var rootFirst = Position(all[0].Tri, all[0].B1, all[0].B2).Y >= Position(all[^1].Tri, all[^1].B1, all[^1].B2).Y;
                for (var end = 0; end < 2; end++)
                {
                    all.Reverse();                                  // first the start of the list, then its end
                    if (!cut[end] || all.Count < 2) continue;
                    var isRoot = rootFirst == (end == 0);
                    var more = (float)random.NextDouble() * (isRoot ? 0.003f : 0.02f);
                    var (t, b1, b2) = all[^1];
                    var (t0, c1, c2) = all[^2];
                    var p = Uv(t, b1, b2);
                    var d = p - Uv(t0, c1, c2);
                    var length = InSpace(t, d).Length();
                    if (length < 1e-6f) continue;
                    for (var gone = Step; gone <= more; gone += Step)
                    {
                        p += d * (Step / length);
                        Bary(t, p, out b1, out b2);                 // outside the triangle: its plane goes on
                        all.Add((t, b1, b2));
                    }
                }
            }
            // Root first: long hair hangs, so its root is the higher end.
            if (reach <= 0 && Position(all[0].Tri, all[0].B1, all[0].B2).Y < Position(all[^1].Tri, all[^1].B1, all[^1].B2).Y) all.Reverse();
            var path = new List<(int Tri, float B1, float B2, float S)>(all.Count);
            float s = 0;
            var last = Position(all[0].Tri, all[0].B1, all[0].B2);
            foreach (var (t, b1, b2) in all)
            {
                var at = Position(t, b1, b2);
                s += Vector3.Distance(last, at);
                last = at;
                path.Add((t, b1, b2, s));
            }
            return path;
        }

        private Vector2 Flow(Vector2 uv) => Source.Picture?.FlowAt(uv) ?? new Vector2(1, 0);
    }
}
