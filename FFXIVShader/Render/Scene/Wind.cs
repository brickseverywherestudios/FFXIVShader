using System;
using System.Collections.Generic;
using System.Numerics;

namespace FFXIVShader.Render;

/// <summary>
/// The one wind (milestone 8): hair, waves and clouds all read it. Its strength follows the weather, its direction is a
/// setting. Strengths are ours: the game keeps no wind we know of.
/// Things carried by the wind (clouds, gusts) need how far it has blown so far, not speed times time: that would throw them
/// across the sky whenever the wind changes.
/// </summary>
public sealed class Wind
{
    /// <summary>Metres per second, ten metres up. 6.4 is the wind the waves were tuned with.</summary>
    private const float Usual = 6.4f;
    private static readonly Dictionary<string, float> BySky = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Clear Skies"] = 5, ["Fair Skies"] = Usual, ["Clouds"] = 7.5f, ["Fog"] = 2, ["Hot Spells"] = 3, ["Heat Waves"] = 2.5f, ["Auroras"] = 3,
        ["Rain"] = 8, ["Showers"] = 10, ["Thunder"] = 10, ["Thunderstorms"] = 12, ["Storm Clouds"] = 12, ["Rough Seas"] = 15, ["Shelf Clouds"] = 11,
        ["Wind"] = 12, ["Gales"] = 17, ["Umbral Wind"] = 14, ["Dust Storms"] = 14, ["Sandstorms"] = 15, ["Snow"] = 4, ["Blizzards"] = 15, ["Gloom"] = 3,
    };
    private const float CloudsFaster = 12f / Usual;         // at the height of the low clouds
    private const float EaseSeconds = 8f;

    /// <summary>The setting that is called wind speed means: in fair weather, at the clouds. It scales everything.</summary>
    private const float UsualSetting = 12f;

    private float speed = -1;
    private Vector2 cloudDrift;
    private volatile State now = new(new Vector2(5.8f, 2.8f), default, default);

    /// <param name="Speed">Towards x and z, m/s.</param>
    /// <param name="Travelled">How far it has blown near the ground, metres.</param>
    /// <param name="CloudDrift">... and at the low clouds.</param>
    public sealed record State(Vector2 Speed, Vector2 Travelled, Vector2 CloudDrift);

    /// <summary>Replaced as a whole: safe to read from the render thread.</summary>
    public State Now => now;

    /// <summary>For tests ("core wind N"): metres per second whatever the weather; below 0 = the weather's.</summary>
    public float Test = -1;

    /// <summary>Game thread. weather: the English name of the weather on screen.</summary>
    public void Update(string weather, float setting, float degrees, float seconds, bool jump)
    {
        var wanted = Test >= 0 ? Test : (BySky.TryGetValue(weather, out var v) ? v : 5) * Math.Max(setting, 0) / UsualSetting;
        var a = degrees * MathF.PI / 180;
        var to = new Vector2(MathF.Cos(a), MathF.Sin(a));
        if (speed < 0) cloudDrift = to * (float)DateTime.UtcNow.TimeOfDay.TotalSeconds * 12;      // another sky every time
        seconds = Math.Clamp(seconds, 0, 1);
        speed = speed < 0 || jump ? wanted : speed + (wanted - speed) * (1 - MathF.Exp(-seconds / EaseSeconds));
        cloudDrift += to * speed * CloudsFaster * seconds;
        now = new State(to * speed, now.Travelled + to * speed * seconds, cloudDrift);
    }
}
