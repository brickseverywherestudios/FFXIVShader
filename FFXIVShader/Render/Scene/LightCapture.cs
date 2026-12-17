using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TerraFX.Interop.DirectX;
using RenderLight = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Light;
using SceneLight = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Light;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace FFXIVShader.Render;

/// <summary>
/// The game's lamps (lanterns, torches, windows...): where they are, their colour, range and shape, exactly as the game's
/// own lamp shaders get them (docs/findings.md, "Lamps"). Twice a second the game thread collects them from the live scene
/// and sorts them into a grid around the camera: each 4 m cell lists the lamps that reach it, strongest first. Their
/// brightness is read again every frame (torches flicker). Core.hlsl picks lamps from the grid.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class LightCapture : IDisposable
{
    public const int MaxLamps = 1024, PerCell = 24;
    public const int CellsX = 48, CellsY = 16, CellsZ = 48;
    public const float Cell = 4;
    private const int MaxList = 1 << 19, Slots = 3;
    /// <summary>Lamps weaker than this in a cell are left out (sunlight is 2.4 in the same numbers).</summary>
    private const float Faint = 0.0015f;

    /// <summary>GPU layout (96 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Lamp
    {
        public Vector3 Position; public float Range;
        public Vector3 Colour; public float CosOuter;         // cosines of the spot's cone; -2 = shines all round
        public Vector3 Direction; public float CosInner;
        public float ShadowFrom; public Vector3 Right;        // metres around the lamp that cast no shadow (its own housing)
        public Vector2 Half; public float Power, Pad1;         // a window (CosOuter = -3): half its width and height, along Right and up
        public Vector4 Pad2;
    }

    /// <summary>One collected state, replaced as a whole.</summary>
    private sealed class Snapshot
    {
        public Lamp[] Lamps = Array.Empty<Lamp>();
        public nint[] Objects = Array.Empty<nint>();          // the game's light behind each; only read through Windows
        public uint[] Cells = Array.Empty<uint>();            // per cell: first entry in List << 8 | how many
        public uint[] List = Array.Empty<uint>();
        public Vector3 Corner;                                // world position of the grid's low corner
        public int Number;
    }

    private volatile Snapshot? latest;
    private DateTime next = DateTime.MinValue;
    private int number;

    /// <summary>Lamps in the zone, and how many of them are in the grid.</summary>
    public int Found { get; private set; }
    public int Used => latest?.Lamps.Length ?? 0;

    // ClientStructs keeps Light.ColorIntensity private: read it at its declared offset (follows ClientStructs updates).
    private static readonly int ColorIntensityOffset =
        typeof(RenderLight).GetField("ColorIntensity", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            ?.GetCustomAttributes(typeof(FieldOffsetAttribute), false) is [FieldOffsetAttribute a, ..] ? a.Value : -1;

    // ---------------------------------------------------------------- collecting (game thread)

    public void OnFrameworkUpdate(bool wanted)
    {
        if (!wanted || ColorIntensityOffset < 0 || DateTime.UtcNow < next) return;
        next = DateTime.UtcNow.AddSeconds(0.5);
        try
        {
            var world = World.Instance();
            var cam = RenderInfo.GetRenderCamera();
            if (world == null || cam == null) return;
            var v = (Matrix4x4)cam->ViewMatrix;
            v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
            if (!Matrix4x4.Invert(v, out var inv)) return;
            var found = new List<(Lamp Lamp, nint Object)>();
            Visit((SceneObject*)world, 0, found, new HashSet<nint>());
            Found = found.Count;
            latest = Sort(found, inv.Translation);
        }
        catch (Exception e) { Plugin.Log.Debug("Lamps: " + e.Message); }
    }

    private static void Visit(SceneObject* o, int depth, List<(Lamp, nint)> found, HashSet<nint> visited)
    {
        if (o == null || depth > 64 || !visited.Add((nint)o)) return;
        if (o->GetObjectType() == ObjectType.Light && ((DrawObject*)o)->IsVisible)
        {
            var light = ((SceneLight*)o)->RenderLight;
            if (light != null && light->LightShape != LightShape.WorldLight && light->Range > 0.05f)
            {
                var colour = Colour(*(Vector4*)((byte*)light + ColorIntensityOffset));
                if (colour.X + colour.Y + colour.Z > 1e-3f)
                {
                    var lamp = new Lamp { Position = (Vector3)o->Position, Range = light->Range, Colour = colour, CosOuter = -2, CosInner = -1, Direction = Vector3.UnitY, ShadowFrom = 0.35f,
                        // Light fades with distance to this power: each falloff type has its own lamp shader.
                        Power = light->FalloffType switch { LightFalloffType.Linear => 1, LightFalloffType.Quadratic => 2, _ => 3 } };
                    if (light->LightShape == LightShape.FlatLight)
                    {
                        var turn = (Quaternion)o->Rotation;
                        lamp.Direction = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, turn));
                        lamp.Right = Vector3.Normalize(Vector3.Transform(Vector3.UnitX, turn));
                        lamp.Half = new Vector2(MathF.Abs(o->Scale.X), MathF.Abs(o->Scale.Y)) * 0.5f + new Vector2(0.3f);   // measured on one window
                        lamp.CosOuter = -3;
                    }
                    if ((int)light->LightShape == 5)            // a glowing tube, along its own X, as long as its scale
                    {
                        lamp.Direction = Vector3.Normalize(Vector3.Transform(Vector3.UnitX, (Quaternion)o->Rotation));
                        lamp.Half = new Vector2(MathF.Abs(o->Scale.X) * 0.5f, 0);
                        lamp.CosOuter = -4;
                    }
                    if (light->LightShape == LightShape.SpotLight)
                    {
                        lamp.Direction = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, (Quaternion)o->Rotation));
                        var inner = light->SpotLightAngleDegrees * 0.5f;
                        var outer = inner + Math.Max(light->AngularFalloffDegrees, 0.5f) * 0.5f;
                        lamp.CosInner = MathF.Cos(Math.Min(inner, 89) * MathF.PI / 180);
                        lamp.CosOuter = MathF.Cos(Math.Min(outer, 90) * MathF.PI / 180);
                    }
                    found.Add((lamp, (nint)light));
                }
            }
        }
        var first = o->ChildObject;
        var ch = first;
        for (var guard = 0; ch != null && guard < 100000; guard++)
        {
            Visit(ch, depth + 1, found, visited);
            ch = ch->NextSiblingObject;
            if (ch == first) break;
        }
    }

    /// <summary>Every light object of the zone in one line each (LampDump). Render thread; diagnostics only.</summary>
    public static List<string> Describe()
    {
        var lines = new List<string>();
        var visited = new HashSet<nint>();
        void Go(SceneObject* o, int depth)
        {
            if (o == null || depth > 64 || !visited.Add((nint)o)) return;
            if (o->GetObjectType() == ObjectType.Light)
            {
                var l = ((SceneLight*)o)->RenderLight;
                if (l != null)
                {
                    var c = *(Vector4*)((byte*)l + ColorIntensityOffset);
                    Vector3 p = o->Position, s = o->Scale;
                    var q = (Quaternion)o->Rotation;
                    lines.Add(FormattableString.Invariant($"obj pos {p.X:0.000} {p.Y:0.000} {p.Z:0.000} rot {q.X:0.000} {q.Y:0.000} {q.Z:0.000} {q.W:0.000} scale {s.X:0.00} {s.Y:0.00} {s.Z:0.00} colour {c.X:0.000} {c.Y:0.000} {c.Z:0.000} {c.W:0.000} spot {l->SpotLightAngleDegrees:0.0} {l->AngularFalloffDegrees:0.0} range {l->Range:0.00} skew {l->FlatLightSkewAngleDegrees.X:0.0} {l->FlatLightSkewAngleDegrees.Y:0.0} near {l->ShadowPlaneNear:0.00} shape {l->LightShape} falloff {l->FalloffType} flags {l->LightFlags} visible {((DrawObject*)o)->IsVisible}"));
                }
            }
            var first = o->ChildObject;
            var ch = first;
            for (var guard = 0; ch != null && guard < 100000; guard++) { Go(ch, depth + 1); ch = ch->NextSiblingObject; if (ch == first) break; }
        }
        var world = World.Instance();
        if (world != null) Go((SceneObject*)world, 0);
        return lines;
    }

    private static Vector3 Colour(Vector4 c) => new Vector3(c.X, c.Y, c.Z) * c.W;

    /// <summary>Where a lamp is, seen from p: for a tube its nearest point.</summary>
    private static Vector3 Near(in Lamp l, Vector3 p) =>
        l.CosOuter < -3.5f ? l.Position + l.Direction * Math.Clamp(Vector3.Dot(p - l.Position, l.Direction), -l.Half.X, l.Half.X) : l.Position;

    /// <summary>Furthest its light gets from its middle.</summary>
    private static float Reach(in Lamp l) => l.CosOuter < -2.5f ? l.Range + l.Half.Length() : l.Range;

    private const float CellRadius = Cell * 0.8661f;
    private bool fullSaid;

    private Snapshot Sort(List<(Lamp Lamp, nint Object)> found, Vector3 camera)
    {
        var size = new Vector3(CellsX, CellsY, CellsZ) * Cell;
        var corner = camera - size * 0.5f;
        corner = new Vector3(MathF.Floor(corner.X / Cell), MathF.Floor(corner.Y / Cell), MathF.Floor(corner.Z / Cell)) * Cell;
        bool Reaches(Lamp l) => Vector3.DistanceSquared(l.Position, Vector3.Clamp(l.Position, corner, corner + size)) < Reach(l) * Reach(l);
        found.RemoveAll(f => !Reaches(f.Lamp));
        if (found.Count > MaxLamps)
        {
            found.Sort((a, b) => Vector3.DistanceSquared(a.Lamp.Position, camera).CompareTo(Vector3.DistanceSquared(b.Lamp.Position, camera)));
            found.RemoveRange(MaxLamps, found.Count - MaxLamps);
        }
        var cells = new List<(float Strength, uint Lamp)>?[CellsX * CellsY * CellsZ];
        for (var i = 0; i < found.Count; i++)
        {
            var l = found[i].Lamp;
            var strength = l.Colour.X + l.Colour.Y + l.Colour.Z;
            var tube = l.CosOuter < -3.5f;
            var reach = tube ? l.Range : Reach(l);
            Vector3 a = (l.Position - new Vector3(Reach(l)) - corner) / Cell, b = (l.Position + new Vector3(Reach(l)) - corner) / Cell;
            for (var z = Math.Max(0, (int)MathF.Floor(a.Z)); z <= Math.Min(CellsZ - 1, (int)b.Z); z++)
            for (var y = Math.Max(0, (int)MathF.Floor(a.Y)); y <= Math.Min(CellsY - 1, (int)b.Y); y++)
            for (var x = Math.Max(0, (int)MathF.Floor(a.X)); x <= Math.Min(CellsX - 1, (int)b.X); x++)
            {
                var low = corner + new Vector3(x, y, z) * Cell;
                float d2;
                if (tube)
                {
                    // Nearest point of the tube to the cell: a few rounds back and forth.
                    var q = low + new Vector3(Cell * 0.5f);
                    for (var k = 0; k < 4; k++) q = Vector3.Clamp(Near(l, q), low, low + new Vector3(Cell));
                    d2 = Math.Max(0, Vector3.Distance(Near(l, q), q) - 0.3f);
                    d2 *= d2;
                }
                else d2 = Vector3.DistanceSquared(l.Position, Vector3.Clamp(l.Position, low, low + new Vector3(Cell)));
                if (d2 >= reach * reach) continue;
                // A spot only where its beam goes. Solution Nine has spots that reach for kilometres, aimed at far-off towers: they
                // used to fill the list of every cell there is, until none was left for the lamps of the place itself.
                if (l.CosOuter > -1.5f)
                {
                    var to = low + new Vector3(Cell * 0.5f) - l.Position;
                    var away = to.Length();
                    if (away > CellRadius && MathF.Acos(Math.Clamp(Vector3.Dot(to, l.Direction) / away, -1, 1)) >
                        MathF.Acos(Math.Clamp(l.CosOuter, -1, 1)) + MathF.Asin(CellRadius / away)) continue;
                }
                var here = strength / MathF.Pow(Math.Max(d2, 1), l.Power * 0.5f);
                if (here > Faint) (cells[(z * CellsY + y) * CellsX + x] ??= new()).Add((here, (uint)i));
            }
        }
        if (cells.Sum(c => Math.Min(c?.Count ?? 0, PerCell)) is var all && all > MaxList && !fullSaid)
        {
            fullSaid = true;
            Plugin.Log.Warning($"Lamps: {all:N0} entries don't fit into {MaxList:N0}; parts of this place stay dark.");
        }
        var snapshot = new Snapshot { Lamps = found.ConvertAll(f => f.Lamp).ToArray(), Objects = found.ConvertAll(f => f.Object).ToArray(), Cells = new uint[cells.Length], Corner = corner, Number = ++number };
        var list = new List<uint>();
        for (var i = 0; i < cells.Length; i++)
        {
            if (cells[i] is not { } c) continue;
            if (c.Count > PerCell) c.Sort((a, b) => b.Strength.CompareTo(a.Strength));
            var strongest = c.Max(x => x.Strength);          // next to it, nobody sees these
            c.RemoveAll(x => x.Strength < strongest * 0.004f);
            var n = Math.Min(Math.Min(c.Count, PerCell), MaxList - list.Count);
            snapshot.Cells[i] = (uint)list.Count << 8 | (uint)n;
            for (var k = 0; k < n; k++) list.Add(c[k].Lamp);
        }
        snapshot.List = list.ToArray();
        return snapshot;
    }

    // ---------------------------------------------------------------- for the graphics card (render thread)

    private ID3D12Resource* buffer;
    private byte* mapped;
    private readonly int[] inSlot = { -1, -1, -1 };
    private const int LampBytes = MaxLamps * 96, CellBytes = CellsX * CellsY * CellsZ * 4, ListBytes = MaxList * 4, SlotBytes = LampBytes + CellBytes + ListBytes;

    /// <summary>Addresses for this frame (t30 lamps, t31 cells, t32 list) and the grid's corner (w = 1 if there are lamps).</summary>
    public ulong LampsAddress { get; private set; }
    public ulong CellsAddress => LampsAddress + LampBytes;
    public ulong ListAddress => CellsAddress + CellBytes;
    public Vector4 Grid { get; private set; }

    [DllImport("kernel32.dll")]
    private static extern bool ReadProcessMemory(nint process, nint address, void* to, nuint size, out nuint read);

    /// <param name="slot">This frame's upload slot (0..2), free on the GPU.</param>
    public void Upload(Dx12Bridge bridge, int slot)
    {
        if (buffer == null)
        {
            buffer = bridge.CreateBuffer(SlotBytes * Slots, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_GENERIC_READ);
            void* m;
            if (buffer->Map(0, null, &m).FAILED) throw new InvalidOperationException("Map(lamps) failed");
            mapped = (byte*)m;
        }
        LampsAddress = buffer->GetGPUVirtualAddress() + (ulong)(slot * SlotBytes);
        var s = latest;
        if (s == null || s.Lamps.Length == 0) { Grid = default; return; }
        Grid = new Vector4(s.Corner, 1);
        var to = mapped + slot * SlotBytes;
        // Flicker. The game may have thrown a light away since: Windows copies it (or says no), and it must still be the same.
        var now = stackalloc byte[0x90];
        for (var i = 0; i < s.Lamps.Length; i++)
        {
            if (!ReadProcessMemory(-1, s.Objects[i], now, 0x90, out var got) || got != 0x90) continue;
            if (((RenderLight*)now)->Range != s.Lamps[i].Range) continue;
            var c = Colour(*(Vector4*)(now + ColorIntensityOffset));
            if (float.IsFinite(c.X + c.Y + c.Z) && c.X >= 0 && c.Y >= 0 && c.Z >= 0 && c.X + c.Y + c.Z < 1000) s.Lamps[i].Colour = c;
        }
        s.Lamps.AsSpan().CopyTo(new Span<Lamp>(to, MaxLamps));
        if (inSlot[slot] == s.Number) return;
        s.Cells.AsSpan().CopyTo(new Span<uint>(to + LampBytes, CellBytes / 4));
        s.List.AsSpan().CopyTo(new Span<uint>(to + LampBytes + CellBytes, MaxList));
        inSlot[slot] = s.Number;
    }

    public void Dispose()
    {
        mapped = null;
        D3DUtil.Release(ref buffer);
    }
}
