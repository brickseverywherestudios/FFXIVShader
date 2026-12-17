using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Threading;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

namespace FFXIVShader.Render;

/// <summary>
/// The game sways leaves, banners and flags itself, on the graphics card (docs/findings.md, "How the game sways leaves and
/// flags"). Before each draw it hands its vertex shader the numbers it reads, as plain memory; this watches that hand-over.
///  - The block "g_WavingParam" (3 rows: wind, up, strengths) carries the wind as an arrow whose length is how far things
///    sway. We put our wind there, so leaves sway the way our clouds, waves and hair move. The game writes these blocks only
///    when its own wind turns, so we give its wind back when switched off.
///  - The instance block (6 rows per object: its world matrix, then strength, timer and a random number) says when each tree
///    sways; <see cref="SwayScene"/> moves our copy of the nearest ones the same way, so their shadows follow the leaves.
/// Everything runs on the render thread, like our own frame.
/// </summary>
public sealed unsafe class GameWind : IDisposable
{
    private delegate void SetVertexShaderDelegate(ImmediateContext* ctx, VertexShader* shader, nint* blocks);

    private readonly Hook<SetVertexShaderDelegate>? hook;
    private readonly SetVertexShaderDelegate? original;
    private int inFlight;
    private volatile bool stopping;

    /// <summary>Game units of sway per m/s of our wind: the game's own wind is 1.47 long in fair weather, where ours is 6.4 m/s.</summary>
    public const float SwayPerSpeed = 1.47f / 6.4f;
    /// <summary>The block's instance rows: world matrix (3), then strength, timer, random number (1), then 2 more.</summary>
    private const int RowsPerObject = 6, InstanceBlockRows = 198;

    private volatile bool active;
    private float windX, windZ;
    private Vector3 gameWind;

    /// <summary>What the swaying shaders read last, turned back into the world: wind (ours when on), up, strengths (x for the swing, y for the bob).</summary>
    public Vector3 Wind { get; private set; }
    public Vector3 Up { get; private set; } = Vector3.UnitY;
    public Vector2 Strengths { get; private set; } = Vector2.One;

    /// <summary>One object's sway as the game drew it last: strength, timer, random number, and when that was.</summary>
    public readonly record struct Swing(float Strength, float Timer, float Noise, long Seen);

    /// <summary>Collect the objects' swings (set by <see cref="SwayScene"/> while it uses them).</summary>
    public volatile bool Collect;
    private readonly Dictionary<(int, int, int), Swing> swings = new();
    /// <summary>How fast the objects' timers run, per second (measured).</summary>
    public float TimerRate { get; private set; } = 1;
    private int rateSamples;

    /// <summary>Diagnostics: write the vertex shaders' blocks of the next few thousand draws to this file.</summary>
    public volatile string? DumpFile;
    private StringBuilder? dump;
    private int dumpCalls;
    private readonly HashSet<string> dumped = new();

    public string Status { get; private set; } = "";

    public GameWind()
    {
        var address = ImmediateContext.Addresses.SetVertexShader.Value;
        if (address == 0) { Status = "SetVertexShader not found."; return; }
        hook = Plugin.GameInterop.HookFromAddress<SetVertexShaderDelegate>(address, OnSetVertexShader);
        original = hook.Original;
        hook.Enable();
    }

    /// <summary>Framework thread: our wind (m/s towards x and z), or null to leave the game's.</summary>
    public void Set(Vector2? wind)
    {
        if (wind is { } w) { windX = w.X * SwayPerSpeed; windZ = w.Y * SwayPerSpeed; }
        active = wind != null;
    }

    /// <summary>Render thread: the swing of the object standing at this point (world), if the game drew it.</summary>
    public bool TryGetSwing(Vector3 at, out Swing swing)
    {
        var k = Key(at);
        for (var dx = -1; dx <= 1; dx++)
        for (var dy = -1; dy <= 1; dy++)
        for (var dz = -1; dz <= 1; dz++)
            if (swings.TryGetValue((k.Item1 + dx, k.Item2 + dy, k.Item3 + dz), out swing)) return true;
        swing = default;
        return false;
    }

    private static (int, int, int) Key(Vector3 p) => ((int)MathF.Round(p.X * 20), (int)MathF.Round(p.Y * 20), (int)MathF.Round(p.Z * 20));

    private void OnSetVertexShader(ImmediateContext* ctx, VertexShader* shader, nint* blocks)
    {
        Interlocked.Increment(ref inFlight);
        var started = FrameProfiler.Recording ? Stopwatch.GetTimestamp() : 0;
        try
        {
            if (!stopping && shader != null && (nint)blocks > 0x10000)
            {
                if (Replace(shader, blocks) && Collect) Gather(shader, blocks);
                if (DumpFile != null || dump != null) Look(shader, blocks);
            }
        }
        catch { }
        if (started != 0) FrameProfiler.AddHook("wind for swaying (vertex shaders)", Stopwatch.GetTimestamp() - started);
        original!(ctx, shader, blocks);
        Interlocked.Decrement(ref inFlight);
    }

    /// <summary>A waving block: a wind arrow, then a unit up vector, then strengths.</summary>
    private static bool IsWaving(float* f) =>
        MathF.Abs(f[4] * f[4] + f[5] * f[5] + f[6] * f[6] - 1) < 0.02f && f[5] > 0.5f && MathF.Abs(f[0]) < 20 && MathF.Abs(f[2]) < 20 &&
        f[8] >= 0 && f[8] < 20 && f[9] >= 0 && f[9] < 20;

    /// <summary>Puts our wind into the shader's waving blocks. True if it has one: it sways things.</summary>
    private bool Replace(VertexShader* shader, nint* blocks)
    {
        var pairs = Math.Min((int)shader->ConstantBufferCount, 14);
        var sways = false;
        hasView = FindView(shader, blocks);
        for (var i = 0; i < pairs; i++)
        {
            var at = blocks[i * 2];
            if (at < 0x10000 || (int)blocks[i * 2 + 1] != 3) continue;
            var f = (float*)at;
            if (!IsWaving(f)) continue;
            sways = true;
            // The scenery is drawn in view space (turned to the camera, the camera at 0): so are the wind and up here.
            if (!hasView) continue;
            var game = ToWorld(new Vector3(f[0], f[1], f[2]));
            var ours = new Vector3(windX, 0, windZ);
            if (Vector3.Distance(game, ours) > 0.01f && Vector3.Distance(game, gameWind) > 0.05f)
            {
                gameWind = game;
                Plugin.Log.Debug($"The game's wind for swaying: {game.X:F3} {game.Y:F3} {game.Z:F3} (length {game.Length():F2}); strengths {f[8]:G3} {f[9]:G3}.");
            }
            // Switched off, the game puts its own back whenever the camera turns (it writes these blocks only then).
            if (active)
            {
                var v = ToView(ours);
                f[0] = v.X; f[1] = v.Y; f[2] = v.Z;
            }
            Wind = active ? ours : game;
            Up = ToWorld(new Vector3(f[4], f[5], f[6]));
            Strengths = new Vector2(f[8], f[9]);
        }
        return sways;
    }

    /// <summary>The draw's camera: the first 3 rows of its camera block (59 rows), world to view (v = row . (w, 1)).</summary>
    private const int CameraBlockRows = 59;
    private Vector4 view0, view1, view2;
    private bool hasView;

    private bool FindView(VertexShader* shader, nint* blocks)
    {
        var entries = shader->ConstantBuffersSpan;
        var pairs = Math.Min(Math.Min((int)shader->ConstantBufferCount, 14), entries.Length);
        for (var i = 0; i < pairs; i++)
        {
            if (entries[i].Size != CameraBlockRows) continue;
            var at = blocks[i * 2];
            if (at < 0x10000 || (int)blocks[i * 2 + 1] < 3) return false;
            var f = (float*)at;
            view0 = new Vector4(f[0], f[1], f[2], f[3]); view1 = new Vector4(f[4], f[5], f[6], f[7]); view2 = new Vector4(f[8], f[9], f[10], f[11]);
            return float.IsFinite(view0.X + view1.Y + view2.Z + view0.W + view1.W + view2.W);
        }
        return false;
    }

    /// <summary>A direction from world to view, and back (the turn alone).</summary>
    private Vector3 ToView(Vector3 w) => new(view0.X * w.X + view0.Y * w.Y + view0.Z * w.Z, view1.X * w.X + view1.Y * w.Y + view1.Z * w.Z, view2.X * w.X + view2.Y * w.Y + view2.Z * w.Z);
    private Vector3 ToWorld(Vector3 v) => new(view0.X * v.X + view1.X * v.Y + view2.X * v.Z, view0.Y * v.X + view1.Y * v.Y + view2.Y * v.Z, view0.Z * v.X + view1.Z * v.Y + view2.Z * v.Z);
    private Vector3 PlaceToWorld(Vector3 v) => ToWorld(v - new Vector3(view0.W, view1.W, view2.W));

    /// <summary>Notes each drawn object's swing by where it stands.</summary>
    private void Gather(VertexShader* shader, nint* blocks)
    {
        if (!hasView) return;
        var entries = shader->ConstantBuffersSpan;
        var pairs = Math.Min(Math.Min((int)shader->ConstantBufferCount, 14), entries.Length);
        for (var i = 0; i < pairs; i++)
        {
            if (entries[i].Size != InstanceBlockRows) continue;
            var at = blocks[i * 2];
            var rows = (int)blocks[i * 2 + 1];
            if (at < 0x10000 || rows < RowsPerObject || rows > InstanceBlockRows) continue;
            var now = Stopwatch.GetTimestamp();
            if (swings.Count > 50000) swings.Clear();
            for (var o = 0; o + RowsPerObject <= rows; o += RowsPerObject)
            {
                var r = (float*)at + o * 4;
                var place = PlaceToWorld(new Vector3(r[3], r[7], r[11]));
                if (!float.IsFinite(place.X + place.Y + place.Z)) continue;
                var swing = new Swing(r[12], r[13], r[14], now);
                var key = Key(place);
                if (swings.TryGetValue(key, out var before) && before.Seen != now)
                {
                    var seconds = (now - before.Seen) / (float)Stopwatch.Frequency;
                    var rate = (swing.Timer - before.Timer) / seconds;
                    if (seconds is > 0.005f and < 0.5f && rate is > 0 and < 100)
                        TimerRate = rateSamples++ == 0 ? rate : TimerRate + (rate - TimerRate) * 0.001f;
                }
                swings[key] = swing;
            }
            return;
        }
    }

    private void Look(VertexShader* shader, nint* blocks)
    {
        if (DumpFile != null && dump == null) { dump = new StringBuilder(); dumpCalls = 0; dumped.Clear(); }
        if (dump == null) return;
        // Pairs (address, size in 16-byte rows), as many as the shader has blocks (HairDraws.OnSetPixelShader).
        var pairs = Math.Min((int)shader->ConstantBufferCount, 14);
        var line = new StringBuilder();
        line.Append($"{(nint)shader:X}:");
        foreach (var b in shader->ConstantBuffersSpan) line.Append($" {b.Id:X8}/{b.Slot}/{b.Size}");
        if (dumped.Add(line.ToString()))
        {
            dump.AppendLine(line.ToString());
            for (var i = 0; i < pairs; i++)
            {
                var at = blocks[i * 2];
                var rows = (int)blocks[i * 2 + 1];
                if (at < 0x10000 || rows <= 0) continue;
                var f = (float*)at;
                var shown = rows <= 4 ? rows : Math.Min(rows, 12);
                dump.Append($"   block {i} ({rows} rows):");
                for (var r = 0; r < shown; r++) dump.Append($"  {f[r * 4]:G5} {f[r * 4 + 1]:G5} {f[r * 4 + 2]:G5} {f[r * 4 + 3]:G5} |");
                dump.AppendLine();
            }
        }
        if (++dumpCalls >= 30000)
        {
            dump.AppendLine($"Swings known: {swings.Count}; timers run {TimerRate:G4} per second; wind {Wind}, up {Up}, strengths {Strengths}.");
            try { System.IO.File.WriteAllText(DumpFile!, dump.ToString()); } catch { }
            dump = null;
            DumpFile = null;
        }
    }

    public void Dispose()
    {
        stopping = true;
        hook?.Disable();
        while (Volatile.Read(ref inFlight) > 0) Thread.Sleep(1);
        hook?.Dispose();
    }
}
