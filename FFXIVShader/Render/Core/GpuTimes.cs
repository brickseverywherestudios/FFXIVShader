using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.Windows.Windows;

namespace FFXIVShader.Render;

/// <summary>
/// How long each step of our frame takes on the graphics card. <see cref="Mark"/> ends a step in the command list; the
/// numbers arrive a few frames later (averaged). Shown in the window and the log.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public static unsafe class GpuTimes
{
    private const int Slots = 3, Most = 24;
    private static ID3D12QueryHeap* heap;
    private static ID3D12Resource* readback;
    private static ulong* mapped;
    private static double ticksPerMs = 1;
    private static int slot = -1, count;
    private static readonly List<string>[] names = { new(), new(), new() };
    private static readonly Dictionary<string, double> average = new();
    private static List<string> order = new();
    /// <summary>Hand the steps of the frame <see cref="FrameProfiler"/> is timing to it, exactly (not averaged).</summary>
    public static bool Profile;
    private static int taggedSlot = -1;

    public static void Init(Dx12Bridge b, ulong ticksPerSecond)
    {
        if (heap != null || ticksPerSecond == 0) return;
        var d = new D3D12_QUERY_HEAP_DESC { Type = D3D12_QUERY_HEAP_TYPE.D3D12_QUERY_HEAP_TYPE_TIMESTAMP, Count = Slots * Most };
        ID3D12QueryHeap* h;
        if (b.Device->CreateQueryHeap(&d, __uuidof<ID3D12QueryHeap>(), (void**)&h).FAILED) return;
        readback = b.CreateBuffer(Slots * Most * 8, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COPY_DEST);
        void* m;
        if (readback->Map(0, null, &m).FAILED) { D3DUtil.Release(ref readback); h->Release(); return; }
        mapped = (ulong*)m;
        ticksPerMs = ticksPerSecond / 1000.0;
        heap = h;
    }

    /// <param name="frameSlot">A slot the graphics card is done with (Dx12Bridge.CurrentSlot).</param>
    public static void Begin(ID3D12GraphicsCommandList4* list, int frameSlot)
    {
        if (heap == null || frameSlot >= Slots) { slot = -1; return; }
        slot = frameSlot;
        var old = names[slot];
        var exact = slot == taggedSlot ? new List<(string, double)>() : null;
        for (var i = 1; i < old.Count; i++)
        {
            var ms = (mapped[slot * Most + i] - (double)mapped[slot * Most + i - 1]) / ticksPerMs;
            if (ms < 0 || ms > 1000) continue;
            average[old[i]] = average.TryGetValue(old[i], out var was) ? was + (ms - was) * 0.05 : ms;
            exact?.Add((old[i], ms));
        }
        if (exact != null) { FrameProfiler.Dx12Steps(exact); taggedSlot = -1; }
        if (Profile && FrameProfiler.Recording && taggedSlot < 0) taggedSlot = slot;
        if (old.Count > 0) order = old.Skip(1).ToList();
        names[slot] = new List<string>();
        count = 0;
        Mark(list, "");
    }

    public static void Mark(ID3D12GraphicsCommandList4* list, string step)
    {
        if (slot < 0 || count >= Most) return;
        list->EndQuery(heap, D3D12_QUERY_TYPE.D3D12_QUERY_TYPE_TIMESTAMP, (uint)(slot * Most + count++));
        names[slot].Add(step);
    }

    public static void End(ID3D12GraphicsCommandList4* list)
    {
        if (slot < 0 || count == 0) return;
        list->ResolveQueryData(heap, D3D12_QUERY_TYPE.D3D12_QUERY_TYPE_TIMESTAMP, (uint)(slot * Most), (uint)count, readback, (ulong)(slot * Most * 8));
        slot = -1;
    }

    public static string Text => order.Count == 0 ? "" : "GPU ms: " + string.Join(", ", order.Select(n => FormattableString.Invariant($"{n} {average.GetValueOrDefault(n):F2}"))) + ".";

    public static void Dispose()
    {
        slot = -1;
        mapped = null;
        D3DUtil.Release(ref readback);
        D3DUtil.Release(ref heap);
        foreach (var n in names) n.Clear();
    }
}
