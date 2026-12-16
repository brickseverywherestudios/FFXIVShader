using System;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D_PRIMITIVE_TOPOLOGY;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_CULL_MODE;
using static TerraFX.Interop.DirectX.D3D11_FILL_MODE;
using static TerraFX.Interop.DirectX.D3D11_FILTER;
using static TerraFX.Interop.DirectX.D3D11_TEXTURE_ADDRESS_MODE;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace FFXIVShader.Render;

/// <summary>
/// One fullscreen pixel-shader pass drawn into one of the game's textures: the building block
/// for every screen-space effect. Handles shaders, samplers, constants, our render-target view
/// onto the game texture, and the full state save/restore around the draw.
///
/// Shader contract: write PSMain(VsOut i) (VsOut comes from D3DUtil.FullscreenVs);
/// s0 = point/clamp sampler, s1 = linear/clamp sampler, s2 = linear/wrap sampler (tiling noise), b0 = the constants struct.
/// </summary>
public sealed unsafe class FullscreenPass : IDisposable
{
    public bool Ready { get; private set; }
    public string? Error { get; private set; }

    private readonly string name;
    private ID3D11DeviceContext* ctx;
    private ID3D11Device* device;
    private ID3D11VertexShader* vs;
    private ID3D11PixelShader* ps;
    private ID3D11SamplerState* pointSampler;
    private ID3D11SamplerState* linearSampler;
    private ID3D11SamplerState* wrapSampler;
    private ID3D11RasterizerState* rasterizer;
    private ID3D11BlendState* blend;
    private ID3D11Buffer* constants;
    private readonly uint constantsSize;
    private readonly StateBlock state = new();

    private ID3D11Texture2D* rtvTexture; // compared only, not AddRef'd
    private ID3D11RenderTargetView* rtv;
    private ID3D11Texture2D* dsvTexture; // compared only, not AddRef'd
    private ID3D11DepthStencilView* dsv;
    private ID3D11DepthStencilState* writeDepth;

    /// <param name="pixelShaderHlsl">Shader source without the vertex shader; it is appended.</param>
    /// <param name="constantsSize">Size of the constants struct in bytes (multiple of 16).</param>
    /// <param name="blendDesc">How the output combines with the target (see the helpers below).</param>
    public FullscreenPass(string name, string pixelShaderHlsl, int constantsSize, D3D11_RENDER_TARGET_BLEND_DESC blendDesc)
    {
        this.name = name;
        this.constantsSize = (uint)constantsSize;
        try
        {
            Init(D3DUtil.FullscreenVs + pixelShaderHlsl, blendDesc);
            Ready = true;
        }
        catch (Exception e)
        {
            Error = e.Message;
            Plugin.Log.Error(e, $"{name}: init failed");
        }
    }

    /// <summary>Replace colour channels outright, keep the target's alpha (the game may store data there).</summary>
    public static D3D11_RENDER_TARGET_BLEND_DESC OverwriteRgb() => new()
    {
        BlendEnable = false,
        RenderTargetWriteMask = (byte)(D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED |
                                       D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_GREEN |
                                       D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_BLUE),
    };

    /// <summary>Blend the output's colour over the target by its alpha; keep the target's alpha.</summary>
    public static D3D11_RENDER_TARGET_BLEND_DESC AlphaBlendRgb() => new()
    {
        BlendEnable = true,
        SrcBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA,
        DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
        BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
        SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ZERO,
        DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
        BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
        RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
    };

    /// <summary>Multiply the target's colour by the output (dest * src); keep the target's alpha.</summary>
    public static D3D11_RENDER_TARGET_BLEND_DESC MultiplyRgb() => new()
    {
        BlendEnable = true,
        SrcBlend = D3D11_BLEND.D3D11_BLEND_ZERO,
        DestBlend = D3D11_BLEND.D3D11_BLEND_SRC_COLOR,
        BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
        SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ZERO,
        DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
        BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
        RenderTargetWriteMask = (byte)(D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED |
                                       D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_GREEN |
                                       D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_BLUE),
    };

    /// <summary>
    /// Fog-style composite: target = target * src.a + src.rgb (src.a = how much of the scene
    /// shows through, src.rgb = light added). Keeps the target's alpha.
    /// </summary>
    public static D3D11_RENDER_TARGET_BLEND_DESC TransmitAndAdd() => new()
    {
        BlendEnable = true,
        SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE,
        DestBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA,
        BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
        SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ZERO,
        DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
        BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
        RenderTargetWriteMask = (byte)(D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED |
                                       D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_GREEN |
                                       D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_BLUE),
    };

    /// <summary>Add the output to the target (for building bloom pyramids in our own textures).</summary>
    public static D3D11_RENDER_TARGET_BLEND_DESC Add() => new()
    {
        BlendEnable = true,
        SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE,
        DestBlend = D3D11_BLEND.D3D11_BLEND_ONE,
        BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
        SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
        DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
        BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
        RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
    };

    /// <summary>Write everything (for our own intermediate textures).</summary>
    public static D3D11_RENDER_TARGET_BLEND_DESC WriteAll() => new()
    {
        BlendEnable = false,
        RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
    };

    private void Init(string hlsl, D3D11_RENDER_TARGET_BLEND_DESC blendDesc)
    {
        D3DUtil.GetGameDevice(out ctx, out device);
        vs = D3DUtil.CreateVs(device, hlsl, "VSMain");
        ps = D3DUtil.CreatePs(device, hlsl, "PSMain");

        pointSampler = CreateSampler(D3D11_FILTER_MIN_MAG_MIP_POINT);
        linearSampler = CreateSampler(D3D11_FILTER_MIN_MAG_MIP_LINEAR);
        wrapSampler = CreateSampler(D3D11_FILTER_MIN_MAG_MIP_LINEAR, wrap: true);

        var rd = new D3D11_RASTERIZER_DESC { FillMode = D3D11_FILL_SOLID, CullMode = D3D11_CULL_NONE, DepthClipEnable = true };
        ID3D11RasterizerState* r;
        D3DUtil.Check(device->CreateRasterizerState(&rd, &r), "CreateRasterizerState");
        rasterizer = r;

        var bd = new D3D11_BLEND_DESC();
        bd.RenderTarget[0] = blendDesc;
        ID3D11BlendState* b;
        D3DUtil.Check(device->CreateBlendState(&bd, &b), "CreateBlendState");
        blend = b;

        var cbd = new D3D11_BUFFER_DESC
        {
            ByteWidth = constantsSize,
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER,
        };
        ID3D11Buffer* cb;
        D3DUtil.Check(device->CreateBuffer(&cbd, null, &cb), "CreateBuffer");
        constants = cb;
    }

    private ID3D11SamplerState* CreateSampler(D3D11_FILTER filter, bool wrap = false)
    {
        var mode = wrap ? D3D11_TEXTURE_ADDRESS_WRAP : D3D11_TEXTURE_ADDRESS_CLAMP;
        var sd = new D3D11_SAMPLER_DESC
        {
            Filter = filter,
            AddressU = mode,
            AddressV = mode,
            AddressW = mode,
            MaxLOD = float.MaxValue,
        };
        ID3D11SamplerState* s;
        D3DUtil.Check(device->CreateSamplerState(&sd, &s), "CreateSamplerState");
        return s;
    }

    /// <summary>The game texture's shader view, or 0. Use to build Draw's input list.</summary>
    public static nint Srv(GameTexture* tex) => tex == null ? 0 : (nint)tex->D3D11ShaderResourceView;

    /// <summary>
    /// Draw into <paramref name="target"/> reading the given shader views (see <see cref="Srv"/>) as t0, t1, ...
    /// Render thread only. Returns false (and sets Error) if something is missing.
    /// </summary>
    public bool Draw(GameTexture* target, ReadOnlySpan<nint> inputs, void* constantsData, ReadOnlySpan<nint> extraConstants = default)
    {
        if (!Ready) return false;
        if (target == null || target->D3D11Texture2D == null) { Error = "target missing"; return false; }
        if (inputs.Length > 16) throw new ArgumentException("at most 16 inputs");
        var srvs = stackalloc ID3D11ShaderResourceView*[16];
        for (var i = 0; i < inputs.Length; i++)
        {
            if (inputs[i] == 0) { Error = $"input t{i} missing"; return false; }
            srvs[i] = (ID3D11ShaderResourceView*)inputs[i];
        }
        if (!EnsureRtv((ID3D11Texture2D*)target->D3D11Texture2D)) return false;
        return DrawCore(rtv, target->ActualWidth, target->ActualHeight, srvs, inputs.Length, constantsData, extraConstants);
    }

    /// <summary>Draw into one of our own textures (see <see cref="OwnTexture"/>).</summary>
    public bool Draw(OwnTexture target, ReadOnlySpan<nint> inputs, void* constantsData, ReadOnlySpan<nint> extraConstants = default)
    {
        if (!Ready) return false;
        if (target.Rtv == null) { Error = "own target missing"; return false; }
        if (inputs.Length > 16) throw new ArgumentException("at most 16 inputs");
        var srvs = stackalloc ID3D11ShaderResourceView*[16];
        for (var i = 0; i < inputs.Length; i++)
        {
            if (inputs[i] == 0) { Error = $"input t{i} missing"; return false; }
            srvs[i] = (ID3D11ShaderResourceView*)inputs[i];
        }
        return DrawCore(target.Rtv, target.Width, target.Height, srvs, inputs.Length, constantsData, extraConstants);
    }

    /// <summary>Write the depth of one of the game's D24S8 textures; the shader returns SV_Depth (discard = keep).</summary>
    public bool DrawDepth(GameTexture* target, ReadOnlySpan<nint> inputs, void* constantsData)
    {
        if (!Ready) return false;
        if (target == null || target->D3D11Texture2D == null) { Error = "depth target missing"; return false; }
        var srvs = stackalloc ID3D11ShaderResourceView*[16];
        for (var i = 0; i < inputs.Length; i++)
        {
            if (inputs[i] == 0) { Error = $"input t{i} missing"; return false; }
            srvs[i] = (ID3D11ShaderResourceView*)inputs[i];
        }
        var tex = (ID3D11Texture2D*)target->D3D11Texture2D;
        if (dsv == null || dsvTexture != tex)
        {
            D3DUtil.Release(ref dsv);
            var vd = new D3D11_DEPTH_STENCIL_VIEW_DESC { Format = DXGI_FORMAT.DXGI_FORMAT_D24_UNORM_S8_UINT, ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D };
            ID3D11DepthStencilView* v;
            var hr = device->CreateDepthStencilView((ID3D11Resource*)tex, &vd, &v);
            if (hr.FAILED) { Error = $"could not create depth view (0x{hr.Value:X8})"; return false; }
            dsv = v;
            dsvTexture = tex;
        }
        if (writeDepth == null)
        {
            var dd = new D3D11_DEPTH_STENCIL_DESC
            {
                DepthEnable = true, DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL, DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
            };
            ID3D11DepthStencilState* st;
            if (device->CreateDepthStencilState(&dd, &st).FAILED) { Error = "could not create depth state"; return false; }
            writeDepth = st;
        }
        return DrawCore(null, target->ActualWidth, target->ActualHeight, srvs, inputs.Length, constantsData, default);
    }

    private bool DrawCore(ID3D11RenderTargetView* targetView, uint width, uint height,
                          ID3D11ShaderResourceView** srvs, int inputCount, void* constantsData,
                          ReadOnlySpan<nint> extraConstants)
    {
        ctx->UpdateSubresource((ID3D11Resource*)constants, 0, null, constantsData, 0, 0);

        state.Capture(ctx);
        try
        {
            ctx->IASetInputLayout(null);
            ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->VSSetShader(vs, null, 0);
            ctx->HSSetShader(null, null, 0);
            ctx->DSSetShader(null, null, 0);
            ctx->GSSetShader(null, null, 0);
            ctx->PSSetShader(ps, null, 0);

            // b0 = our constants; b1, b2, ... = extra constant buffers (e.g. copies of game data).
            var cbs = stackalloc ID3D11Buffer*[8];
            cbs[0] = constants;
            var cbCount = 1 + Math.Min(extraConstants.Length, 7);
            for (var i = 1; i < cbCount; i++) cbs[i] = (ID3D11Buffer*)extraConstants[i - 1];
            ctx->PSSetConstantBuffers(0, (uint)cbCount, cbs);
            var samplers = stackalloc ID3D11SamplerState*[3] { pointSampler, linearSampler, wrapSampler };
            ctx->PSSetSamplers(0, 3, samplers);

            // Output first, with no depth buffer, so any game texture is free to be read below.
            var target0 = targetView;
            if (targetView != null) ctx->OMSetRenderTargets(1, &target0, null);
            else ctx->OMSetRenderTargets(0, null, dsv);
            ctx->OMSetBlendState(blend, null, 0xFFFFFFFF);
            ctx->OMSetDepthStencilState(targetView != null ? null : writeDepth, 0);
            ctx->RSSetState(rasterizer);
            var vp = new D3D11_VIEWPORT { Width = width, Height = height, MaxDepth = 1 };
            ctx->RSSetViewports(1, &vp);

            ctx->PSSetShaderResources(0, (uint)inputCount, srvs);
            ctx->Draw(3, 0);

            for (var i = 0; i < inputCount; i++) srvs[i] = null;
            ctx->PSSetShaderResources(0, (uint)inputCount, srvs);
        }
        finally
        {
            state.Restore(ctx);
        }
        Error = null;
        return true;
    }

    private bool EnsureRtv(ID3D11Texture2D* tex)
    {
        if (rtv != null && rtvTexture == tex) return true;
        D3DUtil.Release(ref rtv);
        rtvTexture = null;
        ID3D11RenderTargetView* view;
        var hr = device->CreateRenderTargetView((ID3D11Resource*)tex, null, &view);
        if (hr.FAILED)
        {
            Error = $"could not create render target view (0x{hr.Value:X8})";
            return false;
        }
        rtv = view;
        rtvTexture = tex;
        Plugin.Log.Debug($"{name}: new render target view");
        return true;
    }

    public void Dispose()
    {
        Ready = false;
        D3DUtil.Release(ref rtv);
        D3DUtil.Release(ref dsv);
        D3DUtil.Release(ref writeDepth);
        D3DUtil.Release(ref constants);
        D3DUtil.Release(ref blend);
        D3DUtil.Release(ref rasterizer);
        D3DUtil.Release(ref linearSampler);
        D3DUtil.Release(ref wrapSampler);
        D3DUtil.Release(ref pointSampler);
        D3DUtil.Release(ref ps);
        D3DUtil.Release(ref vs);
        D3DUtil.Release(ref device);
        D3DUtil.Release(ref ctx);
    }
}
