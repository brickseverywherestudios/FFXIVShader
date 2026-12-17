using FFXIVShader.Render;
using Dalamud.Bindings.ImGui;

namespace FFXIVShader.Windows;

/// <summary>The Frame timing tab: opens the timeline (TimelineWindow) and takes a frame.</summary>
public sealed partial class DebugWindow
{
    private void DrawTiming()
    {
        if (ImGui.Button("Open the frame timeline (also /fxshader timeline)")) plugin.Timeline.IsOpen = true;
        ImGui.SameLine();
        if (ImGui.Button("Capture frame")) { plugin.Timeline.IsOpen = true; FrameProfiler.Arm(); }
        ImGui.TextWrapped(FrameProfiler.Status);
        if (FrameProfiler.Last?.File is { } file) ImGui.TextDisabled(file);
    }
}
