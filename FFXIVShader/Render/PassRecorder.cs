using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

namespace FFXIVShader.Render;

/// <summary>
/// Hooks the game's own render-command functions (addresses from FFXIVClientStructs) and, when armed,
/// records the ordered list of render-target switches for exactly one frame.
///
/// Why these two functions:
///  - ImmediateContext.DoSetTargetCommand: the game calls it every time it switches render targets,
///    i.e. at the start of (almost) every pass. The pass list tells us where the 3D scene ends,
///    where tonemapping happens, and where UI drawing starts: our future injection point.
///  - SwapChain.Present: end of frame, used to bracket the recording.
///
/// Nothing is drawn or changed: every detour calls the original function unchanged.
/// </summary>
public sealed unsafe class PassRecorder : IDisposable
{
    private delegate void DoSetTargetDelegate(ImmediateContext* ctx, RenderCommandSetTarget* cmd);
    private delegate void DoClearDelegate(ImmediateContext* ctx, void* cmd);
    private delegate void PresentDelegate(SwapChain* swapChain);

    private readonly Hook<DoSetTargetDelegate>? setTargetHook;
    private readonly Hook<DoClearDelegate>? clearHook;
    private readonly Hook<PresentDelegate>? presentHook;
    private readonly string captureDir;

    private enum State { Idle, Armed, Recording }
    private volatile State state = State.Idle;

    private readonly List<string> events = new();
    private readonly HashSet<nint> described = new();
    private Dictionary<nint, string> names = new();
    private int eventIndex;

    // Live counters, shown in the debug window to prove the hooks fire.
    private int setTargetsThisFrame, clearsThisFrame;
    public int SetTargetsLastFrame { get; private set; }
    public int ClearsLastFrame { get; private set; }
    public long FramesSeen { get; private set; }
    public int RenderThreadId { get; private set; }

    public delegate void SetTargetCallback(RenderCommandSetTarget* cmd);

    /// <summary>Called on the render thread for every target switch, BEFORE the game performs it.</summary>
    public SetTargetCallback? BeforeSetTarget { get; set; }

    /// <summary>Called on the render thread at the start of each Present, before the frame is shown.</summary>
    public Action? BeforePresent { get; set; }

    public string HookStatus { get; }
    public string CaptureStatus { get; private set; } = "No capture yet.";
    public string? LastCapturePath { get; private set; }

    public PassRecorder(string configDir)
    {
        captureDir = Path.Combine(configDir, "captures");
        var status = new List<string>();

        setTargetHook = TryHook<DoSetTargetDelegate>("ImmediateContext.DoSetTargetCommand",
            ImmediateContext.Addresses.DoSetTargetCommand.Value, SetTargetDetour, status);
        clearHook = TryHook<DoClearDelegate>("ImmediateContext.DoClearCommand",
            ImmediateContext.Addresses.DoClearCommand.Value, ClearDetour, status);
        presentHook = TryHook<PresentDelegate>("SwapChain.Present",
            SwapChain.Addresses.Present.Value, PresentDetour, status);

        HookStatus = string.Join(", ", status);
    }

    private static Hook<T>? TryHook<T>(string name, nint address, T detour, List<string> status) where T : Delegate
    {
        if (address == 0)
        {
            status.Add($"{name}: NOT FOUND");
            Plugin.Log.Warning($"{name}: address not resolved by FFXIVClientStructs (game patch?). Hook skipped.");
            return null;
        }
        try
        {
            var hook = Plugin.GameInterop.HookFromAddress(address, detour);
            hook.Enable();
            status.Add($"{name}: ok");
            Plugin.Log.Information($"Hooked {name} at 0x{address:X}");
            return hook;
        }
        catch (Exception e)
        {
            status.Add($"{name}: FAILED");
            Plugin.Log.Error(e, $"Failed to hook {name}");
            return null;
        }
    }

    /// <summary>Record the next complete frame.</summary>
    public void Arm()
    {
        if (presentHook == null || setTargetHook == null)
        {
            CaptureStatus = "Cannot capture: hooks missing (see hook status).";
            return;
        }
        CaptureStatus = "Armed: waiting for next frame...";
        state = State.Armed;
    }

    private void SetTargetDetour(ImmediateContext* ctx, RenderCommandSetTarget* cmd)
    {
        setTargetsThisFrame++;
        if (state == State.Recording)
        {
            try { RecordSetTarget(cmd); }
            catch (Exception e) { events.Add($"!! record error: {e.Message}"); }
        }
        try { BeforeSetTarget?.Invoke(cmd); }
        catch (Exception e) { Plugin.Log.Error(e, "BeforeSetTarget callback"); }
        setTargetHook!.Original(ctx, cmd);
    }

    private void ClearDetour(ImmediateContext* ctx, void* cmd)
    {
        clearsThisFrame++;
        if (state == State.Recording)
            events.Add($"#{eventIndex++,4}   Clear");
        clearHook!.Original(ctx, cmd);
    }

    private void PresentDetour(SwapChain* swapChain)
    {
        try
        {
            FramesSeen++;
            RenderThreadId = Environment.CurrentManagedThreadId;
            SetTargetsLastFrame = setTargetsThisFrame;
            ClearsLastFrame = clearsThisFrame;
            setTargetsThisFrame = clearsThisFrame = 0;

            if (state == State.Recording)
            {
                state = State.Idle;
                FinishCapture();
            }
            else if (state == State.Armed)
            {
                events.Clear();
                described.Clear();
                eventIndex = 0;
                names = RenderInfo.BuildNameMap();
                state = State.Recording;
            }
        }
        catch (Exception e)
        {
            state = State.Idle;
            Plugin.Log.Error(e, "PassRecorder present detour");
        }
        try { BeforePresent?.Invoke(); }
        catch (Exception e) { Plugin.Log.Error(e, "BeforePresent callback"); }
        presentHook!.Original(swapChain);
    }

    private void RecordSetTarget(RenderCommandSetTarget* cmd)
    {
        var sb = new StringBuilder();
        sb.Append($"#{eventIndex++,4} SetTarget n={cmd->RenderTargetCount}");
        var n = Math.Clamp(cmd->RenderTargetCount, 0, 5);
        for (var i = 0; i < n; i++)
            sb.Append($"  rt{i}={Name(cmd->RenderTargets[i].Value)}");
        sb.Append($"  depth={Name(cmd->DepthBuffer)}");
        events.Add(sb.ToString());
    }

    /// <summary>Texture name; the first time a texture appears in the capture, also its full description.</summary>
    private string Name(Texture* tex)
    {
        if (tex == null) return "-";
        var key = (nint)tex;
        var name = names.TryGetValue(key, out var n) ? n : $"tex@{key:X}";
        if (described.Add(key)) name += $" <{RenderInfo.Describe(tex)}>";
        return name;
    }

    private void FinishCapture()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"FFXIV Shader pass capture, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Hooks: {HookStatus}");
        sb.AppendLine($"Render thread id: {RenderThreadId}");
        sb.AppendLine();
        sb.AppendLine(RenderInfo.BuildReport());
        sb.AppendLine("=== Pass list (one frame, in execution order) ===");
        foreach (var e in events) sb.AppendLine(e);
        var text = sb.ToString();
        var count = events.Count;

        // Write the file off the render thread.
        Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(captureDir);
                var path = Path.Combine(captureDir, $"frame-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                File.WriteAllText(path, text);
                LastCapturePath = path;
                CaptureStatus = $"Captured {count} events.";
                Plugin.Log.Information($"Pass capture written: {path}");
            }
            catch (Exception e)
            {
                CaptureStatus = "Capture write failed: " + e.Message;
                Plugin.Log.Error(e, "Writing pass capture");
            }
        });
    }

    public void Dispose()
    {
        presentHook?.Dispose();
        clearHook?.Dispose();
        setTargetHook?.Dispose();
    }
}
