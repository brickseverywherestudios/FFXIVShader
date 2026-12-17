using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TerraFX.Interop.DirectX;
using GameControl = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace FFXIVShader.Render;

/// <summary>
/// Takes the player's own hair and tail out of the game's picture, so our strands can replace them: their draw calls are
/// skipped (docs/findings.md, "How the game draws hair"). Nothing in the game's memory is changed; switching off or
/// unloading brings the hair back with the next frame. Shadow maps and the character window keep the game's hair.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class HairDraws : IDisposable
{
    private delegate void DrawIndexedDelegate(ID3D11DeviceContext* ctx, uint count, uint start, int baseVertex);

    private delegate void SetPixelShaderDelegate(ImmediateContext* ctx, PixelShader* shader, nint* blocks);

    /// <summary>DirectX keeps several versions of DrawIndexed and swaps them in its function table while drawing.</summary>
    private sealed class DrawVersion
    {
        public Hook<DrawIndexedDelegate> Hook = null!;
        public DrawIndexedDelegate Original = null!;   // kept: Hook.Original throws once disposed
    }

    private const int DrawIndexedSlot = 12;
    private static readonly int[] WorldTargets =
    {
        RenderInfo.OffsetOf("gBuffers[0]"), RenderInfo.OffsetOf("semitransparentGBuffers[0]"), RenderInfo.OffsetOf("Unk68"),
    };

    private static readonly int LayerLightOffset = RenderInfo.OffsetOf("SemitransparentLightDiffuse");
    private readonly HashSet<(uint Start, uint Count)> seen = new();
    /// <summary>Which of <see cref="Draws"/> the game really made this frame: a hat hides parts of the hair.</summary>
    public IReadOnlySet<(uint Start, uint Count)> Seen => seen;

    private readonly List<DrawVersion> versions = new();
    private readonly nint* table;
    private nint knownA, knownB;
    private int inFlight, skipped;
    private volatile bool stopping;
    private bool worldTarget, needCamera, layerTarget, lampTarget;
    /// <summary>Wants to see the lamps the game draws (diagnostics).</summary>
    public LampDump? Lamps { get; set; }
    private static readonly int LampOffset = RenderInfo.OffsetOf("LightDiffuse");
    private nint layerLight;
    private readonly Hook<SetPixelShaderDelegate>? shaderHook;
    private readonly SetPixelShaderDelegate? shaderOriginal;
    /// <summary>The visible water (water.shpk, river.shpk) is drawn by shaders that read "g_WaterParameter" (19 rows) and
    /// "g_AmbientParam" (10 rows). Earlier water passes (wave maps, depth) read the first only and stay. Entries carry the game's
    /// own block numbers, not name hashes, so sizes decide (docs/findings.md, "Water").</summary>
    private const int WaterRows = 19, AmbientRows = 10;
    private readonly Dictionary<nint, bool> isWater = new();
    private bool waterDraw;
    private int waterDraws, waterHidden;
    /// <summary>Render thread: skip the game's water (ours replaces it).</summary>
    public bool HideWater { get; set; }
    /// <summary>The game's water draws in the last frame, and how many of them were skipped.</summary>
    public (int Drawn, int Hidden) Water { get; private set; }
    /// <summary>Diagnostics: write every pixel shader of the next frame, its blocks and its draws to this file.</summary>
    public volatile string? ShaderDumpFile;
    private System.Text.StringBuilder? shaderDump;
    private int dumpDraws;
    private nint playerColours;                        // the player's skin and hair colours, in the game's memory
    private bool playersDraw;                          // the next draw uses them: it is part of the player

    /// <summary>Render thread: our strands are ready to take over.</summary>
    public bool Hide { get; set; }
    /// <summary>
    /// Render thread, set once our picture is in the scene (until Present): skip every draw into the scene that is lit by the
    /// see-through layer's light. Those are the game's hair edges and the like of everyone; our picture has them already.
    /// </summary>
    public bool SkipLayer { get; set; }
    /// <summary>The draws to skip: start and index count (CharacterModel.Draws of the hair and the tail).</summary>
    public HashSet<(uint Start, uint Count)>? Draws { get; set; }
    /// <summary>The game's hair was taken out of the frame being drawn.</summary>
    public bool Hidden => skipped > 0;
    public string Status { get; private set; } = "";

    public HairDraws()
    {
        D3DUtil.GetGameDevice(out var ctx, out var device);
        table = *(nint**)ctx;
        ctx->Release();
        device->Release();
        var address = ImmediateContext.Addresses.SetPixelShader.Value;
        if (address == 0) { Status = "The game's hair can't be taken out (SetPixelShader not found)."; stopping = true; return; }
        shaderHook = Plugin.GameInterop.HookFromAddress<SetPixelShaderDelegate>(address, OnSetPixelShader);
        shaderOriginal = shaderHook.Original;
        shaderHook.Enable();
        CatchNewVersion();
    }

    /// <summary>Before each draw the game hands over the blocks of constants the shader reads; whose colours are they?</summary>
    private void OnSetPixelShader(ImmediateContext* ctx, PixelShader* shader, nint* blocks)
    {
        Interlocked.Increment(ref inFlight);
        var started = FrameProfiler.Recording ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        // The list holds pairs (address, size in 16-byte rows), exactly as many as the shader has constant buffers: past
        // its end there is leftover data that can look real (following one of those addresses crashed the game).
        var pairs = shader == null || (nint)blocks <= 0x10000 ? 0 : Math.Min((int)shader->ConstantBufferCount, 14);
        if (lampTarget)
            for (var i = 0; i < pairs * 2 && blocks[i] != 0; i += 2)
                if ((int)blocks[i + 1] == 25) Lamps!.Block(blocks[i]);              // 25 rows = LightParam
        if (needCamera)
        {
            // 59 rows = the camera block, which starts with the view matrix.
            for (var i = 0; i < pairs * 2 && blocks[i] != 0; i += 2)
                if ((int)blocks[i + 1] == 59) { RenderInfo.MatchDrawnCamera(blocks[i]); needCamera = false; break; }
        }
        if (shaderDump != null)
        {
            shaderDump.Append($" draws {dumpDraws}\n{(nint)shader:X}");
            dumpDraws = 0;
            if (shader != null)
                foreach (var b in shader->ConstantBuffersSpan) shaderDump.Append($" {b.Id:X8}/{b.Slot}/{b.Size}");
        }
        if (shader == null) waterDraw = false;
        else if (!isWater.TryGetValue((nint)shader, out waterDraw))
        {
            bool water = false, ambient = false;
            foreach (var b in shader->ConstantBuffersSpan) { water |= b.Size == WaterRows; ambient |= b.Size == AmbientRows; }
            waterDraw = water && ambient;
            isWater[(nint)shader] = waterDraw;
        }
        if (worldTarget)
        {
            playersDraw = false;
            if (playerColours != 0)
                for (var i = 0; i < pairs * 2 && !playersDraw; i += 2) playersDraw = blocks[i] == playerColours;
        }
        if (started != 0) FrameProfiler.AddHook("hair, water and lamp watch (pixel shaders)", System.Diagnostics.Stopwatch.GetTimestamp() - started);
        shaderOriginal!(ctx, shader, blocks);
        Interlocked.Decrement(ref inFlight);
    }

    private void CatchNewVersion()
    {
        var now = table[DrawIndexedSlot];
        if (now == knownA || now == knownB || stopping || versions.Count >= 6) return;
        try
        {
            var v = new DrawVersion();
            v.Hook = Plugin.GameInterop.HookFromAddress<DrawIndexedDelegate>(now, (ctx, count, start, baseVertex) =>
            {
                Interlocked.Increment(ref inFlight);
                if (!Skip(ctx, count, start)) v.Original(ctx, count, start, baseVertex);
                CatchNewVersion();
                Interlocked.Decrement(ref inFlight);
            });
            v.Original = v.Hook.Original;
            versions.Add(v);
            if (knownA == 0) knownA = now; else knownB = now;
            v.Hook.Enable();
        }
        catch (Exception e)
        {
            Status = "The game's hair can't be taken out: " + e.Message;
            Plugin.Log.Error(e, "DrawIndexed hook");
            stopping = true;
        }
    }

    /// <summary>Render thread, every target switch, before the game performs it.</summary>
    public void OnSetTarget(nint target)
    {
        CatchNewVersion();
        worldTarget = false;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        layerTarget = SkipLayer && target == (nint)RenderInfo.TextureAt(rtm, WorldTargets[2]);
        if (layerTarget) layerLight = FullscreenPass.Srv(RenderInfo.TextureAt(rtm, LayerLightOffset));
        lampTarget = Lamps is { Recording: true } && target == (nint)RenderInfo.TextureAt(rtm, LampOffset);
        needCamera = RenderInfo.DrawnMoment < 0 && target == (nint)RenderInfo.TextureAt(rtm, WorldTargets[0]);
        if (!Hide) return;
        playerColours = PlayerColours();
        playersDraw = false;
        foreach (var o in WorldTargets) worldTarget |= target == (nint)RenderInfo.TextureAt(rtm, o);
    }

    public void OnPresent()
    {
        if (shaderDump != null)
        {
            try { System.IO.File.WriteAllText(ShaderDumpFile!, shaderDump.ToString()); } catch { }
            shaderDump = null;
            ShaderDumpFile = null;
        }
        else if (ShaderDumpFile != null) shaderDump = new System.Text.StringBuilder();
        RenderInfo.EndMoment(); skipped = 0; Water = (waterDraws, waterHidden); waterDraws = waterHidden = 0; worldTarget = layerTarget = SkipLayer = false; seen.Clear(); }

    private bool Skip(ID3D11DeviceContext* ctx, uint count, uint start)
    {
        dumpDraws++;
        if (waterDraw)
        {
            waterDraws++;
            if (HideWater && !stopping) { waterHidden++; return true; }
        }
        if (layerTarget && !stopping)
        {
            var read = stackalloc ID3D11ShaderResourceView*[3];
            ctx->PSGetShaderResources(0, 3, read);
            var layer = false;
            for (var i = 0; i < 3; i++)
                if (read[i] != null) { layer |= (nint)read[i] == layerLight; read[i]->Release(); }
            if (layer) return true;
        }
        if (!worldTarget || !playersDraw || stopping || Draws is not { } draws || !draws.Contains((start, count))) return false;
        skipped++;
        seen.Add((start, count));
        return true;
    }

    private static nint PlayerColours()
    {
        var control = GameControl.Instance();
        if (control == null || control->LocalPlayer == null) return 0;
        var chara = (CharacterBase*)((GameObject*)control->LocalPlayer)->DrawObject;
        if (chara == null || ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)chara)->GetObjectType() != ObjectType.CharacterBase ||
            chara->GetModelType() != CharacterBase.ModelType.Human) return 0;
        var block = ((Human*)chara)->CustomizeParameterCBuffer;
        return block == null ? 0 : (nint)block->UnsafeSourcePointer;
    }

    public void Dispose()
    {
        stopping = true;
        shaderHook?.Disable();
        foreach (var v in versions) v.Hook.Disable();
        for (var i = 0; i < 100 && Volatile.Read(ref inFlight) > 0; i++) Thread.Sleep(1);
        Thread.Sleep(20);
        shaderHook?.Dispose();
        foreach (var v in versions) v.Hook.Dispose();
    }
}
