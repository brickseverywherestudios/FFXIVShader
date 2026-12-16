using System;
using System.Numerics;

namespace FFXIVShader.Render;

/// <summary>
/// Photo mode: while the camera is perfectly still, the noisy ray-traced and ray-marched effects stop
/// using short "smooth over a few frames" settings and instead accumulate hundreds of frames (and drop
/// their denoise blur once enough have built up), converging to a clean, sharp image for screenshots.
/// Anything that moves (the camera) restarts the accumulation.
/// </summary>
public static class PhotoMode
{
    public static bool Enabled;
    /// <summary>Frames the camera has been perfectly still for.</summary>
    public static int StillFrames { get; private set; }
    /// <summary>True when accumulating (enabled and the camera has been still for a few frames).</summary>
    public static bool Active => Enabled && StillFrames >= 3;
    /// <summary>Enough frames that denoise blurs can be turned off.</summary>
    public static bool Converging => Active && StillFrames >= 48;

    private static Matrix4x4 last;

    /// <summary>History length to use for a temporal effect: grows with the still frames, capped.</summary>
    public static float History(float normal, float max = 512) => Active ? Math.Clamp(StillFrames, normal, max) : normal;

    /// <summary>Render thread, once per frame (Present).</summary>
    public static unsafe void OnPresent()
    {
        var cam = RenderInfo.GetRenderCamera();
        if (cam == null) { StillFrames = 0; return; }
        var v = (Matrix4x4)cam->ViewMatrix;
        var d = v - last;
        var still = MathF.Abs(d.M11) + MathF.Abs(d.M12) + MathF.Abs(d.M13) + MathF.Abs(d.M21) + MathF.Abs(d.M22) + MathF.Abs(d.M23) +
                    MathF.Abs(d.M31) + MathF.Abs(d.M32) + MathF.Abs(d.M33) + MathF.Abs(d.M41) + MathF.Abs(d.M42) + MathF.Abs(d.M43) < 1e-4f;
        StillFrames = still ? Math.Min(StillFrames + 1, 1_000_000) : 0;
        last = v;
    }
}
