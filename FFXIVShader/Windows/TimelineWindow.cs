using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using FFXIVShader.Render;

namespace FFXIVShader.Windows;

/// <summary>
/// A frame laid out in time, in the manner of a micro profiler: press Capture, then zoom (mouse wheel), pan (drag),
/// zoom to a bar (double-click), see it all again (right-click or Fit). Data: <see cref="FrameProfiler"/>.
/// </summary>
public sealed class TimelineWindow : Window
{
    private const float RowHeight = 20, HeaderHeight = 18, RulerHeight = 22, HistoryHeight = 54;
    private static readonly string[] TrackNames = { "Graphics card", "Processor (the game's render thread)" };
    private double viewStart, viewLength = 20;
    private FrameProfiler.Report? shown;
    private bool lists = true;

    public TimelineWindow() : base("FFXIV Shader: Frame timeline###FFXIVShaderTimeline")
    {
        Size = new Vector2(1500, 720);
        SizeCondition = ImGuiCond.FirstUseEver;
        BgAlpha = 0.94f;
    }

    public override void Draw()
    {
        var r = FrameProfiler.Last;
        if (ImGui.Button("Capture frame")) FrameProfiler.Arm();
        ImGui.SameLine();
        if (ImGui.Button("Fit") && r != null) Fit(r);
        ImGui.SameLine();
        ImGui.Checkbox("Biggest-first lists", ref lists);
        ImGui.SameLine();
        ImGui.TextDisabled(FrameProfiler.Status);
        if (r != null)
        {
            ImGui.TextUnformatted(FormattableString.Invariant(
                $"Frames lately {r.AverageMs:F2} ms ({1000 / Math.Max(r.AverageMs, 0.01):F0} fps)   This frame: graphics card {r.GpuMs:F2} ms (ours {r.GpuOursMs:F2}), processor {r.FrameMs:F2} ms (ours {r.CpuOursMs:F2}, hooks {r.HooksMs:F2})"));
            ImGui.SameLine();
            if (FrameProfiler.GraphicsCardIsTheBrake(r)) ImGui.TextColored(new Vector4(1f, 0.6f, 0.3f, 1), "The graphics card is the brake.");
            else ImGui.TextColored(new Vector4(0.5f, 0.8f, 1f, 1), "The processor is the brake.");
        }
        DrawHistory(r);
        if (r == null) { ImGui.TextDisabled("Press Capture frame. Wheel = zoom, drag = move, double-click a bar = zoom to it, right-click = fit."); return; }
        if (r != shown) { shown = r; Fit(r); }
        var listHeight = lists ? 190f : 0;
        DrawTimeline(r, ImGui.GetContentRegionAvail() - new Vector2(0, listHeight));
        if (lists) DrawLists(r);
    }

    private void Fit(FrameProfiler.Report r)
    {
        viewStart = -0.2;
        viewLength = Math.Max(Math.Max(r.FrameMs, r.GpuMs), 1) + 0.6;
    }

    /// <summary>The last few hundred frames, the captured one in green.</summary>
    private static void DrawHistory(FrameProfiler.Report? r)
    {
        var draw = ImGui.GetWindowDrawList();
        var at = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        ImGui.InvisibleButton("history", new Vector2(width, HistoryHeight));
        draw.AddRectFilled(at, at + new Vector2(width, HistoryHeight), Colour(0.08f, 0.08f, 0.08f, 1));
        var count = (int)Math.Min(FrameProfiler.HistoryCount, FrameProfiler.HistoryLength);
        if (count == 0) return;
        var newest = FrameProfiler.HistoryCount - 1;
        var top = 33.4f;
        for (var i = 0; i < count; i++) top = Math.Max(top, FrameProfiler.History[(newest - i) % FrameProfiler.HistoryLength]);
        top = Math.Min(top, 100);
        var barWidth = width / FrameProfiler.HistoryLength;
        var mouse = ImGui.GetMousePos();
        string? tip = null;
        for (var i = 0; i < count; i++)
        {
            var index = (int)((newest - i) % FrameProfiler.HistoryLength);
            var ms = FrameProfiler.History[index];
            var x = at.X + width - (i + 1) * barWidth;
            var h = Math.Min(ms / top, 1) * (HistoryHeight - 2);
            var captured = r != null && index == r.HistoryIndex && FrameProfiler.HistoryCount - 1 - r.HistoryIndex < FrameProfiler.HistoryLength;
            var c = captured ? Colour(0.3f, 0.9f, 0.3f, 1) : ms > 20 ? Colour(0.95f, 0.45f, 0.1f, 1) : Colour(0.95f, 0.6f, 0.2f, 1);
            draw.AddRectFilled(new Vector2(x, at.Y + HistoryHeight - h), new Vector2(x + Math.Max(barWidth - 1, 1), at.Y + HistoryHeight), c);
            if (mouse.X >= x && mouse.X < x + barWidth && mouse.Y >= at.Y && mouse.Y <= at.Y + HistoryHeight)
                tip = FormattableString.Invariant($"{ms:F2} ms ({1000 / Math.Max(ms, 0.01):F0} fps){(captured ? ", the captured frame" : "")}");
        }
        foreach (var (ms, label) in new[] { (10f, "100 fps"), (16.7f, "60 fps"), (33.3f, "30 fps") })
        {
            if (ms > top) continue;
            var y = at.Y + HistoryHeight - ms / top * (HistoryHeight - 2);
            draw.AddLine(new Vector2(at.X, y), new Vector2(at.X + width, y), Colour(1, 1, 1, 0.25f));
            draw.AddText(new Vector2(at.X + 3, y - 13), Colour(1, 1, 1, 0.6f), label);
        }
        if (tip != null && ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
    }

    private void DrawTimeline(FrameProfiler.Report r, Vector2 size)
    {
        size.X = Math.Max(size.X, 200);
        size.Y = Math.Max(size.Y, 120);
        var at = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("timeline", size, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
        var hovered = ImGui.IsItemHovered();
        var io = ImGui.GetIO();
        var mouse = ImGui.GetMousePos();
        var scale = size.X / viewLength;                                  // pixels per ms
        var mouseMs = viewStart + (mouse.X - at.X) / scale;

        // Zoom round the mouse, move by dragging, fit with a right click.
        if (hovered && io.MouseWheel != 0)
        {
            var factor = Math.Pow(1.25, -io.MouseWheel);
            viewLength = Math.Clamp(viewLength * factor, 0.005, 400);
            viewStart = mouseMs - (mouse.X - at.X) / (size.X / viewLength);
            scale = size.X / viewLength;
        }
        if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left)) viewStart -= io.MouseDelta.X / scale;
        if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right)) Fit(r);

        var draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(at, at + size, true);
        draw.AddRectFilled(at, at + size, Colour(0.11f, 0.12f, 0.11f, 1));

        // Bands and the millisecond ruler.
        double[] steps = { 0.001, 0.002, 0.005, 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 50 };
        var step = steps.FirstOrDefault(s => s * scale >= 90, 50);
        var first = Math.Floor(viewStart / step);
        for (var k = first; k * step < viewStart + viewLength; k++)
        {
            var x = (float)(at.X + (k * step - viewStart) * scale);
            if (((long)k & 1) == 0) draw.AddRectFilled(new Vector2(x, at.Y + RulerHeight), new Vector2(x + (float)(step * scale), at.Y + size.Y), Colour(1, 1, 1, 0.035f));
            draw.AddLine(new Vector2(x, at.Y), new Vector2(x, at.Y + RulerHeight), Colour(1, 1, 1, 0.4f));
            draw.AddText(new Vector2(x + 3, at.Y + 3), Colour(1, 1, 1, 0.7f), FormattableString.Invariant($"{k * step:0.###} ms"));
        }
        foreach (var (ms, label) in new[] { (10.0, "100 fps"), (16.667, "60 fps") })
        {
            var x = (float)(at.X + (ms - viewStart) * scale);
            draw.AddLine(new Vector2(x, at.Y + RulerHeight), new Vector2(x, at.Y + size.Y), Colour(0.4f, 1, 0.4f, 0.5f), 1.5f);
            draw.AddText(new Vector2(x + 3, at.Y + RulerHeight + 1), Colour(0.4f, 1, 0.4f, 0.8f), label);
        }

        // The tracks, level by level.
        var y = at.Y + RulerHeight + 4;
        string? tip = null;
        FrameProfiler.Segment? zoomTo = null;
        for (var t = 0; t < 2; t++)
        {
            var bars = r.Segments.Where(s => s.Track == t).ToList();
            var depth = bars.Count == 0 ? 0 : bars.Max(s => s.Depth);
            draw.AddRectFilled(new Vector2(at.X, y), new Vector2(at.X + size.X, y + HeaderHeight), Colour(0, 0, 0, 0.45f));
            draw.AddText(new Vector2(at.X + 6, y + 2), Colour(1, 1, 1, 0.95f), TrackNames[t]);
            y += HeaderHeight + 2;
            foreach (var s in bars)
            {
                var x0 = (float)(at.X + (s.Start - viewStart) * scale);
                var x1 = (float)(at.X + (s.Start + s.Ms - viewStart) * scale);
                if (x1 < at.X || x0 > at.X + size.X) continue;
                x1 = Math.Max(x1, x0 + 1);
                var top = y + s.Depth * RowHeight;
                var a = new Vector2(x0, top);
                var b = new Vector2(x1, top + RowHeight - 2);
                draw.AddRectFilled(a, b, ColourOf(s));
                if (x1 - x0 > 3) draw.AddRect(a, b, s.Ours ? Colour(1, 0.6f, 0.1f, 0.9f) : Colour(0, 0, 0, 0.5f));
                if (x1 - x0 > 24)
                {
                    var name = s.Name;
                    var ms = FormattableString.Invariant($"{s.Ms:F3}ms");
                    var left = Math.Max(x0, at.X) + 3;
                    var room = x1 - left - 4;
                    var msWidth = ImGui.CalcTextSize(ms).X;
                    draw.PushClipRect(new Vector2(left, top), new Vector2(Math.Min(x1, at.X + size.X) - 2, top + RowHeight), true);
                    draw.AddText(new Vector2(left, top + 2), Colour(1, 1, 1, 1), name);
                    if (room > ImGui.CalcTextSize(name).X + msWidth + 10) draw.AddText(new Vector2(x1 - msWidth - 4, top + 2), Colour(1, 1, 1, 0.9f), ms);
                    draw.PopClipRect();
                }
                if (hovered && mouse.X >= x0 && mouse.X <= x1 && mouse.Y >= a.Y && mouse.Y <= b.Y)
                {
                    tip = FormattableString.Invariant($"{s.Name}\n{s.Ms:F3} ms ({s.Ms / Math.Max(r.FrameMs, 0.01) * 100:F1}% of the frame)\nfrom {s.Start:F3} to {s.Start + s.Ms:F3} ms\n{(s.Ours ? "ours" : "the game's")}, {TrackNames[t].ToLowerInvariant()}");
                    if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) zoomTo = s;
                }
            }
            y += (depth + 1) * RowHeight + 8;
        }

        // Where the mouse is, in time.
        if (hovered)
        {
            draw.AddLine(new Vector2(mouse.X, at.Y), new Vector2(mouse.X, at.Y + size.Y), Colour(1, 1, 1, 0.3f));
            draw.AddText(new Vector2(mouse.X + 4, at.Y + size.Y - 16), Colour(1, 1, 1, 0.8f), FormattableString.Invariant($"{mouseMs:F3} ms"));
        }
        draw.PopClipRect();
        if (zoomTo is { } z)
        {
            viewLength = Math.Max(z.Ms * 1.2, 0.005);
            viewStart = z.Start - z.Ms * 0.1;
        }
        if (tip != null) ImGui.SetTooltip(tip);
    }

    private static void DrawLists(FrameProfiler.Report r)
    {
        if (!ImGui.BeginTable("timelineLists", 2, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.ScrollY, new Vector2(0, 186))) return;
        ImGui.TableNextColumn();
        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "Graphics card, biggest first");
        foreach (var (name, ms, ours) in r.GpuTotals.Take(30)) Line(name, ms, ours);
        ImGui.TableNextColumn();
        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "Processor, biggest first");
        foreach (var (name, ms, ours) in r.CpuTotals.Take(30)) Line(name, ms, ours);
        ImGui.EndTable();
    }

    private static void Line(string name, double ms, bool ours)
    {
        var text = FormattableString.Invariant($"{ms,7:F3} ms  {name}");
        if (ours) ImGui.TextColored(new Vector4(0.95f, 0.65f, 0.3f, 1), text);
        else ImGui.TextUnformatted(text);
    }

    /// <summary>Each name its own colour (the same every capture); waiting in grey.</summary>
    private static uint ColourOf(FrameProfiler.Segment s)
    {
        if (s.Name.StartsWith("waiting")) return Colour(0.35f, 0.35f, 0.35f, 1);
        uint h = 2166136261;
        foreach (var ch in s.Name) h = (h ^ ch) * 16777619;
        var hue = (h % 360) / 360f;
        var (cr, cg, cb) = Hsv(hue, s.Ours ? 0.65f : 0.5f, s.Ours ? 0.75f : 0.55f);
        return Colour(cr, cg, cb, 1);
    }

    private static (float, float, float) Hsv(float h, float s, float v)
    {
        var i = (int)(h * 6) % 6;
        var f = h * 6 - MathF.Floor(h * 6);
        float p = v * (1 - s), q = v * (1 - f * s), t = v * (1 - (1 - f) * s);
        return i switch { 0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q) };
    }

    private static uint Colour(float r, float g, float b, float a) => ImGui.GetColorU32(new Vector4(r, g, b, a));
}
