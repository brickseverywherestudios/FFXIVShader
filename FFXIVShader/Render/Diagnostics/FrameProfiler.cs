using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TerraFX.Interop.DirectX;

namespace FFXIVShader.Render;

/// <summary>
/// One frame, timed piece by piece, for the timeline window (Windows/TimelineWindow.cs; also "timing frame" in
/// captures/run.txt). Two tracks, each in levels:
///  - Graphics card (the game's queue). Level 0: every pass the game starts (named by what it draws into) and our work at
///    each switch. Level 1: which of our parts did that work. Level 2: our DX12 steps, inside "light" (the game's queue waits
///    for them there).
///  - Processor (the game's render thread). The same levels, plus timers inside our code (<see cref="Scope"/>) one level
///    further down, the wait in Present (long = the graphics card is the brake) and our hooks' time inside the game's draws.
/// Timestamps are taken only while recording; other frames only note how long they took (the history strip).
/// </summary>
public static unsafe class FrameProfiler
{
    private enum State { Idle, Armed, Recording, Reading }
    private enum Kind { Start, Pass, Begin, Child, End, PresentStart, PresentEnd, CpuBegin, CpuEnd }
    private readonly record struct Ev(Kind Kind, string Name, int Query, long Cpu);

    private const int MaxQueries = 4096;
    private static volatile State state = State.Idle;
    private static ID3D11Query*[]? queries;
    private static ID3D11Query* disjoint;
    private static int used;
    private static readonly List<Ev> events = new();
    private static Dictionary<nint, string> names = new();
    private static int waitedFrames;
    private static List<(string Step, double Ms)>? dx12;
    private static readonly Dictionary<string, long> hookTicks = new();

    /// <summary>One bar of the timeline: track 0 = graphics card, 1 = processor; depth 0 = top level.</summary>
    public readonly record struct Segment(int Track, int Depth, string Name, double Start, double Ms, bool Ours);

    public sealed class Report
    {
        public DateTime Taken;
        public List<Segment> Segments = new();
        public List<(string Name, double Ms, bool Ours)> GpuTotals = new(), CpuTotals = new();
        public double FrameMs, GpuMs, GpuOursMs, CpuOursMs, PresentWaitMs, HooksMs, AverageMs;
        public int HistoryIndex = -1;
        public string Text = "";
        public string? File;
    }

    public static Report? Last { get; private set; }
    public static string Status { get; private set; } = "Not taken yet.";
    /// <summary>True while a frame is being timed.</summary>
    public static bool Recording => state == State.Recording;
    public static string? Folder;

    /// <summary>How long recent frames took (processor, Present to Present), oldest first in ring order.</summary>
    public const int HistoryLength = 300;
    public static readonly float[] History = new float[HistoryLength];
    /// <summary>Frames noted so far; the newest is at (HistoryCount - 1) % HistoryLength.</summary>
    public static long HistoryCount { get; private set; }
    private static long lastPresent;

    /// <summary>The average of the last n frames, ms.</summary>
    public static double AverageFrameMs(int n = 60)
    {
        var count = (int)Math.Min(Math.Min(n, HistoryCount), HistoryLength);
        if (count == 0) return 0;
        double sum = 0;
        for (var i = 0; i < count; i++) sum += History[(HistoryCount - 1 - i) % HistoryLength];
        return sum / count;
    }

    /// <summary>
    /// The graphics card sets the pace when its frame takes about as long as frames come (it runs a little behind the
    /// processor, so one frame's processor time alone can look short).
    /// </summary>
    public static bool GraphicsCardIsTheBrake(Report r) => r.GpuMs >= r.AverageMs * 0.85;
    private static long recordedFrame = -1;

    /// <summary>Any thread: time the next whole frame.</summary>
    public static void Arm()
    {
        if (state != State.Idle) return;
        Status = "Waiting for the next frame...";
        state = State.Armed;
    }

    // ---- Render thread, from PassRecorder, Plugin and our effects.

    /// <summary>Start of Present (before our end-of-frame work and the game's Present).</summary>
    public static void PresentStart()
    {
        if (state == State.Recording) Stamp(Kind.PresentStart, "Present");
    }

    /// <summary>After the game's Present returned: one frame ends, the next begins.</summary>
    public static void PresentEnd()
    {
        var now = Stopwatch.GetTimestamp();
        if (lastPresent != 0) History[HistoryCount++ % HistoryLength] = (float)((now - lastPresent) * 1000.0 / Stopwatch.Frequency);
        lastPresent = now;
        try
        {
            switch (state)
            {
                case State.Recording:
                    events.Add(new Ev(Kind.PresentEnd, "", -1, now));
                    EndQuery(disjoint);
                    recordedFrame = HistoryCount - 1;
                    state = State.Reading;
                    waitedFrames = 0;
                    break;
                case State.Armed:
                    if (!Prepare()) { state = State.Idle; return; }
                    events.Clear();
                    hookTicks.Clear();
                    used = 0;
                    dx12 = null;
                    GpuTimes.Profile = true;
                    names = RenderInfo.BuildNameMap();
                    BeginQuery(disjoint);
                    state = State.Recording;
                    Stamp(Kind.Start, "start of frame");
                    break;
                case State.Reading:
                    TryFinish();
                    break;
            }
        }
        catch (Exception e)
        {
            state = State.Idle;
            Status = "Timing failed: " + e.Message;
            Plugin.Log.Error(e, "Frame timing");
        }
    }

    /// <summary>The game starts a pass, drawing into this target.</summary>
    public static void Pass(nint target)
    {
        if (state != State.Recording) return;
        Stamp(Kind.Pass, target != 0 && names.TryGetValue(target, out var n) ? n : "other target");
    }

    /// <summary>Our work at a switch or at Present begins here; <see cref="End"/> closes it.</summary>
    public static void Begin()
    {
        if (state == State.Recording) Stamp(Kind.Begin, "");
    }

    /// <summary>Inside Begin..End: the part of ours that just finished (from the last Begin or Child to here).</summary>
    public static void Child(string name)
    {
        if (state == State.Recording) Stamp(Kind.Child, name);
    }

    public static void End(string label)
    {
        if (state == State.Recording) Stamp(Kind.End, label);
    }

    /// <summary>A processor timer inside our code: <c>using var _ = FrameProfiler.Scope("...");</c> Free when not recording.</summary>
    public static CpuScope Scope(string name)
    {
        if (state != State.Recording) return default;
        events.Add(new Ev(Kind.CpuBegin, name, -1, Stopwatch.GetTimestamp()));
        return new CpuScope(true);
    }

    public readonly struct CpuScope : IDisposable
    {
        private readonly bool on;
        public CpuScope(bool on) => this.on = on;
        public void Dispose()
        {
            if (on && state == State.Recording) events.Add(new Ev(Kind.CpuEnd, "", -1, Stopwatch.GetTimestamp()));
        }
    }

    /// <summary>
    /// Processor timers in a row: each Step ends the one before (<see cref="StepsDone"/> ends the last). Simpler than scopes
    /// in code with early returns. <see cref="Scope"/>s inside a step must end before the next step.
    /// </summary>
    public static void Step(string name)
    {
        if (state != State.Recording) { stepOpen = false; return; }
        if (stepOpen) events.Add(new Ev(Kind.CpuEnd, "", -1, Stopwatch.GetTimestamp()));
        events.Add(new Ev(Kind.CpuBegin, name, -1, Stopwatch.GetTimestamp()));
        stepOpen = true;
    }

    public static void StepsDone()
    {
        if (stepOpen && state == State.Recording) events.Add(new Ev(Kind.CpuEnd, "", -1, Stopwatch.GetTimestamp()));
        stepOpen = false;
    }

    private static bool stepOpen;

    /// <summary>Processor time a hook spent in between the game's draws (only while recording).</summary>
    public static void AddHook(string name, long ticks)
    {
        if (state != State.Recording) return;
        hookTicks[name] = hookTicks.GetValueOrDefault(name) + ticks;
    }

    /// <summary>From GpuTimes: our DX12 steps of the timed frame, once the graphics card has them.</summary>
    public static void Dx12Steps(List<(string Step, double Ms)> steps) => dx12 = steps;

    // ---- Inside.

    private static void Stamp(Kind kind, string name)
    {
        var cpu = Stopwatch.GetTimestamp();
        var q = -1;
        if (used < MaxQueries)
        {
            q = used++;
            EndQuery(queries![q]);
        }
        events.Add(new Ev(kind, name, q, cpu));
    }

    private static void EndQuery(ID3D11Query* q)
    {
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try { ctx->End((ID3D11Asynchronous*)q); }
        finally { ctx->Release(); dev->Release(); }
    }

    private static void BeginQuery(ID3D11Query* q)
    {
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try { ctx->Begin((ID3D11Asynchronous*)q); }
        finally { ctx->Release(); dev->Release(); }
    }

    private static bool Prepare()
    {
        if (queries != null) return true;
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try
        {
            var made = new ID3D11Query*[MaxQueries];
            var d = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_TIMESTAMP };
            for (var i = 0; i < MaxQueries; i++)
            {
                ID3D11Query* q;
                if (dev->CreateQuery(&d, &q).FAILED) { for (var j = 0; j < i; j++) made[j]->Release(); Status = "Could not make timers."; return false; }
                made[i] = q;
            }
            var dd = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_TIMESTAMP_DISJOINT };
            ID3D11Query* dq;
            if (dev->CreateQuery(&dd, &dq).FAILED) { foreach (var q in made) q->Release(); Status = "Could not make timers."; return false; }
            disjoint = dq;
            queries = made;
            return true;
        }
        finally { ctx->Release(); dev->Release(); }
    }

    private static void TryFinish()
    {
        if (++waitedFrames > 120) { state = State.Idle; GpuTimes.Profile = false; Status = "The graphics card's timers never arrived."; return; }
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try
        {
            D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj;
            if (ctx->GetData((ID3D11Asynchronous*)disjoint, &dj, (uint)sizeof(D3D11_QUERY_DATA_TIMESTAMP_DISJOINT), (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH).Value != 0) return;
            var gpu = new ulong[used];
            for (var i = 0; i < used; i++)
            {
                ulong t;
                if (ctx->GetData((ID3D11Asynchronous*)queries![i], &t, 8, (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH).Value != 0) return;
                gpu[i] = t;
            }
            if (dx12 == null && waitedFrames < 30) return;               // our steps come a few frames later
            GpuTimes.Profile = false;
            state = State.Idle;
            if (dj.Disjoint) { Status = "The graphics card changed its clock during that frame; take another."; return; }
            var report = Build(gpu, dj.Frequency / 1000.0, dx12);
            report.HistoryIndex = (int)(recordedFrame % HistoryLength);
            report.AverageMs = AverageFrameMs();
            report.Text = Write(report);
            Last = report;
            Status = FormattableString.Invariant($"Taken {report.Taken:HH:mm:ss}; frames lately {report.AverageMs:F1} ms ({1000 / Math.Max(report.AverageMs, 0.01):F0} fps).");
            var folder = Folder;
            if (folder != null)
                Task.Run(() =>
                {
                    try
                    {
                        Directory.CreateDirectory(folder);
                        var path = Path.Combine(folder, $"frame-timing-{report.Taken:yyyyMMdd-HHmmss}.txt");
                        File.WriteAllText(path, report.Text);
                        report.File = path;
                        Plugin.Log.Information($"Frame timing written: {path}");
                    }
                    catch (Exception e) { Plugin.Log.Warning("Frame timing file: " + e.Message); }
                });
        }
        finally { ctx->Release(); dev->Release(); }
    }

    private static Report Build(ulong[] gpu, double ticksPerMs, List<(string Step, double Ms)>? steps)
    {
        var r = new Report { Taken = DateTime.Now };
        var cpuPerMs = Stopwatch.Frequency / 1000.0;
        var g0 = gpu.Length > 0 ? gpu[0] : 0;
        var c0 = events[0].Cpu;
        double G(Ev e) => e.Query < 0 ? double.NaN : (gpu[e.Query] - (double)g0) / ticksPerMs;
        double C(Ev e) => (e.Cpu - c0) / cpuPerMs;

        // Level 0: the stretches between the top-level stamps.
        var top = events.Select((e, i) => (e, i)).Where(x => x.e.Kind is Kind.Start or Kind.Pass or Kind.Begin or Kind.End or Kind.PresentStart or Kind.PresentEnd).ToList();
        var labels = new string[top.Count];
        var ours = new bool[top.Count];
        var pass = "start of frame";
        for (var k = 0; k < top.Count; k++)
        {
            var e = top[k].e;
            switch (e.Kind)
            {
                case Kind.Start: labels[k] = "game: start of frame"; break;
                case Kind.Pass: pass = e.Name; labels[k] = "game: " + pass; break;
                case Kind.Begin:
                    var end = top.FindIndex(k + 1, x => x.e.Kind == Kind.End);
                    var named = end >= 0 && top[end].e.Name.Length > 0;
                    labels[k] = named ? "ours: " + top[end].e.Name : "game: " + pass;
                    ours[k] = named;
                    break;
                case Kind.End: labels[k] = "game: " + pass; break;
                case Kind.PresentStart: labels[k] = "game: Present"; break;
                default: labels[k] = "waiting in Present"; break;
            }
        }
        void Level0(int track, Func<Ev, double> at)
        {
            Segment? open = null;
            for (var k = 0; k + 1 < top.Count; k++)
            {
                double a = at(top[k].e), b = at(top[k + 1].e);
                if (double.IsNaN(a) || double.IsNaN(b)) continue;
                if (open is { } o && o.Name == labels[k]) { open = o with { Ms = b - o.Start }; continue; }
                if (open is { } done) r.Segments.Add(done);
                open = new Segment(track, 0, labels[k], a, Math.Max(b - a, 0), ours[k]);
            }
            if (open is { } last) r.Segments.Add(last);
        }
        Level0(0, G);
        Level0(1, C);

        // Level 1: our parts inside each Begin..End; deeper: the processor timers inside them.
        var inside = false;
        var stack = new Stack<(string Name, double Start)>();
        Ev? from = null;
        foreach (var e in events)
        {
            switch (e.Kind)
            {
                case Kind.Begin: inside = true; from = e; break;
                case Kind.End: inside = false; from = null; break;
                case Kind.Child when from is { } f:
                    foreach (var (track, at) in new (int, Func<Ev, double>)[] { (0, G), (1, C) })
                    {
                        double a = at(f), b = at(e);
                        if (!double.IsNaN(a) && !double.IsNaN(b)) r.Segments.Add(new Segment(track, 1, e.Name, a, Math.Max(b - a, 0), true));
                    }
                    from = e;
                    break;
                case Kind.CpuBegin:
                    stack.Push((e.Name, C(e)));
                    break;
                case Kind.CpuEnd when stack.Count > 0:
                    var (name, start) = stack.Pop();
                    r.Segments.Add(new Segment(1, (inside ? 1 : 0) + stack.Count + 1, name, start, Math.Max(C(e) - start, 0), true));
                    break;
            }
        }

        // The processor's wait in the game's Present.
        var pe = events.FindLastIndex(e => e.Kind == Kind.PresentEnd);
        var lastEnd = events.FindLastIndex(e => e.Kind is Kind.End or Kind.PresentStart);
        if (pe > 0 && lastEnd >= 0)
        {
            var start = C(events[lastEnd]);
            r.PresentWaitMs = C(events[pe]) - start;
            r.Segments.RemoveAll(s => s.Track == 1 && s.Depth == 0 && s.Start >= start - 0.0001 && !s.Ours);
            r.Segments.Add(new Segment(1, 0, "waiting in Present (for the graphics card or the screen)", start, r.PresentWaitMs, false));
        }

        // Our DX12 steps, at the end of our light part (the game's queue waits for them, then puts our picture in).
        var light = r.Segments.Where(s => s.Track == 0 && s.Depth == 1 && s.Name.Contains("light")).OrderByDescending(s => s.Ms).FirstOrDefault();
        if (light.Name == null) light = r.Segments.Where(s => s.Track == 0 && s.Name.Contains("light")).OrderByDescending(s => s.Ms).FirstOrDefault();
        if (steps != null && light.Name != null)
        {
            var total = steps.Sum(s => s.Ms);
            var at = Math.Max(light.Start, light.Start + light.Ms - total);
            foreach (var (step, ms) in steps) { r.Segments.Add(new Segment(0, light.Depth + 1, "DX12: " + step, at, ms, true)); at += ms; }
        }

        var gpuTop = r.Segments.Where(s => s.Track == 0 && s.Depth == 0).ToList();
        var cpuTop = r.Segments.Where(s => s.Track == 1 && s.Depth == 0).ToList();
        r.GpuMs = gpuTop.Count == 0 ? 0 : gpuTop.Max(s => s.Start + s.Ms);
        r.FrameMs = cpuTop.Count == 0 ? 0 : cpuTop.Max(s => s.Start + s.Ms);
        r.GpuOursMs = gpuTop.Where(s => s.Ours).Sum(s => s.Ms);
        r.CpuOursMs = cpuTop.Where(s => s.Ours).Sum(s => s.Ms);
        r.HooksMs = hookTicks.Values.Sum() / cpuPerMs;
        r.GpuTotals = Totals(r.Segments.Where(s => s.Track == 0 && (s.Depth == 0 && !s.Ours || s.Depth > 0 && !HasChildren(r, s))));
        r.CpuTotals = Totals(r.Segments.Where(s => s.Track == 1 && (s.Depth == 0 && !s.Ours || s.Depth > 0)));
        foreach (var (name, ticks) in hookTicks) r.CpuTotals.Add(($"ours, inside the game's draws: {name}", ticks / cpuPerMs, true));
        r.CpuTotals.Sort((a, b) => b.Ms.CompareTo(a.Ms));
        r.Text = Write(r);
        return r;
    }

    private static bool HasChildren(Report r, Segment s) =>
        r.Segments.Any(c => c.Track == s.Track && c.Depth == s.Depth + 1 && c.Start >= s.Start - 0.0001 && c.Start < s.Start + s.Ms);

    private static List<(string Name, double Ms, bool Ours)> Totals(IEnumerable<Segment> segs) =>
        segs.GroupBy(s => s.Name).Select(g => (g.Key, g.Sum(s => s.Ms), g.First().Ours)).OrderByDescending(t => t.Item2).ToList();

    private static string Write(Report r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"FFXIV Shader frame timing, {r.Taken:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(FormattableString.Invariant($"Frame (processor, Present to Present): {r.FrameMs:F2} ms = {1000 / Math.Max(r.FrameMs, 0.01):F0} fps"));
        sb.AppendLine(FormattableString.Invariant($"Graphics card, start of frame to Present: {r.GpuMs:F2} ms; of it ours {r.GpuOursMs:F2} ms (DX11 effects + the wait for our ray tracing)"));
        sb.AppendLine(FormattableString.Invariant($"Processor: our code at the switches {r.CpuOursMs:F2} ms, our hooks inside the game's draws {r.HooksMs:F2} ms, waiting in Present {r.PresentWaitMs:F2} ms"));
        sb.AppendLine(FormattableString.Invariant($"Frames lately (average of 60): {r.AverageMs:F2} ms = {1000 / Math.Max(r.AverageMs, 0.01):F0} fps. The brake: {(GraphicsCardIsTheBrake(r) ? "the graphics card" : "the processor")}."));
        sb.AppendLine();
        sb.AppendLine("=== Graphics card, biggest first (ms; ours by their parts) ===");
        foreach (var (n, ms, _) in r.GpuTotals) if (ms >= 0.01) sb.AppendLine(FormattableString.Invariant($"{ms,8:F3}  {n}"));
        sb.AppendLine();
        sb.AppendLine("=== Processor (render thread), biggest first (ms; ours by their parts and timers, which overlap) ===");
        foreach (var (n, ms, _) in r.CpuTotals) if (ms >= 0.01) sb.AppendLine(FormattableString.Invariant($"{ms,8:F3}  {n}"));
        sb.AppendLine();
        string[] tracks = { "graphics card", "processor" };
        for (var t = 0; t < 2; t++)
        {
            sb.AppendLine($"=== Timeline: {tracks[t]} (start ms, length ms, indented by level) ===");
            foreach (var s in r.Segments.Where(s => s.Track == t).OrderBy(s => s.Start).ThenBy(s => s.Depth))
                sb.AppendLine(FormattableString.Invariant($"{s.Start,9:F3} {s.Ms,8:F3}  {new string(' ', s.Depth * 2)}{s.Name}"));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public static void Dispose()
    {
        state = State.Idle;
        if (queries != null) foreach (var q in queries) q->Release();
        queries = null;
        if (disjoint != null) { disjoint->Release(); disjoint = null; }
    }
}
