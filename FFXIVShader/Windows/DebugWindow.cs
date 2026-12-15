using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using FFXIVShader.Render;

namespace FFXIVShader.Windows;

public sealed class DebugWindow : Window
{
    private readonly Plugin plugin;
    private string report = "";
    private DateTime reportTime = DateTime.MinValue;
    private List<RenderInfo.ViewableTarget> targets = new();
    private DateTime targetsTime = DateTime.MinValue;

    public DebugWindow(Plugin plugin) : base("FFXIV Shader: Debug###FFXIVShaderDebug")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(560, 450), MaximumSize = new Vector2(float.MaxValue) };
    }

    public override void OnClose() => plugin.Viewer.Enabled = false;

    public override void Draw()
    {
        // The viewer only renders while its tab is on screen.
        var viewerVisible = false;

        using (var tabs = ImRaii.TabBar("tabs"))
        {
            if (tabs.Success)
            {
                using (var tab = ImRaii.TabItem("Overview"))
                    if (tab.Success) DrawOverview();
                using (var tab = ImRaii.TabItem("Effects"))
                    if (tab.Success) DrawEffects();
                using (var tab = ImRaii.TabItem("Texture viewer"))
                {
                    if (tab.Success)
                    {
                        viewerVisible = true;
                        DrawViewer();
                    }
                }
            }
        }

        plugin.Viewer.Enabled = viewerVisible;
    }

    private void DrawOverview()
    {
        var rec = plugin.Recorder;
        ImGui.TextWrapped($"Hooks: {rec.HookStatus}");
        ImGui.Text($"Frames seen: {rec.FramesSeen}   Render-target switches last frame: {rec.SetTargetsLastFrame}");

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
        if ((DateTime.Now - reportTime).TotalMilliseconds > 500)
        {
            try { report = RenderInfo.BuildReport(); }
            catch (Exception e) { report = "Report failed: " + e; }
            reportTime = DateTime.Now;
        }
        if (ImGui.Button("Copy report to clipboard"))
            ImGui.SetClipboardText(report);

        using var child = ImRaii.Child("report", Vector2.Zero, true, ImGuiWindowFlags.HorizontalScrollbar);
        if (child.Success)
            ImGui.TextUnformatted(report);
    }

    private void DrawEffects()
    {
        var fx = plugin.TestEffect;
        ImGui.TextWrapped("Milestone 1 test effect. It is drawn into the game's own frame, after the 3D scene " +
                          "and before the UI, so the UI should stay completely untouched by it.");
        ImGui.Spacing();

        var enabled = fx.Enabled;
        if (ImGui.Checkbox("Enable test effect", ref enabled))
            fx.Enabled = enabled;

        var mode = fx.Mode;
        ImGui.SetNextItemWidth(300);
        if (ImGui.Combo("Mode", ref mode, TestEffect.ModeNames, TestEffect.ModeNames.Length))
            fx.Mode = mode;

        var strength = fx.Strength;
        ImGui.SetNextItemWidth(300);
        if (ImGui.SliderFloat("Strength", ref strength, 0f, 1f, "%.2f"))
            fx.Strength = strength;

        ImGui.Spacing();
        ImGui.TextWrapped($"Status: {fx.Status}");
        ImGui.Text($"Ran last frame: {(fx.AppliedLastFrame ? "yes" : "no")}   Frames applied: {fx.FramesApplied}");
    }

    private void DrawViewer()
    {
        var viewer = plugin.Viewer;

        if ((DateTime.Now - targetsTime).TotalSeconds > 1)
        {
            try { targets = RenderInfo.ListViewable(); }
            catch (Exception e) { Plugin.Log.Error(e, "Listing textures"); }
            targetsTime = DateTime.Now;
        }

        var selected = targets.FindIndex(t => t.Offset == viewer.SelectedOffset);
        var preview = selected >= 0 ? targets[selected].Name : "(pick a texture)";
        ImGui.SetNextItemWidth(260);
        using (var combo = ImRaii.Combo("Texture", preview))
        {
            if (combo.Success)
            {
                foreach (var t in targets)
                {
                    if (ImGui.Selectable($"{t.Name}  ({t.Description})", t.Offset == viewer.SelectedOffset))
                        viewer.SelectedOffset = t.Offset;
                }
            }
        }

        var mode = viewer.Mode;
        ImGui.SetNextItemWidth(260);
        if (ImGui.Combo("Show", ref mode, TextureViewer.ModeNames, TextureViewer.ModeNames.Length))
            viewer.Mode = mode;

        if (viewer.Mode == (int)TextureViewer.ViewMode.DepthDistance)
        {
            var maxDist = viewer.MaxDistance;
            ImGui.SetNextItemWidth(260);
            if (ImGui.SliderFloat("Max distance (white)", ref maxDist, 5f, 5000f, "%.0f", ImGuiSliderFlags.Logarithmic))
                viewer.MaxDistance = maxDist;
        }
        else
        {
            var scale = viewer.Scale;
            ImGui.SetNextItemWidth(260);
            if (ImGui.SliderFloat("Brightness", ref scale, 0.01f, 100f, "%.2f", ImGuiSliderFlags.Logarithmic))
                viewer.Scale = scale;
        }

        if (selected >= 0) ImGui.TextWrapped(targets[selected].Description);
        ImGui.TextWrapped(viewer.Status);

        var handle = viewer.OutputHandle;
        if (handle.IsNull || viewer.OutputWidth == 0) return;
        var avail = ImGui.GetContentRegionAvail();
        var aspect = (float)viewer.OutputHeight / viewer.OutputWidth;
        var size = new Vector2(avail.X, avail.X * aspect);
        if (size.Y > avail.Y && avail.Y > 50) size = new Vector2(avail.Y / aspect, avail.Y);
        ImGui.Image(handle, size);
    }
}
