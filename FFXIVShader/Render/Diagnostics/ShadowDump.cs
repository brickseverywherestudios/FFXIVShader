using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_USAGE;

namespace FFXIVShader.Render;

/// <summary>
/// One-off raw dump of everything the sun-shadow lookup depends on, from one frame, for offline
/// analysis: depth buffer, the game's sun-shadow mask, the shadow atlas, the copied cascade and
/// sun constants, and camera numbers. Files go to captures/shadowdump-TIME/. Causes one hitch.
/// </summary>
public sealed unsafe class ShadowDump
{
    public volatile bool Requested;
    public string Status { get; private set; } = "";
    public bool HasPending => pending.Count > 0;

    private readonly string outRoot;
    private readonly List<(string File, nint Staging, bool IsBuffer)> pending = new();
    private string meta = "";

    private readonly string prefix;
    private string metaFile = "info.txt";
    private (string File, string Text)[] extras = Array.Empty<(string, string)>();

    public ShadowDump(string outRoot, string prefix = "shadowdump")
    {
        this.outRoot = outRoot;
        this.prefix = prefix;
    }

    /// <summary>Render thread: queue GPU copies. Textures and buffers are raw D3D pointers.</summary>
    public void Queue(ID3D11DeviceContext* ctx, ID3D11Device* device,
                      (string File, nint Texture)[] textures, (string File, nint Buffer)[] buffers, string metaText,
                      string metaFileName = "info.txt", (string File, string Text)[]? extraFiles = null)
    {
        Requested = false;
        Release();
        meta = metaText;
        metaFile = metaFileName;
        extras = extraFiles ?? Array.Empty<(string, string)>();
        foreach (var (file, texPtr) in textures)
        {
            if (texPtr == 0) continue;
            var src = (ID3D11Texture2D*)texPtr;
            D3D11_TEXTURE2D_DESC d;
            src->GetDesc(&d);
            d.Usage = D3D11_USAGE_STAGING; d.BindFlags = 0; d.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ; d.MiscFlags = 0;
            ID3D11Texture2D* st;
            if (device->CreateTexture2D(&d, null, &st).FAILED) continue;
            ctx->CopyResource((ID3D11Resource*)st, (ID3D11Resource*)src);
            pending.Add((file, (nint)st, false));
        }
        foreach (var (file, bufPtr) in buffers)
        {
            if (bufPtr == 0) continue;
            var src = (ID3D11Buffer*)bufPtr;
            D3D11_BUFFER_DESC d;
            src->GetDesc(&d);
            var sd = new D3D11_BUFFER_DESC { ByteWidth = d.ByteWidth, Usage = D3D11_USAGE_STAGING, CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ };
            ID3D11Buffer* st;
            if (device->CreateBuffer(&sd, null, &st).FAILED) continue;
            ctx->CopyResource((ID3D11Resource*)st, (ID3D11Resource*)src);
            pending.Add((file, (nint)st, true));
        }
        Status = "Copied, reading back...";
    }

    /// <summary>Render thread at Present: read back and write files (off-thread).</summary>
    public void ReadbackIfPending(ID3D11DeviceContext* ctx)
    {
        if (pending.Count == 0) return;
        var files = new List<(string Name, byte[] Data)>();
        var info = new StringBuilder(meta);
        try
        {
            foreach (var (file, ptr, isBuffer) in pending)
            {
                D3D11_MAPPED_SUBRESOURCE map;
                if (ctx->Map((ID3D11Resource*)ptr, 0, D3D11_MAP_READ, 0, &map).FAILED) { info.AppendLine($"{file}: map failed"); continue; }
                try
                {
                    if (isBuffer)
                    {
                        D3D11_BUFFER_DESC d;
                        ((ID3D11Buffer*)ptr)->GetDesc(&d);
                        var f = (float*)map.pData;
                        var sb = new StringBuilder();
                        for (var i = 0; i < d.ByteWidth / 16; i++)
                            sb.AppendLine(string.Join(' ', f[i * 4].ToString("R", CultureInfo.InvariantCulture), f[i * 4 + 1].ToString("R", CultureInfo.InvariantCulture),
                                                           f[i * 4 + 2].ToString("R", CultureInfo.InvariantCulture), f[i * 4 + 3].ToString("R", CultureInfo.InvariantCulture)));
                        files.Add((file, Encoding.ASCII.GetBytes(sb.ToString())));
                    }
                    else
                    {
                        D3D11_TEXTURE2D_DESC d;
                        ((ID3D11Texture2D*)ptr)->GetDesc(&d);
                        var bpp = BytesPerPixel((uint)d.Format);
                        var rowBytes = (int)(d.Width * bpp);
                        var data = new byte[rowBytes * d.Height];
                        for (var y = 0; y < d.Height; y++)
                            new ReadOnlySpan<byte>((byte*)map.pData + y * map.RowPitch, rowBytes).CopyTo(data.AsSpan(y * rowBytes));
                        files.Add((file, data));
                        info.AppendLine($"{file}: {d.Width}x{d.Height} format {(uint)d.Format} ({RenderInfo.DxgiName((uint)d.Format)}) {bpp} bytes/pixel, rows tightly packed");
                    }
                }
                finally { ctx->Unmap((ID3D11Resource*)ptr, 0); }
            }
        }
        finally { Release(); }

        var dir = Path.Combine(outRoot, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}");
        files.Add((metaFile, Encoding.UTF8.GetBytes(info.ToString())));
        foreach (var (name, text) in extras) files.Add((name, Encoding.UTF8.GetBytes(text)));
        Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(dir);
                foreach (var (name, data) in files) File.WriteAllBytes(Path.Combine(dir, name), data);
                Status = "Saved.";
                Plugin.Log.Information($"Shadow dump written: {dir}");
            }
            catch (Exception e) { Status = "Write failed: " + e.Message; }
        });
    }

    private static uint BytesPerPixel(uint fmt) => fmt switch
    {
        44 or 45 or 46 or 39 or 40 or 41 or 87 or 88 or 28 => 4, // R24G8 family, R32, BGRA8, RGBA8
        53 or 54 or 55 or 56 or 57 => 2,                          // R16 family
        60 or 61 or 62 or 65 => 1,                                // R8 family
        10 or 2 => fmt == 10 ? 8u : 16u,                          // RGBA16F, RGBA32F
        _ => 4,
    };

    private void Release()
    {
        foreach (var (_, p, _) in pending) ((TerraFX.Interop.Windows.IUnknown*)p)->Release();
        pending.Clear();
    }
}
