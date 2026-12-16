using System;
using System.Numerics;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Diagnostic view of what the game stored about each pixel (its G-buffer, decoded from the game's own shaders;
/// docs/findings.md), drawn over the finished scene just before the UI. A crosshair at the mouse pointer reads
/// out the values under it.
/// </summary>
public sealed unsafe class MaterialView : IDisposable
{
    public static readonly string[] ModeNames =
    {
        "Material type", "Roughness", "Metal", "Surface direction, with bumps (gBuffers[0])",
        "Surface direction, smooth (gBuffers[4])", "Surface colour", "Motion", "See-through layer (hair, leaf edges)",
    };

    public volatile bool Enabled;
    public volatile int Mode;
    public string Status { get; private set; } = "Off.";
    public string Probe { get; private set; } = "";
    /// <summary>Where to read, in screen pixels (set from the UI: the mouse pointer). Negative = the middle.</summary>
    public volatile float ProbeX = -1, ProbeY = -1;

    private readonly FullscreenPass pass;
    private bool drawn;
    private ID3D11Texture2D*[] staging = new ID3D11Texture2D*[3];
    private bool stagingPending;
    private static readonly int Semi0Offset = RenderInfo.OffsetOf("semitransparentGBuffers[0]");
    private static readonly int Semi2Offset = RenderInfo.OffsetOf("semitransparentGBuffers[2]");

    [StructLayout(LayoutKind.Sequential)]
    private struct Params { public int Mode; public float Width, Height, Pad; public Vector2 Probe; public Vector2 Pad2; }

    // Material type: gBuffers[0].a * 255 indexes the game's table of shading models. Characters (skin, hair,
    // gear) use 32..127, scenery 128 and up. Each type gets its own colour; brighter = characters.
    private const string Hlsl = @"
Texture2D<float4> G0 : register(t0);
Texture2D<float4> G1 : register(t1);
Texture2D<float4> G2 : register(t2);
Texture2D<float4> G3 : register(t3);
Texture2D<float4> G4 : register(t4);
Texture2D<float> Depth : register(t5);
Texture2D<float4> S0 : register(t6);
Texture2D<float4> S2 : register(t7);
SamplerState PointSamp : register(s0);
cbuffer Params : register(b0) { int Mode; float Width; float Height; float Pad; float2 Probe; float2 Pad2; };

float3 Hue(float h) { return saturate(abs(frac(h + float3(0, 2.0 / 3, 1.0 / 3)) * 6 - 3) - 1); }

float4 PSMain(VsOut i) : SV_Target
{
    float2 px = i.uv * float2(Width, Height);
    float2 c = Probe + 0.5;
    if ((abs(px.x - c.x) < 1 && abs(px.y - c.y) < 14 && abs(px.y - c.y) > 4) ||
        (abs(px.y - c.y) < 1 && abs(px.x - c.x) < 14 && abs(px.x - c.x) > 4)) return float4(1, 1, 0, 1);
    if (Depth.SampleLevel(PointSamp, i.uv, 0) <= 0 && Mode != 7) return float4(0.05, 0.08, 0.15, 1);
    float4 g0 = G0.SampleLevel(PointSamp, i.uv, 0), g1 = G1.SampleLevel(PointSamp, i.uv, 0);
    float3 o;
    if (Mode == 0)
    {
        uint t = (uint)(g0.a * 255 + 0.5);
        if (t < 32) o = float3(0.25, 0.25, 0.25);
        else if (t < 128) o = Hue((t - 32) * 0.137) * 0.8 + 0.2;
        else o = Hue((t - 128) * 0.071 + 0.5) * 0.45;
    }
    else if (Mode == 1) o = g1.ggg;
    else if (Mode == 2) o = g1.bbb;
    else if (Mode == 3) o = g0.rgb;
    else if (Mode == 4) o = G4.SampleLevel(PointSamp, i.uv, 0).rgb;
    else if (Mode == 5) o = G2.SampleLevel(PointSamp, i.uv, 0).rgb;
    else if (Mode == 6)
    {
        float4 m = G3.SampleLevel(PointSamp, i.uv, 0);
        o = m.x > 60000 ? float3(0.15, 0.15, 0.15) : float3(0.5 + m.xy * 20, 0.5);   // grey = static scenery
    }
    else
    {
        float3 s = S0.SampleLevel(PointSamp, i.uv, 0).rgb;
        bool drawn = any(abs(s - 0.5) > 0.01);
        o = drawn ? S2.SampleLevel(PointSamp, i.uv, 0).rgb : float3(0.1, 0, 0.1);
    }
    return float4(o, 1);
}";

    public MaterialView() => pass = new FullscreenPass("Material view", Hlsl, sizeof(Params), FullscreenPass.OverwriteRgb());

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (!Enabled || drawn || cmd->RenderTargetCount < 1) return;
        var dev = Device.Instance();
        if (dev == null || dev->SwapChain == null || cmd->RenderTargets[0].Value != dev->SwapChain->BackBuffer) return;
        drawn = true;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null || rtm->ToneAdjustSource == null || rtm->DepthStencil == null) return;
        var target = rtm->ToneAdjustSource;
        var g = stackalloc Texture*[5];
        for (var i = 0; i < 5; i++) { g[i] = rtm->GBuffers[i].Value; if (g[i] == null) { Status = $"gBuffers[{i}] missing."; return; } }
        var s0 = RenderInfo.TextureAt(rtm, Semi0Offset);
        var s2 = RenderInfo.TextureAt(rtm, Semi2Offset);
        uint w = target->ActualWidth, h = target->ActualHeight;
        var dev2 = Device.Instance();
        // The pointer is in window pixels; the game may render at another size.
        float sx = dev2 != null && dev2->Width > 0 ? (float)w / dev2->Width : 1, sy = dev2 != null && dev2->Height > 0 ? (float)h / dev2->Height : 1;
        uint px = ProbeX < 0 ? w / 2 : (uint)Math.Clamp(ProbeX * sx, 0, w - 1), py = ProbeY < 0 ? h / 2 : (uint)Math.Clamp(ProbeY * sy, 0, h - 1);
        var p = new Params { Mode = Math.Clamp(Mode, 0, ModeNames.Length - 1), Width = w, Height = h, Probe = new Vector2(px, py) };
        Span<nint> inputs = stackalloc nint[]
        {
            FullscreenPass.Srv(g[0]), FullscreenPass.Srv(g[1]), FullscreenPass.Srv(g[2]), FullscreenPass.Srv(g[3]), FullscreenPass.Srv(g[4]),
            FullscreenPass.Srv(rtm->DepthStencil), FullscreenPass.Srv(s0 != null ? s0 : g[0]), FullscreenPass.Srv(s2 != null ? s2 : g[2]),
        };
        CopyProbe(g, px, py);
        Status = pass.Draw(target, inputs, &p) ? "Showing." : "Failed: " + pass.Error;
    }

    /// <summary>Copy the pixel under the crosshair (gBuffers 0, 1, 2) for reading next frame.</summary>
    private void CopyProbe(Texture** g, uint x, uint y)
    {
        if (stagingPending) return;
        D3DUtil.GetGameDevice(out var ctx, out var device);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                if (staging[i] == null)
                {
                    var d = new D3D11_TEXTURE2D_DESC
                    {
                        Width = 1, Height = 1, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                        SampleDesc = new DXGI_SAMPLE_DESC(1, 0), Usage = D3D11_USAGE_STAGING, CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ,
                    };
                    ID3D11Texture2D* t;
                    if (device->CreateTexture2D(&d, null, &t).FAILED) return;
                    staging[i] = t;
                }
                var box = new D3D11_BOX { left = x, top = y, front = 0, right = x + 1, bottom = y + 1, back = 1 };
                ctx->CopySubresourceRegion((ID3D11Resource*)staging[i], 0, 0, 0, 0, (ID3D11Resource*)g[i]->D3D11Texture2D, 0, &box);
            }
            stagingPending = true;
        }
        finally { ctx->Release(); device->Release(); }
    }

    /// <summary>Render thread, once per frame from the Present hook.</summary>
    public void OnPresent()
    {
        drawn = false;
        if (!Enabled) { Status = "Off."; return; }
        if (!stagingPending) return;
        D3DUtil.GetGameDevice(out var ctx, out var device);
        try
        {
            Span<uint> v = stackalloc uint[3];
            for (var i = 0; i < 3; i++)
            {
                D3D11_MAPPED_SUBRESOURCE m;
                if (ctx->Map((ID3D11Resource*)staging[i], 0, D3D11_MAP.D3D11_MAP_READ, 0x100000 /* DO_NOT_WAIT */, &m).FAILED) return;
                v[i] = *(uint*)m.pData;
                ctx->Unmap((ID3D11Resource*)staging[i], 0);
            }
            stagingPending = false;
            static float C(uint bgra, int shift) => ((bgra >> shift) & 0xFF) / 255f;   // B8G8R8A8: b 0, g 8, r 16, a 24
            var type = (v[0] >> 24) & 0xFF;
            var kind = type < 32 ? "special" : type < 128 ? "character" : "scenery";
            Probe = $"Under the crosshair: material type {type} ({kind}), roughness {C(v[1], 8):0.00}, metal {C(v[1], 0):0.00}, " +
                    $"gBuffers[1] red {C(v[1], 16):0.00} alpha {C(v[1], 24):0.00}, colour ({C(v[2], 16) * C(v[2], 16):0.00}, {C(v[2], 8) * C(v[2], 8):0.00}, {C(v[2], 0) * C(v[2], 0):0.00})";
        }
        finally { ctx->Release(); device->Release(); }
    }

    public void Dispose()
    {
        pass.Dispose();
        for (var i = 0; i < staging.Length; i++) D3DUtil.Release(ref staging[i]);
    }
}
