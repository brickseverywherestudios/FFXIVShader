using System;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;

namespace FFXIVShader.Render;

/// <summary>
/// Other players and NPCs near you, as simple upright cylinders (feet position, height, radius). They are not in
/// our 3D copy of the world (only your own character is), so their shadows would be missing. The path tracer tests
/// its sun rays against these cylinders: where one is hit, it takes the game's own shadow there (which has the
/// right shape). Collected on the game's update thread, read by the render thread (a snapshot array swap).
/// </summary>
public static class NearbyCharacters
{
    public const int Max = 48;
    private const float Range = 60f;

    /// <summary>xyz = feet position, w = height; radius is fixed in the shader. Latest snapshot.</summary>
    public static Vector4[] Cylinders { get; private set; } = Array.Empty<Vector4>();

    public static void OnFrameworkUpdate(IObjectTable objects)
    {
        try
        {
            if (objects.Length == 0 || objects[0] is not { } me) { Cylinders = Array.Empty<Vector4>(); return; }
            var centre = me.Position;
            // The nearest ones (busy places have far more than Max in range).
            var found = new System.Collections.Generic.List<(float D, Vector4 C)>();
            for (var i = 1; i < objects.Length; i++)
            {
                if (objects[i] is not ICharacter c) continue;
                var p = c.Position;
                var d = Vector3.DistanceSquared(p, centre);
                if (d > Range * Range) continue;
                found.Add((d, new Vector4(p.X, p.Y, p.Z, 1.75f)));
            }
            found.Sort((a, b) => a.D.CompareTo(b.D));
            var n = Math.Min(found.Count, Max);
            var arr = new Vector4[n];
            for (var i = 0; i < n; i++) arr[i] = found[i].C;
            Cylinders = arr;
        }
        catch (Exception e)
        {
            Cylinders = Array.Empty<Vector4>();
            Plugin.Log.Debug("Nearby characters: " + e.Message);
        }
    }
}
