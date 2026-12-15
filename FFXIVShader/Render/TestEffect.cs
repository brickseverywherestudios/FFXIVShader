using System;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D_PRIMITIVE_TOPOLOGY;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_BLEND;
using static TerraFX.Interop.DirectX.D3D11_BLEND_OP;
using static TerraFX.Interop.DirectX.D3D11_COLOR_WRITE_ENABLE;
using static TerraFX.Interop.DirectX.D3D11_CULL_MODE;
using static TerraFX.Interop.DirectX.D3D11_FILL_MODE;
using static TerraFX.Interop.DirectX.D3D11_FILTER;
using static TerraFX.Interop.DirectX.D3D11_TEXTURE_ADDRESS_MODE;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Milestone 1 test effect. Injected the moment the game switches its render target to the
/// swap-chain back buffer (the switch that precedes copying the finished scene and drawing the UI).
/// At that point ToneAdjustSource holds the finished, tonemapped scene, so we blend our tint into it:
/// the game then copies it to the screen and draws the UI on top, untouched.
///
/// Modes:
///  - Snow: whitens surfaces whose world-space normal points up. If floors and roofs turn white
///    and walls don't, the normal encoding (gBuffers[4], n * 0.5 + 0.5, +Y up) is confirmed.
///  - Normals: overlays the decoded normals, to compare against the texture viewer.
/// Sky pixels (depth 0 under reversed-Z) are skipped, which also checks the depth reading.
/// </summary>
public sealed unsafe class TestEffect : IDisposable
{
    public static readonly string[] ModeNames = { "Snow on upward-facing surfaces", "Show decoded normals" };

    public volatile bool Enabled;
    public volatile int Mode;
    public volatile float Strength = 0.8f;

    public string Status { get; private set; } = "Not initialised.";
    public long FramesApplied { get; private set; }
    /// <summary>True if the effect ran during the most recent complete frame.</summary>
    public bool AppliedLastFrame { get; private set; }

    private bool appliedThisFrame;

    private ID3D11DeviceContext* ctx;
    private ID3D11Device* device;
    private ID3D11VertexShader* vs;
    private ID3D11PixelShader* ps;
    private ID3D11SamplerState* sampler;
    private ID3D11RasterizerState* rasterizer;
    private ID3D11BlendState* blend;
    private ID3D11Buffer* constants;
    private readonly StateBlock state = new();
    private bool ready;

    // Our render-target view onto the game's ToneAdjustSource. Recreated if the game recreates
    // the texture (resolution change).
    private ID3D11Texture2D* rtvTexture;
    private ID3D11RenderTargetView* rtv;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public int Mode;
        public float Strength;
        public float Pad0, Pad1;
    }

    private const string Hlsl = @"
Texture2D<float4> Normals : register(t0);
Texture2D<float> Depth : register(t1);
SamplerState Samp : register(s0);
cbuffer Params : register(b0) { int Mode; float Strength; float2 Pad; };
" + D3DUtil.FullscreenVs + @"
float4 PSMain(VsOut i) : SV_Target
{
    float depth = Depth.SampleLevel(Samp, i.uv, 0);
    if (depth <= 0) discard;                        // sky: reversed-Z, infinitely far

    float3 n = normalize(Normals.SampleLevel(Samp, i.uv, 0).rgb * 2 - 1);

    if (Mode == 0)
    {
        float snow = smoothstep(0.55, 0.85, n.y) * Strength;
        return float4(0.95, 0.97, 1.0, snow);       // blended over the scene by alpha
    }
    return float4(n * 0.5 + 0.5, Strength);
}";

    public TestEffect()
    {
        try { Init(); }
        catch (Exception e)
        {
            Status = "Init failed: " + e.Message;
            Plugin.Log.Error(e, "TestEffect init");
        }
    }

    private void Init()
    {
        D3DUtil.GetGameDevice(out ctx, out device);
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

        // Classic alpha blend for colour; leave the target's alpha untouched.
        var bd = new D3D11_BLEND_DESC();
        bd.RenderTarget[0] = new D3D11_RENDER_TARGET_BLEND_DESC
        {
            BlendEnable = true,
            SrcBlend = D3D11_BLEND_SRC_ALPHA,
            DestBlend = D3D11_BLEND_INV_SRC_ALPHA,
            BlendOp = D3D11_BLEND_OP_ADD,
            SrcBlendAlpha = D3D11_BLEND_ZERO,
            DestBlendAlpha = D3D11_BLEND_ONE,
            BlendOpAlpha = D3D11_BLEND_OP_ADD,
            RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE_ALL,
        };
        ID3D11BlendState* b;
        D3DUtil.Check(device->CreateBlendState(&bd, &b), "CreateBlendState");
        blend = b;

        var cbd = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)sizeof(Params),
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER,
        };
        ID3D11Buffer* cb;
        D3DUtil.Check(device->CreateBuffer(&cbd, null, &cb), "CreateBuffer");
        constants = cb;

        ready = true;
        Status = "Ready (off).";
    }

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (!ready || !Enabled || appliedThisFrame || cmd->RenderTargetCount < 1) return;

        var dev = Device.Instance();
        if (dev == null || dev->SwapChain == null) return;
        if (cmd->RenderTargets[0].Value != dev->SwapChain->BackBuffer) return;

        appliedThisFrame = true;
        Apply();
    }

    /// <summary>Render thread, once per frame from the Present hook.</summary>
    public void OnPresent()
    {
        AppliedLastFrame = appliedThisFrame;
        appliedThisFrame = false;
        if (!ready) return;
        if (!Enabled) Status = "Off.";
        else if (!AppliedLastFrame)
            Status = "Enabled, but the back-buffer switch was not seen this frame.";
    }

    private void Apply()
    {
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var scene = rtm->ToneAdjustSource;
        var normals = rtm->GBuffers[4].Value;
        var depth = rtm->DepthStencil;
        if (scene == null || normals == null || depth == null ||
            scene->D3D11Texture2D == null || normals->D3D11ShaderResourceView == null || depth->D3D11ShaderResourceView == null)
        {
            Status = "A required texture is missing this frame.";
            return;
        }
        if (!EnsureRtv((ID3D11Texture2D*)scene->D3D11Texture2D)) return;

        var p = new Params { Mode = Mode, Strength = Strength };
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

            // Output first (no depth buffer), so the game's depth buffer is free to be read below.
            var target = rtv;
            ctx->OMSetRenderTargets(1, &target, null);
            ctx->OMSetBlendState(blend, null, 0xFFFFFFFF);
            ctx->OMSetDepthStencilState(null, 0);
            ctx->RSSetState(rasterizer);
            var vp = new D3D11_VIEWPORT { Width = scene->ActualWidth, Height = scene->ActualHeight, MaxDepth = 1 };
            ctx->RSSetViewports(1, &vp);

            var srvs = stackalloc ID3D11ShaderResourceView*[2];
            srvs[0] = (ID3D11ShaderResourceView*)normals->D3D11ShaderResourceView;
            srvs[1] = (ID3D11ShaderResourceView*)depth->D3D11ShaderResourceView;
            ctx->PSSetShaderResources(0, 2, srvs);

            ctx->Draw(3, 0);

            srvs[0] = srvs[1] = null;
            ctx->PSSetShaderResources(0, 2, srvs);
        }
        finally
        {
            state.Restore(ctx);
        }

        FramesApplied++;
        Status = "Running.";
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
            Status = $"Could not create a render target view on ToneAdjustSource (0x{hr.Value:X8}).";
            return false;
        }
        rtv = view;
        rtvTexture = tex; // not AddRef'd: only compared, never used through this pointer
        return true;
    }

    public void Dispose()
    {
        ready = false;
        D3DUtil.Release(ref rtv);
        D3DUtil.Release(ref constants);
        D3DUtil.Release(ref blend);
        D3DUtil.Release(ref rasterizer);
        D3DUtil.Release(ref sampler);
        D3DUtil.Release(ref ps);
        D3DUtil.Release(ref vs);
        D3DUtil.Release(ref device);
        D3DUtil.Release(ref ctx);
    }
}
