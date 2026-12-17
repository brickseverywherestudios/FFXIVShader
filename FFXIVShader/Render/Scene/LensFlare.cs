using System;
using System.Runtime.Versioning;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using TerraFX.Interop.DirectX;

namespace FFXIVShader.Render;

/// <summary>
/// The game's lens flare and sun glare fade when our clouds cover the sun (the game doesn't know our clouds). One function of the
/// game draws the whole flare; its strength is changed only while that function runs. The glare is a reddish sun the game paints
/// into Unk260 (reading Unk270), smears outwards and adds to the scene: dimmed right after it is painted (docs/findings.md,
/// "Lens flare and sun glare"). The same way the game's glow around bright things is turned down in the dark, where it is made
/// for a much flatter picture than ours (it added three times a lantern's own light).
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class LensFlare : IDisposable
{
    private const string DrawFunction =
        "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 40 65 48 8B 04 25 58 00 00 00 48 8B D9 8B 15 ?? ?? ?? ?? 48 8B 3C D0 B8 C4 03 02 00 80 3C 38 00 75";
    private const int StrengthOffset = 0x50;

    private delegate void DrawDelegate(byte* flare);
    private readonly Hook<DrawDelegate>? hook;
    private volatile float share = 1;

    private const string DimHlsl = @"
cbuffer C : register(b0) { float4 Share; };
float4 PSMain(VsOut i) : SV_Target { return float4(Share.xxx, 1); }";
    private static readonly int GlareOffset = RenderInfo.OffsetOf("Unk260"), GlareSourceOffset = RenderInfo.OffsetOf("Unk270"), GlowOffset = RenderInfo.OffsetOf("Unk280");
    private readonly FullscreenPass dim = new("Sun glare behind clouds", DimHlsl, 16, FullscreenPass.MultiplyRgb());
    private readonly FullscreenPass dimGlow = new("Glow in the dark", DimHlsl, 16, FullscreenPass.MultiplyRgb());
    private ID3D11DeviceContext* ctx;
    private nint previousTarget;

    /// <summary>0..1: how much of the flare to show.</summary>
    public float Share { get => share; set => share = value; }
    /// <summary>0..1: how much of the game's glow around bright things to keep.</summary>
    public float Glow { get => glowShare; set => glowShare = value; }
    private volatile float glowShare = 1;
    public string Status { get; } = "";

    public LensFlare()
    {
        D3DUtil.GetGameDevice(out ctx, out var device);
        device->Release();
        if (!Plugin.SigScanner.TryScanText(DrawFunction, out var address))
        {
            Status = "The game's lens flare was not found (after a game update?): it shines through our clouds.";
            Plugin.Log.Warning(Status);
            return;
        }
        hook = Plugin.GameInterop.HookFromAddress<DrawDelegate>(address, Draw);
        hook.Enable();
    }

    private void Draw(byte* flare)
    {
        var s = share;
        if (s >= 1) { hook!.Original(flare); return; }
        var strength = (float*)(flare + StrengthOffset);
        var was = *strength;
        *strength = was * s;
        hook!.Original(flare);
        *strength = was;
    }

    /// <summary>Render thread, every target switch, before the game performs it: did it just paint the glare?</summary>
    public void OnSetTarget(nint target)
    {
        var finished = previousTarget;
        previousTarget = target;
        if ((share >= 1 && glowShare >= 1) || ctx == null) return;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var glare = RenderInfo.TextureAt(rtm, GlareOffset);
        var glow = RenderInfo.TextureAt(rtm, GlowOffset);
        // The glare is painted reading Unk270 first, the glow's source (Unk280) reading it second.
        var isGlare = glare != null && finished == (nint)glare && share < 1;
        var isGlow = glow != null && finished == (nint)glow && glowShare < 1;
        if (!isGlare && !isGlow) return;
        ID3D11ShaderResourceView* read = null;
        ctx->PSGetShaderResources(isGlare ? 0u : 1u, 1, &read);
        if (read == null) return;
        read->Release();
        if ((nint)read != FullscreenPass.Srv(RenderInfo.TextureAt(rtm, GlareSourceOffset))) return;
        var constants = stackalloc float[4] { isGlare ? share : glowShare, 0, 0, 0 };
        (isGlare ? dim : dimGlow).Draw(isGlare ? glare : glow, default, constants);
    }

    public void Dispose()
    {
        hook?.Dispose();
        dim.Dispose();
        dimGlow.Dispose();
        D3DUtil.Release(ref ctx);
    }
}
