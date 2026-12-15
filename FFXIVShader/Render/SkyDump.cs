using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using EnvScene = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.EnvScene;
using EnvSpace = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.EnvSpace;

namespace FFXIVShader.Render;

/// <summary>
/// One-off dump for finding where the game keeps the VISIBLE sun/moon direction (the shadow light we use
/// is deliberately offset from it). Writes the raw bytes of the environment manager (incl. the
/// undocumented EnvSimulator), its EnvScene and EnvSpace, plus the camera's forward direction. The player
/// points the camera straight at the sun (or moon) first, so the camera direction is the ground truth to
/// search the bytes for. Taken on the game thread. Files: captures/skydump-TIME/.
/// </summary>
public sealed unsafe class SkyDump
{
    public volatile bool Requested;
    public string Status { get; private set; } = "";
    private readonly string captureDir;

    public SkyDump(string captureDir) => this.captureDir = captureDir;

    /// <summary>Game thread (framework update).</summary>
    public void OnFrameworkUpdate()
    {
        if (!Requested) return;
        Requested = false;
        try { Take(); }
        catch (Exception e)
        {
            Status = "Failed: " + e.Message;
            Plugin.Log.Error(e, "Sky dump");
        }
    }

    private void Take()
    {
        var env = EnvManager.Instance();
        if (env == null) { Status = "No environment manager."; return; }
        var cam = RenderInfo.GetRenderCamera();
        if (cam == null) { Status = "No camera."; return; }

        var dir = Path.Combine(captureDir, "skydump-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "envmanager.bin"), new ReadOnlySpan<byte>(env, sizeof(EnvManager)).ToArray());
        if (env->EnvScene != null)
            File.WriteAllBytes(Path.Combine(dir, "envscene.bin"), new ReadOnlySpan<byte>(env->EnvScene, sizeof(EnvScene)).ToArray());
        if (env->EnvSpace != null)
            File.WriteAllBytes(Path.Combine(dir, "envspace.bin"), new ReadOnlySpan<byte>(env->EnvSpace, sizeof(EnvSpace)).ToArray());

        // Camera forward in world space: the view matrix is world -> view (row-vector), the camera looks down -Z.
        var v = (Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        Matrix4x4.Invert(v, out var inv);
        var forward = -Vector3.Normalize(new Vector3(inv.M31, inv.M32, inv.M33));
        var pos = new Vector3(inv.M41, inv.M42, inv.M43);
        var ci = CultureInfo.InvariantCulture;
        var info = new StringBuilder();
        info.AppendLine(FormattableString.Invariant($"cameraForward {forward.X} {forward.Y} {forward.Z}"));
        info.AppendLine(FormattableString.Invariant($"cameraPosition {pos.X} {pos.Y} {pos.Z}"));
        info.AppendLine($"dayTimeSeconds {env->DayTimeSeconds.ToString("R", ci)}");
        info.AppendLine($"activeWeather {env->ActiveWeather}");
        info.AppendLine($"territory {Plugin.ClientState.TerritoryType}");
        info.AppendLine($"sizes envmanager {sizeof(EnvManager)} envscene {sizeof(EnvScene)} envspace {sizeof(EnvSpace)}");
        File.WriteAllText(Path.Combine(dir, "info.txt"), info.ToString());
        Status = "Saved " + Path.GetFileName(dir) + ".";
        Plugin.Log.Information("Sky dump: " + dir);
    }
}
