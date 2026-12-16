using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;

namespace FFXIVShader.Render;

/// <summary>
/// The zone's grass for our 3D copy, read from the game's own files (docs/findings.md, "Grass"): flat cards that each show one
/// column of a picture, and small bush models. It stands still: the game's wind moves the drawn grass only.
/// </summary>
internal static class GrassCapture
{
    /// <summary>A zone can have over two million cards. Above this many, plants are left out evenly.</summary>
    private const int MostCards = 700_000;
    private const int FileHead = 0x60, PatchHead = 100, PlantSize = 26, Kinds = 36, CardKinds = 3, Columns = 8;

    private readonly record struct Plant(Vector3 Position, Quaternion Turn, float A, float B, int Slot, int Kind);

    /// <summary>Adds the grass to a capture. Returns a line for the log.</summary>
    public static string Add(Lumina.GameData data, WorldCapture.Result result, Func<string, WorldCapture.Geometry?> loadModel, Func<string, int> loadPicture)
    {
        var plate = result.Instances.FirstOrDefault(i => i.IsTerrain).Path;
        var cut = plate?.IndexOf("/bgplate/", StringComparison.OrdinalIgnoreCase) ?? -1;
        if (cut < 0) return "no terrain, no grass";
        var folder = plate![..cut] + "/grass/";
        if (!data.FileExists(folder + "grass_zone_data.gzd")) return "this zone has no grass";
        var zone = data.GetFile(folder + "grass_zone_data.gzd")!.Data;

        var plants = new List<Plant>();
        for (var x = 0; x < 64; x++)
        for (var y = 0; y < 32; y++)
        for (var z = 0; z < 64; z++)
            foreach (var density in "hml")                              // three steps that add up, not levels of detail
            {
                var path = $"{folder}{x:000}_{y:000}_{z:000}_{density}.ggd";
                if (data.FileExists(path)) Read(data.GetFile(path)!.Data, plants);
            }

        // Materials for the cards, models for the bushes.
        var materials = new int[CardKinds];
        for (var i = 0; i < CardKinds; i++)
        {
            materials[i] = -1;
            var name = zone.Length >= 16 + (i + 1) * 32 ? Text(zone, 16 + i * 32, 32) : "";
            var picture = name.Length == 0 ? -1 : loadPicture(folder + name + ".tex");
            if (picture < 0) continue;
            materials[i] = result.Materials.Count;
            result.Materials.Add(new WorldCapture.MaterialInfo(picture, 0.5f, Vector3.One, Vector3.Zero));
        }
        var bushes = new List<string>();
        for (var o = 0x7C; o + 256 <= zone.Length && Text(zone, o, 256) is var name && name.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase); o += 256) bushes.Add(name);

        // Cards: one model per 64 m square, one mesh per picture.
        var cards = plants.Where(p => p.Slot < CardKinds && materials[p.Slot] >= 0).ToList();
        var keep = Math.Min(1.0, MostCards / (double)Math.Max(1, cards.Count));
        var kept = cards.Where((_, i) => (long)((i + 1) * keep) > (long)(i * keep)).ToList();
        foreach (var square in kept.GroupBy(p => (X: (int)MathF.Floor(p.Position.X / 64), Z: (int)MathF.Floor(p.Position.Z / 64))))
        {
            var corner = new Vector3(square.Key.X * 64, 0, square.Key.Z * 64);
            var list = square.OrderBy(p => p.Slot).ToList();
            var g = new WorldCapture.Geometry
            {
                Path = $"grass {square.Key.X} {square.Key.Z}", Positions = new float[list.Count * 12], Uvs = new float[list.Count * 32],
                Indices = new uint[list.Count * 6], Min = new Vector3(float.MaxValue), Max = new Vector3(float.MinValue),
            };
            for (var i = 0; i < list.Count; i++)
            {
                var p = list[i];
                for (var c = 0; c < 4; c++)                             // bottom left, bottom right, top left, top right
                {
                    float right = c & 1, up = c >> 1;
                    var at = p.Position - corner + Vector3.Transform(new Vector3((right - 0.5f) * p.B, up * p.A, 0), p.Turn);
                    at.CopyTo(g.Positions, i * 12 + c * 3);
                    var uv = i * 32 + c * 8;
                    g.Uvs[uv] = (p.Kind + 0.02f + right * 0.96f) / Columns;
                    g.Uvs[uv + 1] = 0.99f - up * 0.98f;
                    g.Uvs[uv + 3] = 1;                                  // normal straight up (octahedral 0, 1), as the game lights its grass
                    g.Min = Vector3.Min(g.Min, at);
                    g.Max = Vector3.Max(g.Max, at);
                }
                var v = (uint)(i * 4);
                new[] { v, v + 1, v + 2, v + 2, v + 1, v + 3 }.CopyTo(g.Indices, i * 6);
            }
            for (int slot = 0, start = 0; slot < CardKinds; slot++)
            {
                var n = list.Count(p => p.Slot == slot);
                if (n > 0) g.Parts.Add(new WorldCapture.Part((uint)(start * 6), (uint)(n * 6), materials[slot]));
                start += n;
            }
            result.Geometries[g.Path] = g;
            result.Triangles += g.Indices.Length / 3;
            result.Instances.Add(new WorldCapture.Instance(g.Path, Matrix4x4.CreateTranslation(corner), false, default));
        }

        var placed = 0;
        foreach (var p in plants.Where(p => p.Slot >= CardKinds && p.Kind < bushes.Count))
        {
            var path = bushes[p.Kind];
            if (!result.Geometries.TryGetValue(path, out var g))
            {
                g = loadModel(path);
                if (g == null) result.FailedModels++;
                result.Geometries[path] = g ??= new WorldCapture.Geometry { Path = path };
                result.Triangles += g.Indices.Length / 3;
            }
            if (g.Indices.Length == 0) continue;
            var world = Matrix4x4.CreateScale(p.A) * Matrix4x4.CreateFromQuaternion(p.Turn) * Matrix4x4.CreateTranslation(p.Position);
            result.Instances.Add(new WorldCapture.Instance(path, world, false, default));
            placed++;
        }
        return $"{kept.Count:N0} of {cards.Count:N0} cards, {placed:N0} bushes";
    }

    /// <summary>One .ggd file: an origin, then patches of plants, sorted by kind.</summary>
    private static void Read(byte[] d, List<Plant> plants)
    {
        if (d.Length < FileHead) return;
        float Half(int o) => (float)BitConverter.ToHalf(d, o);
        var origin = new Vector3(BitConverter.ToSingle(d, 0x44), BitConverter.ToSingle(d, 0x48), BitConverter.ToSingle(d, 0x4C));
        for (var at = FileHead; at + PatchHead <= d.Length && d[at] == 'd' && d[at + 1] == 'g' && d[at + 2] == 's';)
        {
            var o = at + PatchHead;
            for (var slot = 0; slot < Kinds; slot++)
            {
                int count = BitConverter.ToUInt16(d, at + 28 + slot * 2);
                for (var i = 0; i < count; i++, o += PlantSize)
                {
                    if (o + PlantSize > d.Length) return;
                    var turn = new Quaternion(Half(o + 6), Half(o + 8), Half(o + 10), Half(o + 12));
                    var p = new Plant(origin + new Vector3(Half(o), Half(o + 2), Half(o + 4)), turn, Half(o + 14), Half(o + 16), slot, d[o + 22]);
                    if (turn.LengthSquared() > 0.5f && float.IsFinite(p.A + p.B + p.Position.LengthSquared())) plants.Add(p with { Turn = Quaternion.Normalize(turn) });
                }
            }
            at = o;
        }
    }

    private static string Text(byte[] d, int at, int length) => Encoding.ASCII.GetString(d, at, length).Split('\0')[0];
}
