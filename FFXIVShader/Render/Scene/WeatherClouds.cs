using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using Lumina.Excel.Sheets;

namespace FFXIVShader.Render;

/// <summary>
/// How cloudy the sky should be, from the game's current weather. The game says which weather is active
/// (EnvManager.ActiveWeather, a row of its Weather sheet). The same weather exists under many ids ("Fair
/// Skies" has more than a dozen), so looks are matched by the English weather name, not by id.
/// Changes are eased over several seconds; a zone change jumps straight to the new look.
/// The Weatherman plugin changes the weather by patching the game's drawing code, which leaves
/// ActiveWeather at the real weather; so we look at that spot in the code to see what it displays.
/// Weathers without an entry get no clouds and keep the game's own sky: dust storms (which hide the
/// sky), and the special battle skies.
/// </summary>
public sealed unsafe class WeatherClouds
{
    /// <param name="Coverage">Low clouds: 0 = none .. 1 = overcast.</param>
    /// <param name="Heaps">Low clouds: 0 = flat sheets .. 1 = towering heaps.</param>
    /// <param name="Middle">Cover of the thin, torn layer in the middle.</param>
    /// <param name="High">Cover of the ice veils high up.</param>
    /// <param name="Density">Extinction per world unit inside a cloud.</param>
    /// <param name="Thickness">How far up the tallest low clouds reach above their base, world units.</param>
    /// <param name="Shadow">Cloud shadows on the ground. Low for grey weather: the game already dims its sun then.</param>
    /// <param name="Sky">How much our physical sky may replace the game's (0 = keep the game's).</param>
    /// <param name="Falling">Rain or snow: the game draws it over its sky, so it must be kept when we replace that sky.</param>
    public sealed record Look(float Coverage, float Heaps, float Middle, float High, float Density, float Thickness, float Shadow, float Sky, bool Falling = false)
    {
        /// <summary>Fog near the ground: how much light it takes per metre (0.012 = you see about 300 m).</summary>
        public float Fog { get; init; }
    }

    /// <summary>Starting points for the manual sliders.</summary>
    public static readonly (string Name, Look Look)[] ManualLooks =
    {
        ("Clear", new Look(0.06f, 0.8f, 0.15f, 0.4f, 0.04f, 700, 0.3f, 1)),
        ("Fair", new Look(0.36f, 0.7f, 0.35f, 0.5f, 0.045f, 1000, 0.5f, 1)),
        ("Dramatic", new Look(0.6f, 0.6f, 0.5f, 0.5f, 0.045f, 1300, 0.65f, 1)),
        ("Overcast", new Look(0.92f, 0.3f, 0.7f, 0.5f, 0.045f, 1100, 0.3f, 1)),
    };

    private static readonly Look None = new(0, 0.5f, 0, 0, 0.04f, 700, 0, 0);
    private static readonly Look Clear = new(0.06f, 0.8f, 0.15f, 0.4f, 0.04f, 700, 0.3f, 1);
    private static readonly Look Fair = new(0.34f, 0.7f, 0.38f, 0.5f, 0.045f, 1000, 0.45f, 1);
    private static readonly Look Cloudy = new(0.64f, 0.4f, 0.6f, 0.5f, 0.045f, 1000, 0.3f, 1);
    private static readonly Look Rainy = new(1f, 0.2f, 0.95f, 0.5f, 0.05f, 1700, 0.15f, 1, true) { Fog = 0.0012f };
    private static readonly Look Snowy = Rainy with { Fog = 0.0022f };
    private static readonly Look Foggy = new(1f, 0.1f, 0.6f, 0.5f, 0.03f, 900, 0.15f, 1) { Fog = 0.011f };
    private static readonly Look Gloomy = Rainy with { Falling = false, Fog = 0.004f };
    private static readonly Look Stormy = new(1f, 0.45f, 1f, 0.5f, 0.06f, 2300, 0.15f, 1, true) { Fog = 0.0025f };
    private static readonly Look Blizzard = Stormy with { Fog = 0.012f };

    private static readonly Dictionary<string, Look> ByName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Clear Skies"] = Clear, ["Hot Spells"] = Clear, ["Heat Waves"] = Clear, ["Auroras"] = Clear,
        ["Fair Skies"] = Fair, ["Wind"] = Fair, ["Umbral Wind"] = Fair,
        ["Clouds"] = Cloudy, ["Gales"] = Cloudy, ["Shelf Clouds"] = Cloudy, ["Umbral Static"] = Cloudy,
        ["Rain"] = Rainy, ["Snow"] = Snowy, ["Gloom"] = Gloomy, ["Fog"] = Foggy, ["Louring"] = Rainy,
        ["Showers"] = Stormy, ["Thunder"] = Stormy, ["Thunderstorms"] = Stormy, ["Blizzards"] = Blizzard,
        ["Storm Clouds"] = Stormy, ["Rough Seas"] = Stormy,
    };

    /// <summary>Places in space, where "Fair Skies" has no clouds: Mare Lamentorum, Ultima Thule, Sinus Ardorum.</summary>
    private static readonly HashSet<uint> Airless = new() { 959, 960, 1237 };

    /// <summary>Seconds to cover about two thirds of a change.</summary>
    private const float EaseSeconds = 3f;

    /// <summary>The look right now, eased (replaced as a whole: safe to read from the render thread).</summary>
    public Look Current => Blend(current);
    /// <summary>English name of the weather on screen.</summary>
    public string Name => weatherName;
    /// <summary>The last update was the first one in a new zone.</summary>
    public bool ZoneChanged { get; private set; }
    public string Status { get; private set; } = "Waiting for the game's weather.";

    private volatile Look current = None;
    private Look target = None;
    private int lastWeather = -1;
    private uint lastTerritory;
    private string weatherName = "";

    // The game's drawing code reads the weather with "movzx edx, byte [rax+26h]" (0F B6 50 26), at +0x55 in
    // this function. Weatherman replaces that with "mov dl, WEATHER; nop; nop" (B2 xx 90 90). Read only; we
    // never write here. (Its IPC can't tell us: GetDisplayedWeather is missing from release 2.5.0.6.)
    private const string DrawWeatherFunction = "48 89 5C 24 ?? 57 48 83 EC 30 80 B9 ?? ?? ?? ?? ?? 49 8B F8 0F 29 74 24 ?? 48 8B D9 0F 28 F1";
    private const int WeatherReadOffset = 0x55;
    private readonly byte* weatherRead;

    public WeatherClouds()
    {
        if (Plugin.SigScanner.TryScanText(DrawWeatherFunction, out var address)) weatherRead = (byte*)address + WeatherReadOffset;
        var original = weatherRead != null && weatherRead[0] == 0x0F && weatherRead[1] == 0xB6 && weatherRead[2] == 0x50 && weatherRead[3] == 0x26;
        if (!original && !IsOverride(weatherRead))
        {
            weatherRead = null; // not the code we know (game patch): clouds follow the real weather only
            Plugin.Log.Warning("The game's weather-drawing code was not recognised: weather set by Weatherman won't be followed.");
        }
    }

    private static bool IsOverride(byte* code) => code != null && code[0] == 0xB2 && code[2] == 0x90 && code[3] == 0x90;

    /// <summary>The weather on screen: Weatherman's if it is overriding, else the game's.</summary>
    private int DisplayedWeather(EnvManager* env, out bool overridden)
    {
        overridden = IsOverride(weatherRead);
        return overridden ? weatherRead[1] : env->ActiveWeather;
    }

    /// <summary>
    /// How hard it rains right now (0..1), from the environment the game is drawing with, so it also follows
    /// Weatherman. The rain settings start at EnvState + 0x170 (amount first). ClientStructs' own Rain field
    /// (EnvState + 0x12C) is out of date: it read 0 in heavy rain (docs/findings.md).
    /// </summary>
    public static float ReadRain()
    {
        var env = EnvManager.Instance();
        if (env == null) return 0;
        var rain = *(float*)((byte*)&env->EnvState + 0x170);
        return float.IsFinite(rain) ? Math.Clamp(rain, 0, 1) : 0;
    }

    /// <summary>Game thread (framework update).</summary>
    public void OnFrameworkUpdate(uint territory, float deltaSeconds)
    {
        var env = EnvManager.Instance();
        if (env == null) return;
        var weather = DisplayedWeather(env, out var overridden);
        var newZone = territory != lastTerritory;
        if (weather != lastWeather || newZone)
        {
            weatherName = NameOf((uint)weather);
            target = !Airless.Contains(territory) && ByName.TryGetValue(weatherName, out var look) ? look : None;
            // Jump on the first reading and on zone changes; otherwise drift there.
            // A front has already brought the new clouds.
            if (newZone || lastWeather < 0 || (frontAt > 0.9f && ReferenceEquals(coming, target))) current = target;
            lastWeather = weather;
            lastTerritory = territory;
        }
        ZoneChanged = newZone;
        FollowCamera(deltaSeconds, newZone);
        var clock = (long)((DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds / Period);
        if (clock != checkedPeriod || newZone) { checkedPeriod = clock; checkAt = DateTime.UtcNow.AddSeconds(45); }
        if (checkAt is { } due && DateTime.UtcNow > due)
        {
            checkAt = null;
            Plugin.Log.Information($"Weather by the clock: {NameOf((uint)Math.Max(WeatherAt(territory, clock), 0))}, the game's: {NameOf(env->ActiveWeather)}; next: {NameOf((uint)Math.Max(WeatherAt(territory, clock + 1), 0))}.");
        }
        Forecast(territory, overridden || newZone, weather);
        if (current != target)
        {
            var next = Lerp(current, target, 1 - MathF.Exp(-Math.Clamp(deltaSeconds, 0, 1) / EaseSeconds));
            current = MathF.Abs(next.Coverage - target.Coverage) < 0.002f && MathF.Abs(next.Sky - target.Sky) < 0.005f && MathF.Abs(next.Middle - target.Middle) < 0.002f ? target : next;
        }
        Status = $"Weather now: {(weatherName.Length > 0 ? weatherName : "none")} (id {weather}{(overridden ? ", set by Weatherman" : "")}), cloud coverage {current.Coverage:0.00}" +
                 (target == None ? " (no clouds for this weather or place)" : current != target ? $", changing to {target.Coverage:0.00}" : "");
    }

    // ---- Weather you can see coming (milestone 10). FFXIV's weather follows from the clock and the zone's table of chances.

    /// <summary>Seconds before the change at which the front shows on the horizon; the length of a weather (8 hours there).</summary>
    private const double FrontSeconds = 300, Period = 1400;
    private Look? coming;                                   // the next weather's look while its front is on its way
    private volatile float frontAt;                         // 0 = far away .. 1 = the weather changes
    private long forecastFor = -1;
    private uint forecastZone;
    private Look? forecast;
    private bool forecastTrusted;
    private long checkedPeriod = -1;
    private DateTime? checkAt;

    /// <summary>For tests ("core front N"): a storm front N percent of the way here; 0 = off.</summary>
    public int TestFront;

    private void Forecast(uint territory, bool unknown, int weatherNow)
    {
        if (TestFront > 0) { coming = Stormy; frontAt = Math.Min(TestFront / 100f, 1); return; }
        var now = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
        var period = (long)(now / Period);
        if (unknown || Airless.Contains(territory)) { coming = null; frontAt = 0; forecastFor = -1; return; }
        if (period != forecastFor || territory != forecastZone)
        {
            var known = WeatherAt(territory, period);
            forecastTrusted = known == weatherNow;           // quests, duties and islands set their own
            if (!forecastTrusted && now - period * Period < 30) return;       // the game changes a little later than the clock
            forecastFor = period; forecastZone = territory;
            forecast = ByName.TryGetValue(NameOf((uint)WeatherAt(territory, period + 1)), out var look) ? look : null;
        }
        var left = (period + 1) * Period - now;
        var worth = forecastTrusted && forecast != null && target.Sky > 0.5f && forecast.Sky > 0.5f && MathF.Abs(forecast.Coverage - target.Coverage) > 0.2f;
        if (worth && left < FrontSeconds) { coming = forecast; frontAt = (float)(1 - left / FrontSeconds); }
        else if (left > 30 && left < Period - 30) { coming = null; frontAt = 0; }
    }

    /// <summary>The weather of a zone in a period of 1400 seconds since 1970: the game's own way to roll 0..99, then the zone's table. -1 = none.</summary>
    private static int WeatherAt(uint territory, long period)
    {
        var bell = (uint)(period * 8 % 24);
        var days = (uint)(period * 1400 / 4200);
        var seed = days * 100 + (bell + 8) % 24;
        var one = (seed << 11) ^ seed;
        var roll = (int)(((one >> 8) ^ one) % 100);
        if (!Plugin.DataManager.GetExcelSheet<TerritoryType>().TryGetRow(territory, out var zone)) return -1;
        if (!Plugin.DataManager.GetExcelSheet<WeatherRate>().TryGetRow(zone.WeatherRate.RowId, out var rates)) return -1;
        var sum = 0;
        for (var i = 0; i < rates.Rate.Count; i++)
        {
            sum += rates.Rate[i];
            if (roll < sum) return (int)rates.Weather[i].RowId;
        }
        return -1;
    }

    /// <summary>For the cloud shader: the direction it comes from, metres to its edge, its cover (-1 = none).</summary>
    public System.Numerics.Vector4 Front(System.Numerics.Vector2 wind)
    {
        var next = coming;
        var at = frontAt;
        if (next == null || at <= 0 || wind.LengthSquared() < 0.01f) return new(0, 0, 0, -1);
        var from = -System.Numerics.Vector2.Normalize(wind);
        return new(from, 30000 - 45000 * at, next.Coverage);
    }

    /// <summary>What isn't cut off at the front's edge changes while it passes over.</summary>
    private Look Blend(Look now)
    {
        var next = coming;
        var at = frontAt;
        if (next == null || at < 0.5f) return now;
        var t = Math.Clamp((at - 0.5f) / 0.45f, 0, 1);
        return Lerp(now, next, t * t) with { Coverage = now.Coverage, Falling = now.Falling, Fog = now.Fog };
    }

    // ---- Clouds keep their height while you fly.

    /// <summary>How far the camera has risen since take-off (the clouds' heights count from the ground below).</summary>
    public float CameraRaise { get; private set; }
    private float groundHeight = float.NaN;

    private void FollowCamera(float seconds, bool jump)
    {
        if (!RenderInfo.TryCameraPosition(out var at)) return;
        var flying = Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InFlight];
        if (jump || float.IsNaN(groundHeight)) groundHeight = at.Y;
        else if (!flying) groundHeight += (at.Y - groundHeight) * (1 - MathF.Exp(-Math.Clamp(seconds, 0, 1) / 10));
        CameraRaise = Math.Clamp(at.Y - groundHeight, -200, 650);       // never up into them: they are made to be seen from below
    }

    private static string NameOf(uint id) =>
        Plugin.DataManager.GetExcelSheet<Weather>(Dalamud.Game.ClientLanguage.English).TryGetRow(id, out var row) ? row.Name.ToString() : "";

    private static Look Lerp(Look a, Look b, float t) => new(
        a.Coverage + (b.Coverage - a.Coverage) * t, a.Heaps + (b.Heaps - a.Heaps) * t, a.Middle + (b.Middle - a.Middle) * t,
        a.High + (b.High - a.High) * t, a.Density + (b.Density - a.Density) * t,
        a.Thickness + (b.Thickness - a.Thickness) * t, a.Shadow + (b.Shadow - a.Shadow) * t, a.Sky + (b.Sky - a.Sky) * t,
        a.Falling || b.Falling) { Fog = a.Fog + (b.Fog - a.Fog) * t };
}
