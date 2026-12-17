using System;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;

namespace FFXIVShader.Render;

/// <summary>
/// The sun and moon, in one place for every effect: read from the game's environment state once per frame, so
/// it doesn't depend on the shadow data the game skips at twilight (around 18:00 it draws no sun cascades).
///  - Shadow light (EnvManager + 0x4F0, the direction its light travels): what casts shadows and lights
///    surfaces. The game keeps it high (about 6 degrees above the sun at noon, far above it at sunset) and
///    moves it to the moon at night.
///  - Sun (EnvManager + 0x690): the unit vector towards where the sun is drawn, also at night (then below the
///    horizon); the moon is drawn exactly opposite.
/// Neither is in ClientStructs; both are read by offset and checked to be unit vectors (docs/findings.md).
/// </summary>
public static unsafe class SunState
{
    /// <summary>Towards the light that casts shadows and lights surfaces (world space).</summary>
    public static Vector3 ToLight { get; private set; } = Vector3.UnitY;
    /// <summary>Towards the sun as drawn (world space); below the horizon at night.</summary>
    public static Vector3 ToSun { get; private set; } = Vector3.UnitY;
    /// <summary>The body in the sky: the sun while it is up, else the moon.</summary>
    public static Vector3 ToVisibleBody => ToSun.Y >= 0 ? ToSun : -ToSun;
    /// <summary>1 = day, 0 = night; reaches 0 exactly where the sky body swaps from sun to moon.</summary>
    public static float Daylight { get; private set; } = 1;
    public static bool Valid { get; private set; }
    /// <summary>
    /// There is an outdoor sun: the game has drawn sun shadow cascades in this zone since we entered it. Outdoor
    /// zones draw them day and night except around 18:00 (which Weatherman can hold for as long as you like);
    /// inns, houses and most dungeons never do.
    /// </summary>
    public static bool Outdoors { get; private set; }

    /// <summary>
    /// Certainly a room: in this zone for a while and never a sun shadow, at an hour when outdoor zones have them.
    /// </summary>
    public static bool Indoors { get; private set; }
    private static uint countedFor = uint.MaxValue;
    private static int framesWithout;

    /// <summary>Set on the game thread: the zone we are in.</summary>
    public static volatile uint Territory;

    private static uint cascadeTerritory = uint.MaxValue;

    /// <summary>Render thread, once per frame (from Present, after SunShadow counted this frame's cascades).</summary>
    public static void Update(int cascadesThisFrame)
    {
        var env = EnvManager.Instance();
        Vector3 light = default, sun = default;
        Valid = env != null && ReadUnit((byte*)env + 0x4F0, out light) & ReadUnit((byte*)env + 0x690, out sun);
        Count(cascadesThisFrame, env != null ? env->DayTimeSeconds / 3600f : 12);
        if (!Valid) { Outdoors = false; return; }
        ToLight = -light;
        ToSun = sun;
        var t = Math.Clamp(sun.Y / 0.06f, 0, 1);
        Daylight = t * t * (3 - 2 * t);

        var territory = Territory;
        if (cascadesThisFrame > 0) cascadeTerritory = territory;
        Outdoors = cascadesThisFrame > 0 || territory == cascadeTerritory;
    }

    private static void Count(int cascades, float hour)
    {
        if (Territory != countedFor || cascades > 0) { countedFor = Territory; framesWithout = 0; }
        else if (hour is < 17.4f or > 19.1f) framesWithout++;                   // around 18:00 there are none outdoors either
        Indoors = framesWithout > 150;
    }

    /// <summary>
    /// The soft light of a place without a sky (dungeons, rooms). The area's designers set three colours (EnvState + 0x20,
    /// docs/findings.md, "Light of a place"): daylight, night light and an even extra. Their colours are what the place should
    /// feel like; how bright it may get is ours.
    /// </summary>
    public static Vector3 PlaceLight()
    {
        var env = EnvManager.Instance();
        if (env == null) return new Vector3(0.03f);
        var c = (Vector3*)((byte*)&env->EnvState + 0x20);
        Vector3 day = c[0], night = c[1], even = c[2];
        var light = even + Vector3.Lerp(night, day, Daylight) * 0.25f;
        if (Territory != placeLogged)
        {
            placeLogged = Territory;
            Plugin.Log.Information(FormattableString.Invariant($"Place without a sky {Territory}: day {day}, night {night}, even {even}, daylight {Daylight:0.00}."));
        }
        if (!float.IsFinite(light.X + light.Y + light.Z) || light.X < 0 || light.Y < 0 || light.Z < 0) return new Vector3(0.03f);
        var luma = Vector3.Dot(light, new Vector3(0.2126f, 0.7152f, 0.0722f));
        if (luma < 1e-4f) return new Vector3(0.03f);
        return light * (Math.Clamp(luma, 0.07f, 0.25f) / luma);
    }

    /// <summary>
    /// The moon's phase as an angle (0 = new, pi = full). The game's months have 32 days of 70 minutes, a new phase every 4.
    /// Never quite new: a thin crescent is the least.
    /// </summary>
    public static float MoonPhase(bool full)
    {
        if (full) return MathF.PI;
        var day = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 4200 % 32;
        return Math.Max(day / 4, 0.7f) * MathF.PI / 4;
    }

    private static uint placeLogged = uint.MaxValue;

    private static bool ReadUnit(byte* p, out Vector3 v)
    {
        v = *(Vector3*)p;
        var len = v.Length();
        if (!float.IsFinite(len) || MathF.Abs(len - 1) > 0.05f) return false;
        v /= len;
        return true;
    }

    public static string Describe() => !Valid ? "Sun: not available." :
        $"Sun height {MathF.Asin(Math.Clamp(ToSun.Y, -1, 1)) * 180 / MathF.PI:0}°, light height {MathF.Asin(Math.Clamp(ToLight.Y, -1, 1)) * 180 / MathF.PI:0}°, " +
        $"daylight {Daylight:0.00}, {(Outdoors ? "outdoors" : "no outdoor sun")}";
}
