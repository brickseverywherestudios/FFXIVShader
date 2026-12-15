using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_USAGE;

namespace FFXIVShader.Render;

/// <summary>
/// Copies the constant buffers bound to a shader stage (the numbers the game feeds its shaders:
/// matrices, light directions, ...) during a pass capture, and formats them as float4 rows.
/// Used to find data that ClientStructs doesn't expose, such as the sun's shadow-cascade matrices.
/// </summary>
public sealed unsafe class ConstantDumper
{
    private const int Slots = 14;
    private const uint MaxBytes = 8192;

    private readonly List<(string Label, int Slot, nint Staging, uint Size)> queued = new();

    public enum Stage { Vertex, Pixel }

    public void Reset()
    {
        foreach (var q in queued) ((TerraFX.Interop.Windows.IUnknown*)q.Staging)->Release();
        queued.Clear();
    }

    /// <summary>Render thread: queue GPU copies of every constant buffer bound to a stage right now.</summary>
    public void Queue(ID3D11DeviceContext* ctx, Stage stage, string label)
    {
        var buffers = stackalloc ID3D11Buffer*[Slots];
        if (stage == Stage.Vertex) ctx->VSGetConstantBuffers(0, Slots, buffers);
        else ctx->PSGetConstantBuffers(0, Slots, buffers);

        ID3D11Device* device;
        ctx->GetDevice(&device);
        try
        {
            for (var i = 0; i < Slots; i++)
            {
                if (buffers[i] == null) continue;
                D3D11_BUFFER_DESC desc;
                buffers[i]->GetDesc(&desc);
                var staging = new D3D11_BUFFER_DESC
                {
                    ByteWidth = desc.ByteWidth,
                    Usage = D3D11_USAGE_STAGING,
                    CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ,
                };
                ID3D11Buffer* copy;
                if (device->CreateBuffer(&staging, null, &copy).SUCCEEDED)
                {
                    ctx->CopyResource((ID3D11Resource*)copy, (ID3D11Resource*)buffers[i]);
                    queued.Add(($"{label} {(stage == Stage.Vertex ? "VS" : "PS")} cb{i}", i, (nint)copy, desc.ByteWidth));
                }
                buffers[i]->Release();
            }
        }
        finally { device->Release(); }
    }

    /// <summary>Render thread, end of the captured frame: read everything back (one short stall).</summary>
    public string ReadAll(ID3D11DeviceContext* ctx)
    {
        var sb = new StringBuilder();
        foreach (var (label, _, stagingPtr, size) in queued)
        {
            var staging = (ID3D11Buffer*)stagingPtr;
            D3D11_MAPPED_SUBRESOURCE map;
            if (ctx->Map((ID3D11Resource*)staging, 0, D3D11_MAP_READ, 0, &map).FAILED)
            {
                sb.AppendLine($"--- {label}: map failed");
                continue;
            }
            try
            {
                var bytes = Math.Min(size, MaxBytes);
                sb.AppendLine($"--- {label} ({size} bytes{(bytes < size ? $", first {bytes} shown" : "")})");
                var f = (float*)map.pData;
                for (var row = 0; row < bytes / 16; row++)
                {
                    sb.Append($"  c{row,-3}");
                    for (var c = 0; c < 4; c++)
                        sb.Append(' ').Append(f[row * 4 + c].ToString("0.######", CultureInfo.InvariantCulture).PadLeft(14));
                    sb.AppendLine();
                }
            }
            finally { ctx->Unmap((ID3D11Resource*)staging, 0); }
        }
        Reset();
        return sb.ToString();
    }
}
