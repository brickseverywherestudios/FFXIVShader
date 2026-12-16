using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace FFXIVShader.Render;

/// <summary>
/// "lamps" in captures/run.txt: writes one frame's lamps to captures/lamps.txt, as the game's lamp shaders get them
/// (LightParam, 98 floats, positions seen from the camera) and as the lamp objects say (docs/findings.md, "Lamps").
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class LampDump
{
    private readonly string file;
    private readonly List<float[]> drawn = new();
    private int state;                                  // 1 = asked for, 2 = recording this frame
    private Matrix4x4 view;

    public LampDump(string capturesDir) => file = Path.Combine(capturesDir, "lamps.txt");
    public bool Recording => state == 2;
    public void Ask() => state = 1;

    [DllImport("kernel32.dll")]
    private static extern bool ReadProcessMemory(nint process, nint address, void* to, nuint size, out nuint read);

    /// <summary>Render thread: a block of constants of a lamp draw.</summary>
    public void Block(nint address)
    {
        var b = new float[98];
        fixed (float* to = b)
            if (ReadProcessMemory(-1, address, to, 392, out var got) && got == 392) drawn.Add(b);
        var cam = RenderInfo.GetRenderCamera();
        if (cam != null) view = cam->ViewMatrix;
    }

    public void OnPresent()
    {
        if (state == 1) { drawn.Clear(); state = 2; return; }
        if (state != 2) return;
        state = 0;
        var sb = new StringBuilder();
        sb.AppendLine(FormattableString.Invariant($"view {view.M11} {view.M12} {view.M13} {view.M21} {view.M22} {view.M23} {view.M31} {view.M32} {view.M33} {view.M41} {view.M42} {view.M43}"));
        foreach (var b in drawn) sb.AppendLine("draw " + string.Join(" ", b.Select(x => x.ToString("0.#####", CultureInfo.InvariantCulture))));
        foreach (var l in LightCapture.Describe()) sb.AppendLine(l);
        try { File.WriteAllText(file, sb.ToString()); Plugin.Log.Information($"lamps.txt: {drawn.Count} lamp draws."); }
        catch (Exception e) { Plugin.Log.Warning("lamps.txt: " + e.Message); }
    }
}
