using System;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using FFXIVShader.Render;

namespace FFXIVShader.Windows;

public sealed class DebugWindow : Window
{
    private readonly Plugin plugin;
    private string report = "";
    private DateTime reportTime = DateTime.MinValue;

    public DebugWindow(Plugin plugin) : base("FFXIV Shader: Debug###FFXIVShaderDebug")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(500, 400), MaximumSize = new Vector2(float.MaxValue) };
    }

    public override void Draw()
    {
        var rec = plugin.Recorder;
        ImGui.Text($"Hooks: {rec.HookStatus}");
        ImGui.Text($"Frames seen: {rec.FramesSeen}   Render-target switches last frame: {rec.SetTargetsLastFrame}   Clears: {rec.ClearsLastFrame}");

        ImGui.Separator();
        if (ImGui.Button("Capture one frame's pass list"))
            rec.Arm();
        ImGui.SameLine();
        ImGui.Text(rec.CaptureStatus);
        if (rec.LastCapturePath is { } path)
        {
            ImGui.TextWrapped(path);
            if (ImGui.Button("Open capture file"))
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }

        var openOnLoad = plugin.Configuration.OpenDebugOnLoad;
        if (ImGui.Checkbox("Open this window when the plugin loads", ref openOnLoad))
        {
            plugin.Configuration.OpenDebugOnLoad = openOnLoad;
            plugin.Configuration.Save();
        }

        ImGui.Separator();
        // Refresh the live report twice a second; it is only for viewing.
        if ((DateTime.Now - reportTime).TotalMilliseconds > 500)
        {
            try { report = RenderInfo.BuildReport(); }
            catch (Exception e) { report = "Report failed: " + e; }
            reportTime = DateTime.Now;
        }
        if (ImGui.Button("Copy report to clipboard"))
            ImGui.SetClipboardText(report);

        using var child = Dalamud.Interface.Utility.Raii.ImRaii.Child("report", Vector2.Zero, true, ImGuiWindowFlags.HorizontalScrollbar);
        if (child.Success)
            ImGui.TextUnformatted(report);
    }
}
