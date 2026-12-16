using System;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;
using static TerraFX.Interop.DirectX.D3D_PRIMITIVE_TOPOLOGY;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_CULL_MODE;
using static TerraFX.Interop.DirectX.D3D11_FILL_MODE;
using static TerraFX.Interop.DirectX.D3D11_FILTER;
using static TerraFX.Interop.DirectX.D3D11_TEXTURE_ADDRESS_MODE;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FFXIVShader.Render;

/// <summary>
/// Copies one of the game's render targets into our own RGBA8 texture through a small
/// "visualize" pixel shader, so ImGui can show it. Runs on the render thread just before Present,
/// i.e. it sees each texture's end-of-frame contents. This is also our first real D3D11 pass:
/// it proves device access, shader compilation and state save/restore work in the game.
/// </summary>
public sealed unsafe class TextureViewer : IDisposable
{
    public enum ViewMode { Rgb, Red, Green, Blue, Alpha, DepthDistance, SignedRgb }

    public static readonly string[] ModeNames =
    {
        "RGB", "Red only", "Green only", "Blue only", "Alpha only",
        "Depth as distance (reversed-Z)", "RGB as signed (-1..1 shown as 0..1)",
    };

    // Set from the UI thread, read on the render thread.
    public volatile int SelectedOffset = -1;
    public volatile int Mode;
    public volatile float Scale = 1f;
    public volatile float MaxDistance = 500f;
    public volatile bool Enabled;

    public string Status { get; private set; } = "Not initialised.";
    public ImTextureID OutputHandle => outSrv == null ? default : new ImTextureID((ulong)outSrv);
    public int OutputWidth { get; private set; }
    public int OutputHeight { get; private set; }

    private ID3D11DeviceContext* ctx;
    private ID3D11Device* device;
    private ID3D11VertexShader* vs;
    private ID3D11PixelShader* ps;
    private ID3D11SamplerState* sampler;
    private ID3D11RasterizerState* rasterizer;
    private ID3D11Buffer* constants;
    private ID3D11Texture2D* outTex;
    private ID3D11RenderTargetView* outRtv;
    private ID3D11ShaderResourceView* outSrv;
    private readonly StateBlock state = new();
    private bool ready;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public int Mode;
        public float Scale;
        public float NearPlane;
        public float MaxDistance;
    }

    private const string Hlsl = @"
Texture2D<float4> Src : register(t0);
SamplerState Samp : register(s0);
cbuffer Params : register(b0) { int Mode; float Scale; float NearPlane; float MaxDistance; };
" + D3DUtil.FullscreenVs + @"

float4 PSMain(VsOut i) : SV_Target
{
    float4 c = Src.SampleLevel(Samp, i.uv, 0);
    float3 o;
    if      (Mode == 0) o = c.rgb * Scale;
    else if (Mode == 1) o = c.rrr * Scale;
    else if (Mode == 2) o = c.ggg * Scale;
    else if (Mode == 3) o = c.bbb * Scale;
    else if (Mode == 4) o = c.aaa * Scale;
    else if (Mode == 5)
    {
        // Reversed-Z, infinite far plane: depth = near / distance. Brighter = farther away.
        float dist = c.r > 0 ? NearPlane / c.r : MaxDistance;
        o = saturate(log2(1 + dist) / log2(1 + MaxDistance)).xxx;
    }
    else o = c.rgb * Scale * 0.5 + 0.5;
    return float4(saturate(o), 1);
}";

    public TextureViewer()
    {
        try { Init(); }
        catch (Exception e)
        {
            Status = "Init failed: " + e.Message;
            Plugin.Log.Error(e, "TextureViewer init");
        }
    }

    private void Init()
    {
        D3DUtil.GetGameDevice(out ctx, out device);
        Plugin.Log.Information($"D3D11 context type: {ctx->GetType()} (0 = immediate), device 0x{(nint)device:X}");
        vs = D3DUtil.CreateVs(device, Hlsl, "VSMain");
        ps = D3DUtil.CreatePs(device, Hlsl, "PSMain");

        var sd = new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER_MIN_MAG_MIP_POINT,
            AddressU = D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressV = D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressW = D3D11_TEXTURE_ADDRESS_CLAMP,
            MaxLOD = float.MaxValue,
        };
        ID3D11SamplerState* s;
        D3DUtil.Check(device->CreateSamplerState(&sd, &s), "CreateSamplerState");
        sampler = s;

        var rd = new D3D11_RASTERIZER_DESC { FillMode = D3D11_FILL_SOLID, CullMode = D3D11_CULL_NONE, DepthClipEnable = true };
        ID3D11RasterizerState* r;
        D3DUtil.Check(device->CreateRasterizerState(&rd, &r), "CreateRasterizerState");
        rasterizer = r;

        var bd = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)sizeof(Params),
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER,
        };
        ID3D11Buffer* b;
        D3DUtil.Check(device->CreateBuffer(&bd, null, &b), "CreateBuffer");
        constants = b;

        ready = true;
        Status = "Ready. Pick a texture.";
    }

    /// <summary>Called on the render thread right before the game presents the frame.</summary>
    public void Render()
    {
        if (!ready || !Enabled || SelectedOffset < 0) return;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var tex = *(GameTexture**)((byte*)rtm + SelectedOffset);
        if (tex == null || tex->D3D11ShaderResourceView == null || tex->ActualWidth == 0)
        {
            Status = "Selected texture is not available right now.";
            return;
        }

        var w = (int)Math.Min(tex->ActualWidth, 1280u);
        var h = (int)Math.Max(1, tex->ActualHeight * (ulong)w / tex->ActualWidth);
        if (!EnsureOutput(w, h)) return;

        var cam = RenderInfo.GetRenderCamera();
        var p = new Params
        {
            Mode = Mode,
            Scale = Scale,
            NearPlane = cam != null ? cam->NearPlane : 0.1f,
            MaxDistance = MaxDistance,
        };
        ctx->UpdateSubresource((ID3D11Resource*)constants, 0, null, &p, 0, 0);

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

            var cb = constants;
            ctx->PSSetConstantBuffers(0, 1, &cb);
            var smp = sampler;
            ctx->PSSetSamplers(0, 1, &smp);

            // Bind the target first: if the game left our source bound as an output,
            // D3D would refuse to read it.
            var rtv = outRtv;
            ctx->OMSetRenderTargets(1, &rtv, null);
            ctx->OMSetBlendState(null, null, 0xFFFFFFFF);
            ctx->OMSetDepthStencilState(null, 0);
            ctx->RSSetState(rasterizer);
            var vp = new D3D11_VIEWPORT { Width = w, Height = h, MaxDepth = 1 };
            ctx->RSSetViewports(1, &vp);

            var srv = (ID3D11ShaderResourceView*)tex->D3D11ShaderResourceView;
            ctx->PSSetShaderResources(0, 1, &srv);

            ctx->Draw(3, 0);

            ID3D11ShaderResourceView* nullSrv = null;
            ctx->PSSetShaderResources(0, 1, &nullSrv);
        }
        finally
        {
            state.Restore(ctx);
        }
        Status = $"Showing {w}x{h}.";
    }

    private bool EnsureOutput(int w, int h)
    {
        if (outTex != null && OutputWidth == w && OutputHeight == h) return true;
        ReleaseOutput();
        var td = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0),
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE),
        };
        ID3D11Texture2D* t;
        if (device->CreateTexture2D(&td, null, &t).FAILED) { Status = "Could not create viewer texture."; return false; }
        outTex = t;
        ID3D11RenderTargetView* rtv;
        ID3D11ShaderResourceView* srv;
        if (device->CreateRenderTargetView((ID3D11Resource*)t, null, &rtv).FAILED ||
            device->CreateShaderResourceView((ID3D11Resource*)t, null, &srv).FAILED)
        {
            ReleaseOutput();
            Status = "Could not create viewer views.";
            return false;
        }
        outRtv = rtv;
        outSrv = srv;
        OutputWidth = w;
        OutputHeight = h;
        return true;
    }

    private void ReleaseOutput()
    {
        D3DUtil.Release(ref outSrv);
        D3DUtil.Release(ref outRtv);
        D3DUtil.Release(ref outTex);
        OutputWidth = OutputHeight = 0;
    }

    public void Dispose()
    {
        ready = false;
        ReleaseOutput();
        D3DUtil.Release(ref constants);
        D3DUtil.Release(ref rasterizer);
        D3DUtil.Release(ref sampler);
        D3DUtil.Release(ref ps);
        D3DUtil.Release(ref vs);
        D3DUtil.Release(ref device);
        D3DUtil.Release(ref ctx);
    }
}
