using System;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Milestone 1 test effect, verified in game. Injected the moment the game switches its render
/// target to the swap-chain back buffer (copy of the finished scene, then UI). It blends a tint into
/// ToneAdjustSource, which the game then copies to the screen and draws the UI over.
///  - Snow: whitens surfaces whose world-space normal points up (gBuffers[4], n*0.5+0.5, +Y up).
///  - Normals: overlays the decoded normals.
/// Sky pixels (depth 0 under reversed-Z) are skipped.
/// </summary>
public sealed unsafe class TestEffect : IDisposable
{
    public static readonly string[] ModeNames = { "Snow on upward-facing surfaces", "Show decoded normals" };

    public volatile bool Enabled;
    public volatile int Mode;
    public volatile float Strength = 0.8f;

    public string Status { get; private set; } = "Off.";
    public long FramesApplied { get; private set; }
    public bool AppliedLastFrame { get; private set; }

    private bool appliedThisFrame;
    private readonly FullscreenPass pass;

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
SamplerState PointSamp : register(s0);
cbuffer Params : register(b0) { int Mode; float Strength; float2 Pad; };

float4 PSMain(VsOut i) : SV_Target
{
    float depth = Depth.SampleLevel(PointSamp, i.uv, 0);
    if (depth <= 0) discard;                        // sky: reversed-Z, infinitely far

    float3 n = normalize(Normals.SampleLevel(PointSamp, i.uv, 0).rgb * 2 - 1);
    if (Mode == 0)
    {
        float snow = smoothstep(0.55, 0.85, n.y) * Strength;
        return float4(0.95, 0.97, 1.0, snow);
    }
    return float4(n * 0.5 + 0.5, Strength);
}";

    public TestEffect()
    {
        pass = new FullscreenPass("TestEffect", Hlsl, sizeof(Params), FullscreenPass.AlphaBlendRgb());
        if (!pass.Ready) Status = "Init failed: " + pass.Error;
    }

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (!pass.Ready || !Enabled || appliedThisFrame || cmd->RenderTargetCount < 1) return;
        var dev = Device.Instance();
        if (dev == null || dev->SwapChain == null) return;
        if (cmd->RenderTargets[0].Value != dev->SwapChain->BackBuffer) return;

        appliedThisFrame = true;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var p = new Params { Mode = Mode, Strength = Strength };
        Span<nint> inputs = stackalloc nint[] { FullscreenPass.Srv(rtm->GBuffers[4].Value), FullscreenPass.Srv(rtm->DepthStencil) };
        if (pass.Draw(rtm->ToneAdjustSource, inputs, &p))
        {
            FramesApplied++;
            Status = "Running.";
        }
        else Status = "Skipped: " + pass.Error;
    }

    /// <summary>Render thread, once per frame from the Present hook.</summary>
    public void OnPresent()
    {
        AppliedLastFrame = appliedThisFrame;
        appliedThisFrame = false;
        if (!pass.Ready) return;
        if (!Enabled) Status = "Off.";
        else if (!AppliedLastFrame) Status = "Enabled, but the back-buffer switch was not seen this frame.";
    }

    public void Dispose() => pass.Dispose();
}
