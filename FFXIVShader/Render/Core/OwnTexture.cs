using System;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_USAGE;

namespace FFXIVShader.Render;

/// <summary>A texture we own that passes can render into and read from (intermediate results).</summary>
public sealed unsafe class OwnTexture : IDisposable
{
    public ID3D11RenderTargetView* Rtv { get; private set; }
    public ID3D11ShaderResourceView* Srv { get; private set; }
    public ID3D11Texture2D* Texture => tex;
    public uint Width { get; private set; }
    public uint Height { get; private set; }

    private ID3D11Texture2D* tex;
    private readonly DXGI_FORMAT format;

    public OwnTexture(DXGI_FORMAT format) => this.format = format;

    /// <summary>Views (RTV if allowed, SRV) onto an existing texture, e.g. one shared with DX12. Null on failure.</summary>
    public static OwnTexture? Wrap(ID3D11Device* device, ID3D11Texture2D* existing)
    {
        D3D11_TEXTURE2D_DESC desc;
        existing->GetDesc(&desc);
        var w = new OwnTexture(desc.Format);
        ID3D11ShaderResourceView* s;
        if (device->CreateShaderResourceView((ID3D11Resource*)existing, null, &s).FAILED) return null;
        w.Srv = s;
        if ((desc.BindFlags & (uint)D3D11_BIND_RENDER_TARGET) != 0)
        {
            ID3D11RenderTargetView* r;
            if (device->CreateRenderTargetView((ID3D11Resource*)existing, null, &r).SUCCEEDED) w.Rtv = r;
        }
        existing->AddRef();
        w.tex = existing;
        w.Width = desc.Width;
        w.Height = desc.Height;
        return w;
    }

    /// <summary>(Re)create at the given size if needed. Returns false on failure.</summary>
    public bool Ensure(ID3D11Device* device, uint width, uint height)
    {
        if (tex != null && Width == width && Height == height) return true;
        Release();
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0), Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE),
        };
        ID3D11Texture2D* t;
        if (device->CreateTexture2D(&desc, null, &t).FAILED) return false;
        ID3D11RenderTargetView* r;
        ID3D11ShaderResourceView* s;
        if (device->CreateRenderTargetView((ID3D11Resource*)t, null, &r).FAILED)
        {
            t->Release();
            return false;
        }
        if (device->CreateShaderResourceView((ID3D11Resource*)t, null, &s).FAILED)
        {
            r->Release();
            t->Release();
            return false;
        }
        tex = t; Rtv = r; Srv = s; Width = width; Height = height;
        return true;
    }

    private void Release()
    {
        var s = Srv; D3DUtil.Release(ref s); Srv = null;
        var r = Rtv; D3DUtil.Release(ref r); Rtv = null;
        D3DUtil.Release(ref tex);
        Width = Height = 0;
    }

    public void Dispose() => Release();
}
