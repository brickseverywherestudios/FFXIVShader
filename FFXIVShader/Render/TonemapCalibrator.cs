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
/// Records the game's own tonemap curve: copies the HDR images and the game's 8-bit tonemapped
/// result from the same frame (right after the game's tonemap pass, before ours), then reads back a
/// grid of pixels and writes the pairs to a CSV file. One-off; causes a single short hitch.
/// </summary>
public sealed unsafe class TonemapCalibrator : IDisposable
{
    private const int GridX = 32, GridY = 18;

    public volatile bool Requested;
    public string Status { get; private set; } = "";
    public string? LastFile { get; private set; }

    private readonly string outDir;
    private ID3D11DeviceContext* ctx;
    private ID3D11Device* device;
    private readonly List<(string Name, nint Staging)> pending = new();

    public TonemapCalibrator(string outDir)
    {
        this.outDir = outDir;
        try { D3DUtil.GetGameDevice(out ctx, out device); }
        catch (Exception e) { Status = "Unavailable: " + e.Message; }
    }

    /// <summary>Render thread, right after the game's tonemap pass. Queues GPU copies of ID3D11Texture2D*s.</summary>
    public void CopyNow(params (string Name, nint Texture)[] textures)
    {
        Requested = false;
        if (device == null) return;
        ReleasePending();
        foreach (var (name, texPtr) in textures)
        {
            if (texPtr == 0) continue;
            var src = (ID3D11Texture2D*)texPtr;
            D3D11_TEXTURE2D_DESC desc;
            src->GetDesc(&desc);
            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ;
            desc.MiscFlags = 0;
            ID3D11Texture2D* staging;
            if (device->CreateTexture2D(&desc, null, &staging).FAILED) continue;
            ctx->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)src);
            pending.Add((name, (nint)staging));
        }
        Status = pending.Count > 0 ? "Copied, reading back..." : "Nothing to copy.";
    }

    /// <summary>Render thread, at Present of the same frame: read the copies and write the file.</summary>
    public void ReadbackIfPending()
    {
        if (pending.Count == 0) return;
        try
        {
            var columns = new List<(string Name, float[] Values)>(); // per texture: GridX*GridY*3 values
            foreach (var (name, stagingPtr) in pending)
            {
                var staging = (ID3D11Texture2D*)stagingPtr;
                D3D11_TEXTURE2D_DESC desc;
                staging->GetDesc(&desc);
                if (desc.Height == 1)
                {
                    DumpRow(name, staging); // lookup strips (e.g. the game's tone curve): keep every texel
                    continue;
                }
                var values = Sample(staging, out var fmt);
                if (values != null) columns.Add(($"{name}[{RenderInfo.DxgiName(fmt)}]", values));
            }
            WriteCsv(columns);
        }
        catch (Exception e)
        {
            Status = "Readback failed: " + e.Message;
            Plugin.Log.Error(e, "Tonemap calibration readback");
        }
        finally { ReleasePending(); }
    }

    private void DumpRow(string name, ID3D11Texture2D* staging)
    {
        D3D11_TEXTURE2D_DESC desc;
        staging->GetDesc(&desc);
        if ((uint)desc.Format != 10) return; // R16G16B16A16_FLOAT only
        D3D11_MAPPED_SUBRESOURCE map;
        if (ctx->Map((ID3D11Resource*)staging, 0, D3D11_MAP_READ, 0, &map).FAILED) return;
        var sb = new StringBuilder("i,r,g,b,a\n");
        try
        {
            var h = (Half*)map.pData;
            for (var x = 0; x < desc.Width; x++)
                sb.Append(x).Append(',')
                  .Append(((float)h[x * 4]).ToString("0.######", CultureInfo.InvariantCulture)).Append(',')
                  .Append(((float)h[x * 4 + 1]).ToString("0.######", CultureInfo.InvariantCulture)).Append(',')
                  .Append(((float)h[x * 4 + 2]).ToString("0.######", CultureInfo.InvariantCulture)).Append(',')
                  .Append(((float)h[x * 4 + 3]).ToString("0.######", CultureInfo.InvariantCulture)).Append('\n');
        }
        finally { ctx->Unmap((ID3D11Resource*)staging, 0); }
        var text = sb.ToString();
        var path = Path.Combine(outDir, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        Task.Run(() => { try { Directory.CreateDirectory(outDir); File.WriteAllText(path, text); } catch { } });
    }

    private float[]? Sample(ID3D11Texture2D* staging, out uint format)
    {
        D3D11_TEXTURE2D_DESC desc;
        staging->GetDesc(&desc);
        format = (uint)desc.Format;
        D3D11_MAPPED_SUBRESOURCE map;
        if (ctx->Map((ID3D11Resource*)staging, 0, D3D11_MAP_READ, 0, &map).FAILED) return null;
        try
        {
            var values = new float[GridX * GridY * 3];
            for (var gy = 0; gy < GridY; gy++)
            for (var gx = 0; gx < GridX; gx++)
            {
                var x = (int)((gx + 0.5f) * desc.Width / GridX);
                var y = (int)((gy + 0.5f) * desc.Height / GridY);
                var row = (byte*)map.pData + y * map.RowPitch;
                var i = (gy * GridX + gx) * 3;
                switch (format)
                {
                    case 10: // R16G16B16A16_FLOAT
                        var h = (Half*)(row + x * 8);
                        values[i] = (float)h[0]; values[i + 1] = (float)h[1]; values[i + 2] = (float)h[2];
                        break;
                    case 87: case 88: // B8G8R8A8 / B8G8R8X8
                        var b = row + x * 4;
                        values[i] = b[2] / 255f; values[i + 1] = b[1] / 255f; values[i + 2] = b[0] / 255f;
                        break;
                    case 28: // R8G8B8A8
                        var r = row + x * 4;
                        values[i] = r[0] / 255f; values[i + 1] = r[1] / 255f; values[i + 2] = r[2] / 255f;
                        break;
                    case 41: // R32_FLOAT
                        values[i] = values[i + 1] = values[i + 2] = *(float*)(row + x * 4);
                        break;
                    default:
                        return null;
                }
            }
            return values;
        }
        finally { ctx->Unmap((ID3D11Resource*)staging, 0); }
    }

    private void WriteCsv(List<(string Name, float[] Values)> columns)
    {
        var sb = new StringBuilder();
        sb.Append("x,y");
        foreach (var (name, _) in columns) sb.Append($",{name}.r,{name}.g,{name}.b");
        sb.AppendLine();
        for (var gy = 0; gy < GridY; gy++)
        for (var gx = 0; gx < GridX; gx++)
        {
            var i = (gy * GridX + gx) * 3;
            sb.Append(gx).Append(',').Append(gy);
            foreach (var (_, v) in columns)
                for (var c = 0; c < 3; c++)
                    sb.Append(',').Append(v[i + c].ToString("0.######", CultureInfo.InvariantCulture));
            sb.AppendLine();
        }
        var text = sb.ToString();
        Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(outDir);
                var path = Path.Combine(outDir, $"tonemap-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
                File.WriteAllText(path, text);
                LastFile = path;
                Status = "Saved.";
                Plugin.Log.Information($"Tonemap calibration written: {path}");
            }
            catch (Exception e) { Status = "Write failed: " + e.Message; }
        });
    }

    private void ReleasePending()
    {
        foreach (var (_, p) in pending) ((TerraFX.Interop.Windows.IUnknown*)p)->Release();
        pending.Clear();
    }

    public void Dispose()
    {
        ReleasePending();
        D3DUtil.Release(ref device);
        D3DUtil.Release(ref ctx);
    }
}
