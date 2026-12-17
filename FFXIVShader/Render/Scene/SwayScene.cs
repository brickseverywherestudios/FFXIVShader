using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.Versioning;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_STATES;
using static TerraFX.Interop.Windows.Windows;

namespace FFXIVShader.Render;

/// <summary>
/// Trees, bushes and flags of our copy of the world that sway like the game's (docs/findings.md, "How the game sways leaves
/// and flags"). Our copy shares one still shape per model; the swaying objects nearest the camera each get a shape of their
/// own, moved every frame by Shaders/Sway.hlsl with the game's own formula, wind and per-object timer (<see cref="GameWind"/>),
/// then refitted. Further away the sway is too small to see, and they stay still.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class SwayScene : IDisposable
{
    /// <summary>How far from the camera objects sway, metres; how many at most, and how many corners in all.</summary>
    private const float Reach = 60;
    private const int MaxObjects = 96, MaxVertices = 700_000, MaxPerObject = 120_000, NewPerFrame = 6;

    private sealed class Slot
    {
        public int Instance, Vertex = -1, Vertices;
        public nint Blas, Scratch;
        public D3D12_RAYTRACING_GEOMETRY_DESC[] Geometry = Array.Empty<D3D12_RAYTRACING_GEOMETRY_DESC>();
        public bool Built;
        public Vector4 Back0, Back1, Back2;
        public float Phase;
    }

    /// <summary>The game's sway, from its draws. Null: nothing sways.</summary>
    public GameWind? Wind { get; set; }
    /// <summary>Test switch ("core sway 0").</summary>
    public volatile bool Enabled = true;
    public string Status { get; private set; } = "";
    public int Shown { get; private set; }

    private Dx12Bridge? bridge;
    private bool broken;
    private ID3D12RootSignature* rootSignature;
    private ID3D12PipelineState* pipeline;
    private ID3D12Resource* outBuf;
    private bool outReadable;
    private WorldAccel? world;
    private int[] candidates = Array.Empty<int>();
    private readonly Dictionary<int, Slot> slots = new();
    private readonly List<(int Start, int Count)> used = new();       // ranges of outBuf, sorted
    private readonly List<(nint Resource, ulong Fence)> retired = new();
    private readonly long start = Stopwatch.GetTimestamp();

    public void Init(Dx12Bridge b) => bridge = b;

    /// <summary>
    /// Render thread, inside the frame's command list: move the nearest swaying objects and refit their shapes. Writes which
    /// world instances now use which shape; returns how many.
    /// </summary>
    public int Record(ID3D12GraphicsCommandList4* list, WorldAccel w, Span<(int Instance, ulong Blas)> into)
    {
        Shown = 0;
        var wind = Wind;
        if (broken || bridge == null || wind == null) { if (!broken) Status = "Swaying: not ready."; return 0; }
        try { return RecordAll(list, w, wind, into); }
        catch (Exception e)
        {
            broken = true;
            Status = "Swaying stopped: " + e.Message;
            Plugin.Log.Error(e, "Sway");
            return 0;
        }
    }

    private int RecordAll(ID3D12GraphicsCommandList4* list, WorldAccel w, GameWind wind, Span<(int Instance, ulong Blas)> into)
    {
        for (var i = retired.Count - 1; i >= 0; i--)
            if (bridge!.IsDone(retired[i].Fence)) { ((ID3D12Resource*)retired[i].Resource)->Release(); retired.RemoveAt(i); }
        if (w != world) Adopt(w);
        wind.Collect = Enabled;
        if (!Enabled || candidates.Length == 0 || !CameraPosition(out var eye))
        {
            FreeAll();
            Status = !Enabled ? "Swaying off." : candidates.Length == 0 ? "Nothing in this zone sways." : "Swaying: no camera.";
            return 0;
        }
        if (outBuf == null) Create();

        // Who sways: the nearest, keeping those that already do a little longer.
        var near = new List<(float Distance, int Instance)>();
        foreach (var i in candidates)
        {
            var d = Vector3.Distance(w.InstanceWorld[i].Translation, eye);
            if (d < Reach || (slots.ContainsKey(i) && d < Reach * 1.15f)) near.Add((d, i));
        }
        near.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        var wanted = new HashSet<int>();
        var corners = 0;
        foreach (var (_, i) in near)
        {
            var n = (int)w.Models[w.InstanceModel[i]].VertexCount;
            if (wanted.Count >= Math.Min(MaxObjects, into.Length) || corners + n > MaxVertices) break;
            wanted.Add(i);
            corners += n;
        }
        foreach (var gone in new List<int>(slots.Keys))
            if (!wanted.Contains(gone)) Free(gone);
        var fresh = 0;
        foreach (var i in wanted)
            if (!slots.ContainsKey(i) && fresh < NewPerFrame && Place(w, i)) fresh++;
        if (slots.Count == 0) { Status = "Nothing near sways."; return 0; }

        // Move them.
        if (outReadable) Transition(list, outBuf, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        list->SetComputeRootSignature(rootSignature);
        list->SetPipelineState(pipeline);
        list->SetComputeRootShaderResourceView(1, w.PoolAddresses[2]);
        list->SetComputeRootShaderResourceView(2, w.PoolAddresses[1]);
        list->SetComputeRootUnorderedAccessView(3, outBuf->GetGPUVirtualAddress());
        var now = Stopwatch.GetTimestamp();
        var seconds = (now - start) / (double)Stopwatch.Frequency;
        var c = stackalloc float[24];
        var known = 0;
        foreach (var s in slots.Values)
        {
            var model = w.Models[w.InstanceModel[s.Instance]];
            float strength = 1, noise = 0;
            double timer;
            if (wind.TryGetSwing(w.InstanceWorld[s.Instance].Translation, out var swing))
            {
                strength = swing.Strength;
                noise = swing.Noise;
                timer = swing.Timer + (now - swing.Seen) / (double)Stopwatch.Frequency * wind.TimerRate;
                known++;
            }
            else timer = seconds * wind.TimerRate + s.Phase;
            var push = wind.Wind * strength * wind.Strengths.X;
            var lift = wind.Up * noise * 0.05f * strength * wind.Strengths.Y;
            var u = (uint*)c;
            u[0] = model.VertexBase; u[1] = (uint)s.Vertices; u[2] = (uint)s.Vertex; u[3] = 0;
            *(Vector4*)(c + 4) = s.Back0; *(Vector4*)(c + 8) = s.Back1; *(Vector4*)(c + 12) = s.Back2;
            *(Vector4*)(c + 16) = new Vector4(push, (float)(timer % (2 * Math.PI)));
            *(Vector4*)(c + 20) = new Vector4(lift, 0);
            list->SetComputeRoot32BitConstants(0, 24, c, 0);
            list->Dispatch((uint)(s.Vertices + 63) / 64, 1, 1);
        }
        Transition(list, outBuf, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        outReadable = true;

        // Refit their shapes, side by side: each has its own scratch.
        var count = 0;
        foreach (var s in slots.Values)
        {
            fixed (D3D12_RAYTRACING_GEOMETRY_DESC* geometry = s.Geometry)
            {
                var build = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
                {
                    DestAccelerationStructureData = ((ID3D12Resource*)s.Blas)->GetGPUVirtualAddress(),
                    Inputs = Inputs(geometry, s.Geometry.Length),
                    ScratchAccelerationStructureData = ((ID3D12Resource*)s.Scratch)->GetGPUVirtualAddress(),
                };
                if (s.Built)
                {
                    build.Inputs.Flags |= D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PERFORM_UPDATE;
                    build.SourceAccelerationStructureData = build.DestAccelerationStructureData;
                }
                list->BuildRaytracingAccelerationStructure(&build, 0, null);
            }
            s.Built = true;
            into[count++] = (s.Instance, ((ID3D12Resource*)s.Blas)->GetGPUVirtualAddress());
        }
        var all = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE.D3D12_RESOURCE_BARRIER_TYPE_UAV };
        list->ResourceBarrier(1, &all);
        GpuTimes.Mark(list, "swaying");
        Shown = count;
        Status = $"{count} swaying near ({UsedCorners():N0} corners), {known} with the game's timing; timers {wind.TimerRate:F2} per second.";
        return count;
    }

    /// <summary>A new world: everything of the old one goes.</summary>
    private void Adopt(WorldAccel w)
    {
        FreeAll();
        world = w;
        var list = new List<int>();
        for (var i = 0; i < w.InstanceModel.Length; i++)
        {
            var m = w.Models[w.InstanceModel[i]];
            if (m.Sways && m.VertexCount <= MaxPerObject) list.Add(i);
        }
        candidates = list.ToArray();
        Plugin.Log.Information($"Sway: {candidates.Length} objects of this zone sway in the wind.");
    }

    private bool Place(WorldAccel w, int instance)
    {
        var model = w.Models[w.InstanceModel[instance]];
        var at = Take((int)model.VertexCount);
        if (at < 0) return false;
        var m = w.InstanceWorld[instance];
        m.Translation = Vector3.Zero;
        if (!Matrix4x4.Invert(m, out var back)) { Release(at); return false; }
        var s = new Slot
        {
            Instance = instance, Vertex = at, Vertices = (int)model.VertexCount,
            // Model = world * back (row vectors): component i of the model's own direction = sum over j of world_j * back[j][i].
            Back0 = new Vector4(back.M11, back.M21, back.M31, 0),
            Back1 = new Vector4(back.M12, back.M22, back.M32, 0),
            Back2 = new Vector4(back.M13, back.M23, back.M33, 0),
            Phase = (instance * 0.618034f % 1) * 6.2831853f,
            Geometry = (D3D12_RAYTRACING_GEOMETRY_DESC[])model.Geometry.Clone(),
        };
        for (var g = 0; g < s.Geometry.Length; g++)
            s.Geometry[g].Triangles.VertexBuffer.StartAddress = outBuf->GetGPUVirtualAddress() + (ulong)at * 12;
        fixed (D3D12_RAYTRACING_GEOMETRY_DESC* geometry = s.Geometry)
        {
            var inputs = Inputs(geometry, s.Geometry.Length);
            D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info;
            bridge!.Device->GetRaytracingAccelerationStructurePrebuildInfo(&inputs, &info);
            s.Blas = (nint)bridge.CreateBuffer(info.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_DEFAULT,
                D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE);
            s.Scratch = (nint)bridge.CreateBuffer(Math.Max(Math.Max(info.ScratchDataSizeInBytes, info.UpdateScratchDataSizeInBytes), 256),
                D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        }
        slots[instance] = s;
        return true;
    }

    private void Free(int instance)
    {
        if (!slots.Remove(instance, out var s)) return;
        Release(s.Vertex);
        Retire(s.Blas);
        Retire(s.Scratch);
    }

    private void FreeAll()
    {
        foreach (var i in new List<int>(slots.Keys)) Free(i);
    }

    /// <summary>First free range of outBuf with room for this many corners; -1 if none.</summary>
    private int Take(int count)
    {
        var at = 0;
        for (var i = 0; i <= used.Count; i++)
        {
            var end = i < used.Count ? used[i].Start : MaxVertices;
            if (end - at >= count) { used.Insert(i, (at, count)); return at; }
            if (i < used.Count) at = used[i].Start + used[i].Count;
        }
        return -1;
    }

    private void Release(int at)
    {
        for (var i = 0; i < used.Count; i++)
            if (used[i].Start == at) { used.RemoveAt(i); return; }
    }

    private int UsedCorners()
    {
        var n = 0;
        foreach (var u in used) n += u.Count;
        return n;
    }

    /// <summary>Release once the frame being recorded is through (its "done" signal is the next value).</summary>
    private void Retire(nint resource) => retired.Add((resource, bridge!.LatestValue + 1));

    private static bool CameraPosition(out Vector3 at)
    {
        at = default;
        var cam = RenderInfo.GetRenderCamera();
        if (cam == null) return false;
        var view = *(Matrix4x4*)&cam->ViewMatrix;
        view.M14 = view.M24 = view.M34 = 0; view.M44 = 1;
        if (!Matrix4x4.Invert(view, out var inverse)) return false;
        at = inverse.Translation;
        return float.IsFinite(at.X + at.Y + at.Z);
    }

    private void Create()
    {
        var b = bridge!;
        var bytes = RtScene.LoadShader("Sway.cso");
        fixed (byte* p = bytes)
        {
            ID3D12RootSignature* rs;
            Check(b.Device->CreateRootSignature(0, p, (nuint)bytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rs), "root signature (sway)");
            rootSignature = rs;
            var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = rs, CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = p, BytecodeLength = (nuint)bytes.Length } };
            ID3D12PipelineState* pso;
            Check(b.Device->CreateComputePipelineState(&desc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "pipeline (sway)");
            pipeline = pso;
        }
        outBuf = b.CreateBuffer((ulong)MaxVertices * 12, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_DEFAULT,
            D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        outReadable = false;
    }

    private static D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS Inputs(D3D12_RAYTRACING_GEOMETRY_DESC* geometry, int count)
    {
        var inputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE.D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL,
            Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE | D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_ALLOW_UPDATE,
            NumDescs = (uint)count,
            DescsLayout = D3D12_ELEMENTS_LAYOUT.D3D12_ELEMENTS_LAYOUT_ARRAY,
        };
        inputs.pGeometryDescs = geometry;
        return inputs;
    }

    private static void Transition(ID3D12GraphicsCommandList4* list, ID3D12Resource* r, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to)
    {
        var b = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE.D3D12_RESOURCE_BARRIER_TYPE_TRANSITION };
        b.Transition.pResource = r;
        b.Transition.Subresource = 0xFFFFFFFF;
        b.Transition.StateBefore = from;
        b.Transition.StateAfter = to;
        list->ResourceBarrier(1, &b);
    }

    private static void Check(TerraFX.Interop.Windows.HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    /// <summary>The caller has made sure the graphics card is idle.</summary>
    public void Dispose()
    {
        foreach (var s in slots.Values) { ((ID3D12Resource*)s.Blas)->Release(); ((ID3D12Resource*)s.Scratch)->Release(); }
        slots.Clear();
        foreach (var (r, _) in retired) ((ID3D12Resource*)r)->Release();
        retired.Clear();
        D3DUtil.Release(ref outBuf);
        if (pipeline != null) { pipeline->Release(); pipeline = null; }
        if (rootSignature != null) { rootSignature->Release(); rootSignature = null; }
    }
}
