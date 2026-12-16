using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.Versioning;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Shader;
using Lumina.Data.Files;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FFXIVShader.Render;

/// <summary>
/// The real surface colours of the player's character for our 3D copy: one picture per material, mixed the way the
/// game's own shaders do it (docs/findings.md, "Character colours"), with the live dyes, skin tone and hair colours.
/// <see cref="Collect"/> reads what is needed from the game (render thread); <see cref="Bake"/> loads and mixes (worker).
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public static unsafe class CharacterTextures
{
    // Sampler names as the game's CRC ids.
    private const uint Normal = 0x0C5EC1F1, Mask = 0x8A4E82B6, Diffuse = 0x115306BE, Index = 0x565F8FD8;
    private const int MaterialsPerSlot = 10, TableWidth = 8, TableRows = 32;

    /// <summary>One material as worn right now.</summary>
    public sealed class Source
    {
        public string Shader = "";
        public Dictionary<uint, string> Textures = new();   // sampler id -> resolved path (mods included)
        public Vector3[]? Table;                             // 32 rows: the dyed colours (linear)
        public Vector3 Skin = Vector3.One, Hair = Vector3.One, Highlight = Vector3.One;
    }

    /// <summary>A mixed picture: BGRA, colour stored as its square root (like the game's G-buffer), alpha = how solid.</summary>
    public sealed class Baked
    {
        public int Width, Height;
        public byte[] Bgra = Array.Empty<byte>();
        public bool Cutout;
        public HairPicture? Hair;                            // hair only: what strands need (StrandGrowth)
        public Vector3 Average;                              // linear
    }

    /// <summary>Changes when the materials, dyes or body colours change (not when the character merely moves).</summary>
    public static long Fingerprint(CharacterBase* chara)
    {
        var h = new HashCode();
        for (var s = 0; s < chara->SlotCount; s++)
        {
            var model = chara->Models[s];
            if (model == null) continue;
            for (var m = 0; m < model->MaterialCount; m++)
            {
                var mat = model->Materials[m];
                h.Add(mat == null ? 0 : (nint)mat->MaterialResourceHandle);
                if (chara->ColorTableTextures != null && m < MaterialsPerSlot) h.Add((nint)chara->ColorTableTextures[s * MaterialsPerSlot + m]);
            }
        }
        if (BodyColours(chara) is { } c) { h.Add(c.SkinColor.X); h.Add(c.SkinColor.Y); h.Add(c.SkinColor.Z); h.Add(c.MainColor.X); h.Add(c.MainColor.Y); h.Add(c.MainColor.Z); h.Add(c.MeshColor.X); h.Add(c.MeshColor.Y); h.Add(c.MeshColor.Z); }
        return h.ToHashCode();
    }

    /// <summary>Render thread: what one model slot's materials are made of (null where a material isn't loaded).</summary>
    /// <param name="later">If given (any thread), dye tables aren't read but listed here, with a reference held:
    /// <see cref="BeginTable"/>, <see cref="EndTable"/>.</param>
    public static Source?[] Collect(CharacterBase* chara, int slot, List<(Source, nint)>? later = null)
    {
        var model = chara->Models[slot];
        var result = new Source?[model == null ? 0 : model->MaterialCount];
        for (var m = 0; m < result.Length; m++)
        {
            var mat = model->Materials[m];
            if (mat == null || mat->MaterialResourceHandle == null) continue;
            var src = new Source { Shader = mat->MaterialResourceHandle->ShpkName.ToString() };
            var names = new Dictionary<uint, uint>();        // the game's running number for a sampler -> its name's CRC
            var package = mat->MaterialResourceHandle->ShaderPackageResourceHandle;
            if (package != null && package->ShaderPackage != null)
            {
                foreach (var sampler in package->ShaderPackage->SamplersSpan) names[sampler.Id] = sampler.CRC;
                foreach (var texture in package->ShaderPackage->TexturesSpan) names.TryAdd(texture.Id, texture.CRC);
            }
            for (var t = 0; t < mat->TextureCount; t++)
            {
                var tex = mat->Textures[t];
                if (tex.Texture != null && names.TryGetValue(tex.Id, out var crc)) src.Textures[crc] = tex.Texture->ResourceHandle.FileName.ToString();
            }
            if (chara->ColorTableTextures != null && m < MaterialsPerSlot)
            {
                var table = chara->ColorTableTextures[slot * MaterialsPerSlot + m];
                if (later == null) src.Table = ReadTable(table);
                else if (table != null && table->D3D11Texture2D != null)
                {
                    ((ID3D11Texture2D*)table->D3D11Texture2D)->AddRef();
                    later.Add((src, (nint)table->D3D11Texture2D));
                }
            }
            if (BodyColours(chara) is { } c)
            {
                src.Skin = new Vector3(c.SkinColor.X, c.SkinColor.Y, c.SkinColor.Z);
                src.Hair = new Vector3(c.MainColor.X, c.MainColor.Y, c.MainColor.Z);
                src.Highlight = new Vector3(c.MeshColor.X, c.MeshColor.Y, c.MeshColor.Z);
            }
            result[m] = src;
        }
        return result;
    }

    private static CustomizeParameter? BodyColours(CharacterBase* chara)
    {
        if (chara->GetModelType() != CharacterBase.ModelType.Human) return null;
        var buffer = ((Human*)chara)->CustomizeParameterCBuffer;
        if (buffer == null) return null;
        var p = (CustomizeParameter*)buffer->TryGetSourcePointer();
        return p == null ? null : *p;
    }

    /// <summary>The diffuse column of a live (dyed) colour table: 8 x 32 half floats. One short stall, only after a change.</summary>
    private static Vector3[]? ReadTable(FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture* table)
    {
        if (table == null || table->D3D11Texture2D == null) return null;
        var source = (ID3D11Texture2D*)table->D3D11Texture2D;
        source->AddRef();
        return EndTable(BeginTable((nint)source));
    }

    /// <summary>Render thread: start copying a dye table to where the CPU can read it. Takes over the reference. 0 if it isn't one.</summary>
    public static nint BeginTable(nint texture)
    {
        var source = (ID3D11Texture2D*)texture;
        D3D11_TEXTURE2D_DESC d;
        source->GetDesc(&d);
        if (d.Format != DXGI_FORMAT_R16G16B16A16_FLOAT || d.Width != TableWidth || d.Height != TableRows) { source->Release(); return 0; }
        d.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        d.BindFlags = 0;
        d.MiscFlags = 0;
        d.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        D3DUtil.GetGameDevice(out var ctx, out var device);
        ID3D11Texture2D* staging = null;
        try
        {
            if (device->CreateTexture2D(&d, null, &staging).FAILED) return 0;
            ctx->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)source);
            return (nint)staging;
        }
        finally { source->Release(); ctx->Release(); device->Release(); }
    }

    /// <summary>Render thread: the copied table (waits for the graphics card if that was only just asked for).</summary>
    public static Vector3[]? EndTable(nint copy)
    {
        if (copy == 0) return null;
        var staging = (ID3D11Texture2D*)copy;
        D3DUtil.GetGameDevice(out var ctx, out var device);
        try
        {
            D3D11_MAPPED_SUBRESOURCE map;
            if (ctx->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &map).FAILED) return null;
            var rows = new Vector3[TableRows];
            for (var r = 0; r < TableRows; r++)
            {
                var p = (Half*)((byte*)map.pData + r * map.RowPitch);
                rows[r] = new Vector3((float)p[0], (float)p[1], (float)p[2]);
            }
            ctx->Unmap((ID3D11Resource*)staging, 0);
            return rows;
        }
        finally { D3DUtil.Release(ref staging); ctx->Release(); device->Release(); }
    }

    // ---------------------------------------------------------------- mixing (worker thread)

    private sealed class Picture
    {
        public int Width, Height;
        public byte[] Bgra = Array.Empty<byte>();

        public Vector4 Nearest(float u, float v)
        {
            var i = (Math.Min((int)(v * Height), Height - 1) * Width + Math.Min((int)(u * Width), Width - 1)) * 4;
            return new Vector4(Bgra[i + 2], Bgra[i + 1], Bgra[i], Bgra[i + 3]) / 255f;
        }
    }

    /// <summary>Null when this material's shader isn't known (its learned average colour is used then).</summary>
    /// <param name="most">Largest side of the picture, for a small one (other characters); 0 = full.</param>
    public static Baked? Bake(Source src, int most = 0)
    {
        var skin = src.Shader == "skin.shpk";
        var hair = src.Shader == "hair.shpk";
        var gear = src.Shader is "character.shpk" or "characterlegacy.shpk" or "characterscroll.shpk";
        if (!skin && !hair && !gear) return null;

        // The index picture holds row numbers: only its full size makes sense, unfiltered.
        var normal = Load(src, Normal, most > 0 ? most : hair ? 1024 : 512);
        var mask = Load(src, Mask, most > 0 ? most : 512);
        var diffuse = Load(src, Diffuse, most > 0 ? most : 512);
        var index = gear ? Load(src, Index, 4096) : null;
        var size = skin ? diffuse : normal;
        if (size == null || (gear && (index == null || src.Table == null))) return null;
        if (most > 0 && Math.Max(size.Width, size.Height) > most)          // no small enough version in the file: only every nth pixel
            size = new Picture { Width = Math.Min(size.Width, most), Height = Math.Min(size.Height, most) };

        var result = new Baked { Width = size.Width, Height = size.Height, Bgra = new byte[size.Width * size.Height * 4], Cutout = hair };
        var sum = Vector3.Zero;
        float total = 0;
        for (var y = 0; y < size.Height; y++)
        for (var x = 0; x < size.Width; x++)
        {
            float u = (x + 0.5f) / size.Width, v = (y + 0.5f) / size.Height;
            var n = normal?.Nearest(u, v) ?? new Vector4(0.5f, 0.5f, 1, 1);
            Vector3 colour;
            var solid = 1f;
            if (skin)
            {
                colour = Square(diffuse!.Nearest(u, v)) * Vector3.Lerp(Vector3.One, src.Skin, n.Z);
            }
            else if (hair)
            {
                var m = mask?.Nearest(u, v).W ?? 1;
                colour = Vector3.Lerp(src.Hair, src.Highlight, Math.Clamp((n.Z - 0.015f) * 1.015228f, 0, 1)) * (m * m);
                solid = n.W;
            }
            else
            {
                var i = index!.Nearest(u, v);
                var pair = Math.Min((int)((i.X * 255 + 8) / 17), 15);
                colour = Vector3.Lerp(src.Table![pair * 2], src.Table[pair * 2 + 1], 1 - i.Y);
                if (diffuse != null) colour *= Square(diffuse.Nearest(u, v));
                else if (mask != null && mask.Nearest(u, v).Z is var dark) colour *= dark * dark;
            }
            colour = Vector3.Clamp(colour, Vector3.Zero, Vector3.One);
            sum += colour * solid;
            total += solid;
            var o = (y * size.Width + x) * 4;
            result.Bgra[o] = (byte)(MathF.Sqrt(colour.Z) * 255 + 0.5f);
            result.Bgra[o + 1] = (byte)(MathF.Sqrt(colour.Y) * 255 + 0.5f);
            result.Bgra[o + 2] = (byte)(MathF.Sqrt(colour.X) * 255 + 0.5f);
            result.Bgra[o + 3] = (byte)(solid * 255 + 0.5f);
        }
        result.Average = total > 0 ? sum / total : Vector3.Zero;
        if (hair && most == 0 && Load(src, Mask, 1024) is { } paint)
        {
            byte[] solid = new byte[size.Width * size.Height], strands = new byte[solid.Length];
            for (var i = 0; i < solid.Length; i++)
            {
                float u = (i % size.Width + 0.5f) / size.Width, v = (i / size.Width + 0.5f) / size.Height;
                solid[i] = result.Bgra[i * 4 + 3];
                strands[i] = (byte)(paint.Nearest(u, v).W * 255 + 0.5f);
            }
            result.Hair = HairPicture.From(size.Width, size.Height, solid, strands);
        }
        return result;
    }

    private static Vector3 Square(Vector4 c) => new(c.X * c.X, c.Y * c.Y, c.Z * c.Z);

    /// <summary>The largest mip not above <paramref name="maxSide"/> pixels. Paths may be "|prefix|C:\...\file.tex" (mods).</summary>
    private static Picture? Load(Source src, uint sampler, int maxSide)
    {
        if (!src.Textures.TryGetValue(sampler, out var path) || path.Length == 0) return null;
        try
        {
            if (path.StartsWith('|') && path.IndexOf('|', 1) is var end and > 0) path = path[(end + 1)..];
            var data = Plugin.DataManager.GameData;
            var tex = Path.IsPathRooted(path) ? data.GetFileFromDisk<TexFile>(path) : data.GetFile<TexFile>(path);
            if (tex == null) return null;
            var buffer = tex.TextureBuffer;
            var mip = 0;
            while (mip + 1 < tex.Header.MipCount && Math.Max(buffer.WidthOfMipmap(mip), buffer.HeightOfMipmap(mip)) > maxSide) mip++;
            var p = buffer.Filter(mip, 0, TexFile.TextureFormat.B8G8R8A8);
            return new Picture { Width = p.Width, Height = p.Height, Bgra = p.RawData };
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"Character texture {path}: {e.Message}");
            return null;
        }
    }

    // ---------------------------------------------------------------- for the graphics card

    /// <summary>
    /// Layout of t25: per mesh 16 bytes (first texel, width | height &lt;&lt; 16, 1 = has a picture + 2 = has gaps, 0), then all
    /// texels (BGRA). Pictures shared between meshes are stored once.
    /// </summary>
    public static byte[] Pack(IReadOnlyList<Baked?> perMesh)
    {
        var at = (uint)perMesh.Count * 4;
        var offsets = new Dictionary<Baked, uint>();
        foreach (var b in perMesh.OfType<Baked>())
            if (offsets.TryAdd(b, at)) at += (uint)(b.Width * b.Height);
        var pool = new byte[Math.Max(16, at * 4L)];
        for (var i = 0; i < perMesh.Count; i++)
        {
            if (perMesh[i] is not { } b) continue;
            BitConverter.TryWriteBytes(pool.AsSpan(i * 16), offsets[b]);
            BitConverter.TryWriteBytes(pool.AsSpan(i * 16 + 4), (uint)b.Width | (uint)b.Height << 16);
            BitConverter.TryWriteBytes(pool.AsSpan(i * 16 + 8), b.Cutout ? 3u : 1u);
        }
        foreach (var (b, o) in offsets) b.Bgra.CopyTo(pool, o * 4L);
        return pool;
    }
}
