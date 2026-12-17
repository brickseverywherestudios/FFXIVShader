using System;
using System.IO;
using System.Text;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVShader.Render;

namespace FFXIVShader.Windows;

/// <summary>
/// "Copy support report": what we need to know when the plugin behaves differently on someone else's PC, in one paste.
/// Graphics card, resolution, the game's upscaling, NVIDIA's files, our renderer's state and timings, and every setting.
/// Nothing personal: no character, world or account names.
/// </summary>
public sealed partial class DebugWindow
{
    private string supportStatus = "";

    private void DrawSupportButton()
    {
        if (ImGui.SmallButton("Copy support report"))
        {
            try
            {
                var text = BuildSupportReport();
                ImGui.SetClipboardText(text);
                var path = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "captures", "support-report.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
                supportStatus = "Copied: paste it to whoever helps you (also saved as captures/support-report.txt).";
            }
            catch (Exception e) { supportStatus = "Report failed: " + e.Message; }
        }
        if (supportStatus.Length > 0) { ImGui.SameLine(); ImGui.TextDisabled(supportStatus); }
    }

    private unsafe string BuildSupportReport()
    {
        var sb = new StringBuilder();
        var cfg = plugin.Configuration;
        sb.AppendLine($"FFXIV Shader support report, {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"Plugin version {typeof(Plugin).Assembly.GetName().Version}");
        sb.AppendLine($"Graphics card: {plugin.Scene.BridgeInfo}");

        var dev = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        if (dev != null) sb.AppendLine($"Game window {dev->Width}x{dev->Height}");
        var rtm = RenderTargetManager.Instance();
        if (rtm != null)
            sb.AppendLine($"Game 3D resolution {rtm->Resolution_Width}x{rtm->Resolution_Height}, upscaler scale {rtm->UpscalerRenderScale}, dynamic resolution scale {rtm->GraphicsRezoScale}");
        var fi = plugin.Scene.Bridge != null ? $"{plugin.Core.TracedSize}" : "not started";
        sb.AppendLine($"Our light is traced at {fi}");

        sb.AppendLine();
        sb.AppendLine($"Main switch {(cfg.MasterEnabled ? "on" : "OFF")}; atmosphere {(cfg.Volumetric.Enabled ? "on" : "OFF")}; our camera {(plugin.ToneMap.Enabled ? "on" : "OFF")}");
        sb.AppendLine($"NVIDIA files: {NvidiaFiles.Now} {NvidiaFiles.Message}");
        sb.AppendLine($"Renderer: {plugin.Core.Status}");
        var cut = plugin.Core.Cut;
        sb.AppendLine($"Our moment in the game's frame (SceneCut): {cut.Frames} frames, missed in {cut.Missed}; the game's reflection passes {(cut.GameReflections ? "seen" : "NOT seen")}; counting rule checked {cut.Compared}, wrong {cut.Wrong}");
        sb.AppendLine($"Frames lately: {FrameProfiler.AverageFrameMs():F1} ms ({1000 / Math.Max(FrameProfiler.AverageFrameMs(), 0.01):F0} fps)");
        sb.AppendLine($"Zone {Plugin.ClientState.TerritoryType}; weather {plugin.Volumetric.Weather.Name}");
        sb.AppendLine();
        sb.AppendLine("Numbers: " + plugin.Core.Numbers);
        if (FrameProfiler.Last is { } r)
        {
            sb.AppendLine();
            sb.AppendLine($"Last frame timing ({r.Taken:HH:mm:ss}), biggest first on the graphics card:");
            foreach (var (name, ms, _) in r.GpuTotals)
                if (ms >= 0.2) sb.AppendLine(FormattableString.Invariant($"  {ms,7:F2} ms  {name}"));
        }
        sb.AppendLine();
        sb.AppendLine("Settings:");
        sb.AppendLine(Newtonsoft.Json.JsonConvert.SerializeObject(cfg, Newtonsoft.Json.Formatting.Indented));
        return sb.ToString();
    }
}
