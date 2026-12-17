using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Milestone 1 of docs/renderer-plan.md: can our own picture take the place of the game's?
///  - The cut: paints every solid surface magenta at one moment of the frame. What still looks normal is drawn (or
///    added) by the game after that moment; magenta is what our renderer would own.
///  - Motion: saves the game's motion textures with this and the last frame's camera, to check them offline.
/// Orders come from captures/run.txt (read twice a second, then deleted): "cut 0", "cut 1", "cut 2", "motion".
/// While a cut is on, none of our effects run.
/// </summary>
public sealed unsafe class RendererTests : IDisposable
{
    /// <summary>0 = off. 1 = everything solid is combined, the game's screen-space reflections start (first switch to
    /// Unk598, #69 in the notes). 2 = those are blended in too and the water comes next (Unk5A0 to the scene, #92).</summary>
    public volatile int CutPoint;
    public string Status { get; private set; } = "Off.";

    private readonly CoreRenderer core;
    /// <summary>"core master 1": the plugin's main switch.</summary>
    public Action<bool>? Master;
    /// <summary>"core clouds N": show a sky whatever the weather (1-4 = WeatherClouds.ManualLooks, 0 = the weather's).</summary>
    public Action<int>? Clouds;
    /// <summary>"core wind N": N metres per second whatever the weather; -1 = the weather's.</summary>
    public Action<int>? Wind;
    /// <summary>"core sway 0|1": our copy's trees sway (1, the default) or stand still.</summary>
    public Action<bool>? Sway;
    /// <summary>"core front N": a storm front N percent of the way here (0 = off).</summary>
    public Action<int>? Front;
    /// <summary>A test is replacing the picture: our normal effects stand down.</summary>
    public bool Active => CutPoint != 0;
    public readonly SceneCut Cut = new();
    private int testFrames;
    private readonly System.Diagnostics.Stopwatch testClock = new();

    private static readonly int SceneOffset = RenderInfo.OffsetOf("Unk68");
    private static readonly int Unk260Offset = RenderInfo.OffsetOf("Unk260");
    private static readonly int Unk598Offset = RenderInfo.OffsetOf("Unk598");
    private static readonly int VelocityOffset = RenderInfo.OffsetOf("Velocity");
    private static readonly int SemiLightOffset = RenderInfo.OffsetOf("SemitransparentLightDiffuse");
    private static readonly int SemiNormalOffset = RenderInfo.OffsetOf("semitransparentGBuffers[0]");

    private readonly string commandFile;
    private readonly ShadowDump dump;
    private readonly FullscreenPass pass;
    private nint previousTarget;
    private bool seeThroughLit, painted, cameraTaken;
    private int paintedFrames, missedFrames;
    // While a cut is on: every switch of this frame, with what the pass before it had bound (t0..t9). A frame where
    // the moment wasn't found although the game lit a scene is written to the captures folder, with a good one.
    private readonly System.Collections.Generic.List<(nint Target, nint[] Inputs)> switches = new();
    private bool litScene;
    private int savedMissed, savedGood;
    private static readonly int LightDiffuseOffset = RenderInfo.OffsetOf("LightDiffuse");
    private readonly string capturesDir;
    private volatile bool motionRequested;
    private string lastCamera = "", thisCamera = "";
    private DateTime nextPoll;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params { public Vector4 Unused; }

    private const string Hlsl = @"
Texture2D<float> Depth : register(t0);
Texture2D<float4> G0 : register(t1);
Texture2D<float4> S0 : register(t2);
SamplerState PointSamp : register(s0);
cbuffer Params : register(b0) { float4 Unused; };

float4 PSMain(VsOut i) : SV_Target
{
    float3 s = S0.SampleLevel(PointSamp, i.uv, 0).rgb;
    bool seeThrough = any(abs(s - 0.5) > 0.01);
    if (Depth.SampleLevel(PointSamp, i.uv, 0) <= 0 && !seeThrough) discard;      // sky: leave it
    float3 n = normalize((seeThrough ? s : G0.SampleLevel(PointSamp, i.uv, 0).rgb) * 2 - 1 + 1e-4);
    return float4(float3(1, 0, 1) * (0.25 + 0.15 * n.y), 1);                     // lighter on top, so shapes stay readable
}";

    public RendererTests(string capturesDir, CoreRenderer core)
    {
        this.core = core;
        this.capturesDir = capturesDir;
        commandFile = Path.Combine(capturesDir, "run.txt");
        dump = new ShadowDump(capturesDir, "motion");
        pass = new FullscreenPass("Cut test", Hlsl, sizeof(Params), FullscreenPass.OverwriteRgb());
    }

    /// <summary>Game thread: look for orders.</summary>
    public void OnFrameworkUpdate()
    {
        if (DateTime.UtcNow < nextPoll) return;
        nextPoll = DateTime.UtcNow.AddSeconds(0.5);
        try
        {
            if (!File.Exists(commandFile)) return;
            var lines = File.ReadAllLines(commandFile);
            File.Delete(commandFile);
            foreach (var line in lines)
            {
                var w = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (w.Length == 2 && w[0] == "cut" && int.TryParse(w[1], out var c))
                {
                    SetCut(c);
                }
                else if (w.Length == 1 && w[0] == "motion") motionRequested = true;
                else if (w.Length == 1 && w[0] == "lamps") DumpLamps?.Invoke();
                else if (w.Length == 1 && w[0] == "shaders") DumpShaders?.Invoke();
                else if (w.Length == 1 && w[0] == "waving") DumpWaving?.Invoke();
                else if (w.Length == 2 && w[0] == "timing" && w[1] == "frame") TimeFrame?.Invoke();
                else if (w.Length == 2 && w[0] == "timing" && w[1] == "window") OpenTimeline?.Invoke();
                else if (w.Length == 3 && w[0] == "core" && int.TryParse(w[2], out var n)) SetCore(w[1], n);
            }
        }
        catch (Exception e) { Plugin.Log.Debug("run.txt: " + e.Message); }
    }

    /// <summary>"lamps": write one frame's lamps to a file (LampDump).</summary>
    public Action? DumpLamps { get; set; }
    /// <summary>"shaders": write one frame's pixel shaders, their blocks and draws to captures/shaders.txt.</summary>
    public Action? DumpShaders { get; set; }
    /// <summary>"waving": write the small blocks the game hands its vertex shaders to captures/waving.txt (GameWind).</summary>
    public Action? DumpWaving { get; set; }
    /// <summary>"timing frame": time one frame piece by piece (FrameProfiler, captures/frame-timing-*.txt).</summary>
    public Action? TimeFrame { get; set; }
    /// <summary>"timing window": open the frame timeline.</summary>
    public Action? OpenTimeline { get; set; }

    /// <summary>Switch the cut test; returns the result of the one that ended ("" if none was on).</summary>
    public string SetCut(int point)
    {
        var result = "";
        if (CutPoint != 0)
        {
            result = $"Cut {CutPoint}: painted {paintedFrames} frames, missed {missedFrames}. Game reflections {(Cut.GameReflections ? "on" : "off")}; " +
                     $"moment missed in {Cut.Missed} of {Cut.Frames}; counting rule wrong in {Cut.Wrong} of {Cut.Compared}.";
            Plugin.Log.Information(result);
        }
        Cut.ResetCounters();
        paintedFrames = missedFrames = savedMissed = savedGood = 0;
        CutPoint = Math.Clamp(point, 0, 2);
        return result;
    }

    /// <summary>"core master 1" (the main switch), "core view 5", "core lightsoff 1", "core paths 4", "core timing 0|1". Logs how the state before did.</summary>
    private void SetCore(string what, int n)
    {
        var s = core.Settings;
        if (testFrames > 0)
            Plugin.Log.Information($"Core: view {s.View}, paths {s.Paths}, lights {(s.LightsOff ? "OFF" : "on")}: " +
                                   $"{testClock.Elapsed.TotalMilliseconds / testFrames:0.00} ms per frame. {core.Status} {core.Numbers}");
        if (what == "master") Master?.Invoke(n != 0);
        else if (what == "view") s.View = n;
        else if (what == "timing") RenderInfo.UseCameraSnapshot = n != 0;
        else if (what == "strands") s.StrandHair = n != 0;
        else if (what == "lightsoff") s.LightsOff = n != 0;
        else if (what == "paths") s.Paths = n;
        else if (what == "nosky") s.TestNoSky = n != 0;
        else if (what == "nowater") s.HideGameWater = n != 0;
        else if (what == "water") s.OwnWater = n != 0;
        else if (what == "clouds") Clouds?.Invoke(n);
        else if (what == "wind") Wind?.Invoke(n);
        else if (what == "front") Front?.Invoke(n);
        else if (what == "flow") core.TestFlow = n == 1;
        else if (what == "sway") Sway?.Invoke(n == 1);
        testFrames = 0;
        testClock.Restart();
    }

    /// <summary>Render thread, before the game's switch. Always runs, also with the master switch off.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (cmd->RenderTargetCount < 1) return;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var target = (nint)cmd->RenderTargets[0].Value;
        var scene = RenderInfo.TextureAt(rtm, SceneOffset);
        var before = previousTarget;
        previousTarget = target;
        if (CutPoint != 0)
        {
            if (target == (nint)RenderInfo.TextureAt(rtm, LightDiffuseOffset)) litScene = true;
            if (savedMissed < 3 || savedGood < 1) switches.Add((target, BoundInputs()));
        }

        var moment = Cut.OnSetTarget(rtm, target);

        if (CutPoint != 0 && !painted && scene != null)
        {
            // 1: for comparison only, exists only with the game's reflections on. 2: the one to build on.
            if (target == (nint)RenderInfo.TextureAt(rtm, SemiLightOffset)) seeThroughLit = true;
            var now = CutPoint == 1 ? seeThroughLit && target == (nint)RenderInfo.TextureAt(rtm, Unk598Offset) : moment;
            if (now)
            {
                painted = true;
                var p = new Params();
                Span<nint> inputs = stackalloc nint[]
                {
                    FullscreenPass.Srv(rtm->DepthStencil), FullscreenPass.Srv(rtm->GBuffers[0].Value),
                    FullscreenPass.Srv(RenderInfo.TextureAt(rtm, SemiNormalOffset)),
                };
                Status = pass.Draw(scene, inputs, &p) ? "Painting." : "Failed: " + pass.Error;
            }
        }

        // The 3D scene is finished (bloom is next): take the camera every frame, and the motion textures if asked.
        if (!cameraTaken && before == (nint)scene && target == (nint)RenderInfo.TextureAt(rtm, Unk260Offset))
        {
            cameraTaken = true;
            lastCamera = thisCamera;
            thisCamera = CameraText();
            if (motionRequested) { motionRequested = false; SaveMotion(rtm); }
        }
    }

    public void OnPresent()
    {
        if (CutPoint != 0)
        {
            if (painted) paintedFrames++; else if (litScene) missedFrames++;
            if (!painted && litScene && savedMissed < 3) SaveSwitches($"cut-missed-{++savedMissed}.txt");
            else if (painted && savedGood < 1) SaveSwitches($"cut-good-{++savedGood}.txt");
        }
        switches.Clear();
        litScene = false;
        seeThroughLit = painted = cameraTaken = false;
        Cut.OnPresent();
        testFrames++;
        previousTarget = 0;
        if (!dump.HasPending) return;
        D3DUtil.GetGameDevice(out var ctx, out var device);
        try { dump.ReadbackIfPending(ctx); }
        finally { ctx->Release(); device->Release(); }
    }

    private static nint[] BoundInputs()
    {
        var r = new nint[10];
        D3DUtil.GetGameDevice(out var ctx, out var device);
        try
        {
            var srvs = stackalloc ID3D11ShaderResourceView*[10];
            ctx->PSGetShaderResources(0, 10, srvs);
            for (var i = 0; i < 10; i++) { r[i] = (nint)srvs[i]; if (srvs[i] != null) srvs[i]->Release(); }
        }
        finally { ctx->Release(); device->Release(); }
        return r;
    }

    private void SaveSwitches(string file)
    {
        try
        {
            var names = RenderInfo.BuildNameMap();
            var views = new System.Collections.Generic.Dictionary<nint, string>();
            foreach (var (tex, name) in names)
            {
                var v = (nint)((Texture*)tex)->D3D11ShaderResourceView;
                if (v != 0) views.TryAdd(v, name);
            }
            var sb = new StringBuilder();
            for (var i = 0; i < switches.Count; i++)
            {
                sb.Append("      had bound:");
                for (var k = 0; k < 10; k++)
                    if (switches[i].Inputs[k] != 0) sb.Append($" t{k}={(views.TryGetValue(switches[i].Inputs[k], out var vn) ? vn : "other")}");
                sb.AppendLine().AppendLine($"#{i} -> {(names.TryGetValue(switches[i].Target, out var tn) ? tn : "other")}");
            }
            File.WriteAllText(Path.Combine(capturesDir, file), sb.ToString());
            Plugin.Log.Information($"Cut test: wrote {file}");
        }
        catch (Exception e) { Plugin.Log.Debug("cut capture: " + e.Message); }
    }

    private void SaveMotion(RenderTargetManager* rtm)
    {
        var velocity = RenderInfo.TextureAt(rtm, VelocityOffset);
        D3DUtil.GetGameDevice(out var ctx, out var device);
        try
        {
            dump.Queue(ctx, device, new[]
            {
                ("depth.bin", (nint)rtm->DepthStencil->D3D11Texture2D),
                ("gbuffer0.bin", (nint)rtm->GBuffers[0].Value->D3D11Texture2D),
                ("gbuffer3.bin", (nint)rtm->GBuffers[3].Value->D3D11Texture2D),
                ("velocity.bin", velocity == null ? 0 : (nint)velocity->D3D11Texture2D),
                ("gbuffer2.bin", (nint)rtm->GBuffers[2].Value->D3D11Texture2D),
                ("hair0.bin", (nint)RenderInfo.TextureAt(rtm, CoreRenderer.HairOffsets[0])->D3D11Texture2D),
                ("hair1.bin", (nint)RenderInfo.TextureAt(rtm, CoreRenderer.HairOffsets[1])->D3D11Texture2D),
                ("hair2.bin", (nint)RenderInfo.TextureAt(rtm, CoreRenderer.HairOffsets[2])->D3D11Texture2D),
            }, Array.Empty<(string, nint)>(), $"last {lastCamera}\nthis {thisCamera}\n");
        }
        finally { ctx->Release(); device->Release(); }
    }

    private static string CameraText()
    {
        var cam = RenderInfo.GetRenderCamera();
        if (cam == null) return "";
        var v = (Matrix4x4)cam->ViewMatrix;
        var sb = new StringBuilder();
        foreach (var f in new[] { cam->ProjectionMatrix.M11, cam->ProjectionMatrix.M22, cam->NearPlane, v.M11, v.M12, v.M13, v.M21, v.M22, v.M23, v.M31, v.M32, v.M33, v.M41, v.M42, v.M43 })
            sb.Append(f.ToString("R", CultureInfo.InvariantCulture)).Append(' ');
        return sb.ToString();
    }

    public void Dispose()
    {
        pass.Dispose();
    }
}
