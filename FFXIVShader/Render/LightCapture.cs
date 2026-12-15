using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using RenderLight = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Light;
using SceneLight = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Light;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace FFXIVShader.Render;

/// <summary>
/// The game's local lights (lanterns, lamps, braziers...), for lighting ray-traced hits the game didn't
/// render on screen. Refreshed twice a second on the game thread from the live scene graph: every
/// point / spot / flat light (the sun/moon "WorldLight" is handled separately), nearest 256 to the camera.
/// Spot and flat lights are treated as point lights for now.
/// </summary>
public sealed unsafe class LightCapture
{
    public const int MaxLights = 256;

    /// <summary>GPU layout (32 bytes): position + range, colour * intensity + falloff power.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GpuLight
    {
        public Vector3 Position; public float Range;
        public Vector3 Color; public float FalloffPower;
    }

    /// <summary>Latest snapshot (replaced as a whole; safe to read from the render thread).</summary>
    public volatile GpuLight[] Lights = Array.Empty<GpuLight>();
    public int SceneLightCount { get; private set; }

    private DateTime next = DateTime.MinValue;

    // ClientStructs keeps Light.ColorIntensity private: read it at its declared offset (follows ClientStructs updates).
    private static readonly int ColorIntensityOffset =
        typeof(RenderLight).GetField("ColorIntensity", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            ?.GetCustomAttributes(typeof(FieldOffsetAttribute), false) is [FieldOffsetAttribute a, ..] ? a.Value : -1;

    /// <summary>Game thread (framework update).</summary>
    public void OnFrameworkUpdate(bool wanted)
    {
        if (!wanted || DateTime.Now < next) return;
        next = DateTime.Now.AddSeconds(0.5);
        try
        {
            var found = new List<(GpuLight Light, float Dist)>();
            var world = World.Instance();
            var cam = RenderInfo.GetRenderCamera();
            var camPos = Vector3.Zero;
            if (cam != null)
            {
                var v = (Matrix4x4)cam->ViewMatrix;
                v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
                if (Matrix4x4.Invert(v, out var inv)) camPos = new Vector3(inv.M41, inv.M42, inv.M43);
            }
            var visited = new HashSet<nint>();
            if (world != null) Visit((SceneObject*)world, 0, found, visited, camPos);
            SceneLightCount = found.Count;
            found.Sort((a, b) => a.Dist.CompareTo(b.Dist));
            var n = Math.Min(MaxLights, found.Count);
            var arr = new GpuLight[n];
            for (var i = 0; i < n; i++) arr[i] = found[i].Light;
            Lights = arr;
        }
        catch (Exception e) { Plugin.Log.Debug("Light capture: " + e.Message); }
    }

    private static void Visit(SceneObject* o, int depth, List<(GpuLight, float)> found, HashSet<nint> visited, Vector3 camPos)
    {
        if (o == null || depth > 64 || !visited.Add((nint)o)) return;
        if (o->GetObjectType() == ObjectType.Light)
        {
            var light = ((SceneLight*)o)->RenderLight;
            if (light != null && ColorIntensityOffset >= 0 && light->LightShape != LightShape.WorldLight && light->Range > 0)
            {
                var c = *(Vector4*)((byte*)light + ColorIntensityOffset);
                var colour = new Vector3(c.X, c.Y, c.Z) * c.W;
                if (colour.X + colour.Y + colour.Z > 1e-4f)
                {
                    var pos = (Vector3)o->Position;
                    found.Add((new GpuLight
                    {
                        Position = pos, Range = light->Range, Color = colour,
                        FalloffPower = 1 + (int)light->FalloffType, // linear 1, quadratic 2, cubic 3
                    }, Vector3.Distance(pos, camPos)));
                }
            }
        }
        var first = o->ChildObject;
        var ch = first;
        for (var guard = 0; ch != null && guard < 100000; guard++)
        {
            Visit(ch, depth + 1, found, visited, camPos);
            ch = ch->NextSiblingObject;
            if (ch == first) break;
        }
    }
}
