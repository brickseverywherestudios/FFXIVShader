using System;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using FFXIVShader.Render;

namespace FFXIVShader.Windows;

/// <summary>The Diagnostics and Texture viewer tabs: tools for looking into the game's renderer. None change the picture for good.</summary>
public sealed partial class DebugWindow
{
    private static readonly Vector4 Heading = new(1f, 0.85f, 0.5f, 1f);

    /// <summary>Our renderer: above the tabs.</summary>
    private void DrawCore()
    {
        var cfg = plugin.Configuration;
        if (!cfg.MasterEnabled) return;
        var s = cfg.Core;
        ImGui.TextDisabled(plugin.Core.Status);
        ImGui.SetNextItemWidth(200);
        ImGui.SliderInt("Quality (light paths per pixel)##core", ref s.Paths, 1, 8);
        if (ImGui.IsItemDeactivatedAfterEdit()) cfg.Save();
        ImGui.SetNextItemWidth(200);
        ImGui.Combo("Look at##core", ref s.View, new[] { "The picture", "Before NVIDIA's clean-up", "Surface colours", "Surface directions", "Hair-edge layer", "Light only", "Hair strand direction", "Characters in our copy's colours", "Scenery in our copy's colours", "Scenery in our copy's directions", "Our copy alone" }, 11);
        ImGui.SameLine();
        ImGui.Checkbox("Lights off (solid things must turn black)##core", ref s.LightsOff);
        if (ImGui.Checkbox("Real hair strands (test)##core", ref s.StrandHair)) plugin.Configuration.Save();
        if (ImGui.Checkbox("Our own water (test)##core", ref s.OwnWater)) plugin.Configuration.Save();
        if (ImGui.Checkbox("Grass in our copy (test: wrong shapes)##core", ref s.GrassCopy))
        {
            plugin.Configuration.Save();
            plugin.Scene.Capture.Requested = true;
        }
        ImGui.TextWrapped(plugin.Core.Numbers);
        ImGui.Separator();
    }

    private void DrawDiagnostics()
    {
        var rt = plugin.Scene;
        ImGui.TextColored(Heading, "Our copy of the world");
        ImGui.TextWrapped($"DX12 device: {rt.BridgeInfo}");
        if (ImGui.Button("Capture world")) rt.Capture.Requested = true;
        ImGui.SameLine();
        ImGui.TextDisabled("(expect a short hitch)");
        ImGui.TextWrapped(rt.Capture.Status);
        if (rt.WorldStatus.Length > 0) ImGui.TextWrapped(rt.WorldStatus);
        var check = plugin.WorldCheck.Enabled;
        if (ImGui.Checkbox("Show world check", ref check)) plugin.WorldCheck.Enabled = check;
        ImGui.SameLine();
        ImGui.TextDisabled(plugin.WorldCheck.Status);
        ImGui.TextDisabled("Grey = matches the game. Red = wrong distance. Yellow = missing from our copy. Blue = extra in our copy. Cyan tint = water.");
        var cell = rt.TerrainAtCellCentre;
        if (ImGui.Checkbox("Terrain placement: grid-cell centre (try if the ground is red)", ref cell))
        {
            rt.TerrainAtCellCentre = cell;
            rt.RebuildRequested = true;
        }
        var tol = plugin.WorldCheck.Tolerance * 100f;
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderFloat("Tolerance (% of distance)", ref tol, 0.5f, 10f, "%.1f")) plugin.WorldCheck.Tolerance = tol / 100f;
        DrawCharacterToggle("diag");
        var snap = RenderInfo.UseCameraSnapshot;
        if (ImGui.Checkbox("Timing fix (camera and pose as the game drew them, not live)", ref snap))
        {
            RenderInfo.UseCameraSnapshot = snap;
            plugin.Configuration.CameraSnapshot = snap;
            plugin.Configuration.Save();
        }

        ImGui.Separator();
        ImGui.TextColored(Heading, "Material view");
        ImGui.TextWrapped("What the game stored about each pixel. The yellow crosshair follows the mouse pointer and reads the values under it.");
        var mv = plugin.Materials;
        var mouse = ImGui.GetIO().MousePos - ImGui.GetMainViewport().Pos;
        mv.ProbeX = mouse.X;
        mv.ProbeY = mouse.Y;
        var on = mv.Enabled;
        if (ImGui.Checkbox("Show material view", ref on)) mv.Enabled = on;
        ImGui.SameLine();
        ImGui.TextDisabled(mv.Status);
        var mode = mv.Mode;
        ImGui.SetNextItemWidth(330);
        if (ImGui.Combo("Show##matview", ref mode, MaterialView.ModeNames, MaterialView.ModeNames.Length)) mv.Mode = mode;
        if (mv.Enabled) ImGui.TextWrapped(mv.Probe);
        ImGui.TextDisabled(SunState.Describe());

        ImGui.Separator();
        ImGui.TextColored(Heading, "Save data for analysis");
        ImGui.TextDisabled("Files go to the plugin's captures folder.");
        if (ImGui.Button("Character")) plugin.CharacterDump.Requested = true;
        ImGui.SameLine();
        ImGui.TextDisabled(plugin.CharacterDump.Status);
        if (ImGui.Button("Sky (camera on the sun or moon)")) plugin.SkyDump.Requested = true;
        ImGui.SameLine();
        ImGui.TextDisabled(plugin.SkyDump.Status);
        if (ImGui.Button("Sun shadows")) plugin.Volumetric.Dump.Requested = true;
        ImGui.SameLine();
        ImGui.TextDisabled(plugin.Volumetric.Dump.Status);
        if (ImGui.Button("The game's tonemap"))
        {
            plugin.ToneMap.Calibrator.Requested = true;
            plugin.Recorder.Arm(); // same moment: also log which textures each pass reads
        }
        ImGui.SameLine();
        ImGui.TextDisabled(plugin.ToneMap.Calibrator.Status);

        ImGui.Separator();
        ImGui.TextColored(Heading, "Hooks and render report");
        DrawHooksAndReport();
    }

    private void DrawHooksAndReport()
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

        using var child = ImRaii.Child("report", new Vector2(0, 300), true, ImGuiWindowFlags.HorizontalScrollbar);
        if (child.Success)
            ImGui.TextUnformatted(report);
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
