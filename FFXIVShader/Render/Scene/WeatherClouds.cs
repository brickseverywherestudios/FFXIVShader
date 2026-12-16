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
/// Weathers without an entry get no clouds and keep the game's own sky: fog and dust storms (which hide the
/// sky), and the special battle skies.
/// </summary>
public sealed unsafe class WeatherClouds
{
    /// <param name="Coverage">0 = clear .. 1 = overcast.</param>
    /// <param name="Density">Extinction per world unit inside a cloud.</param>
    /// <param name="Thickness">Depth of the cloud layer, world units.</param>
    /// <param name="Shadow">Cloud shadows on the ground. Low for grey weather: the game already dims its sun then.</param>
    /// <param name="Sky">How much our physical sky may replace the game's (0 = keep the game's).</param>
    /// <param name="Light">Sunlight on the clouds. Below 1 for grey weather: the sky brightness we match to is then
    /// already that of the game's cloud layer, so full sunlight on top of it would glow white.</param>
    /// <param name="Falling">Rain or snow: the game draws it over its sky, so it must be kept when we replace that sky.</param>
    public sealed record Look(float Coverage, float Density, float Thickness, float Shadow, float Sky, float Light = 1, bool Falling = false);

    /// <summary>Starting points for the manual sliders.</summary>
    public static readonly (string Name, Look Look)[] ManualLooks =
    {
        ("Clear", new Look(0.15f, 0.02f, 400, 0.3f, 1)),
        ("Fair", new Look(0.42f, 0.03f, 600, 0.5f, 1)),
        ("Dramatic", new Look(0.58f, 0.045f, 1100, 0.65f, 1)),
        ("Overcast", new Look(0.9f, 0.05f, 900, 0.3f, 1)),
    };

    private static readonly Look None = new(0, 0.02f, 400, 0, 0);
    private static readonly Look Clear = new(0.10f, 0.02f, 400, 0.3f, 1);
    private static readonly Look Fair = new(0.28f, 0.03f, 550, 0.45f, 1);
    private static readonly Look Cloudy = new(0.72f, 0.035f, 700, 0.3f, 1, 0.6f);
    private static readonly Look Rainy = new(0.88f, 0.04f, 800, 0.15f, 1, 0.5f, true);
    private static readonly Look Stormy = new(0.97f, 0.05f, 1100, 0.15f, 1, 0.45f, true);

    private static readonly Dictionary<string, Look> ByName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Clear Skies"] = Clear, ["Hot Spells"] = Clear, ["Heat Waves"] = Clear, ["Auroras"] = Clear,
        ["Fair Skies"] = Fair, ["Wind"] = Fair, ["Umbral Wind"] = Fair,
        ["Clouds"] = Cloudy, ["Gales"] = Cloudy, ["Shelf Clouds"] = Cloudy, ["Umbral Static"] = Cloudy,
        ["Rain"] = Rainy, ["Snow"] = Rainy, ["Gloom"] = Rainy, ["Louring"] = Rainy,
        ["Showers"] = Stormy, ["Thunder"] = Stormy, ["Thunderstorms"] = Stormy, ["Blizzards"] = Stormy,
        ["Storm Clouds"] = Stormy, ["Rough Seas"] = Stormy,
    };

    /// <summary>Places in space, where "Fair Skies" has no clouds: Mare Lamentorum, Ultima Thule, Sinus Ardorum.</summary>
    private static readonly HashSet<uint> Airless = new() { 959, 960, 1237 };

    /// <summary>Seconds to cover about two thirds of a change.</summary>
    private const float EaseSeconds = 3f;

    /// <summary>The look right now, eased (replaced as a whole: safe to read from the render thread).</summary>
    public Look Current => current;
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
            if (newZone || lastWeather < 0) current = target;
            lastWeather = weather;
            lastTerritory = territory;
        }
        if (current != target)
        {
            var next = Lerp(current, target, 1 - MathF.Exp(-Math.Clamp(deltaSeconds, 0, 1) / EaseSeconds));
            current = MathF.Abs(next.Coverage - target.Coverage) < 0.002f && MathF.Abs(next.Sky - target.Sky) < 0.005f ? target : next;
        }
        Status = $"Weather now: {(weatherName.Length > 0 ? weatherName : "none")} (id {weather}{(overridden ? ", set by Weatherman" : "")}), cloud coverage {current.Coverage:0.00}" +
                 (target == None ? " (no clouds for this weather or place)" : current != target ? $", changing to {target.Coverage:0.00}" : "");
    }

    private static string NameOf(uint id) =>
        Plugin.DataManager.GetExcelSheet<Weather>(Dalamud.Game.ClientLanguage.English).TryGetRow(id, out var row) ? row.Name.ToString() : "";

    private static Look Lerp(Look a, Look b, float t) => new(
        a.Coverage + (b.Coverage - a.Coverage) * t, a.Density + (b.Density - a.Density) * t,
        a.Thickness + (b.Thickness - a.Thickness) * t, a.Shadow + (b.Shadow - a.Shadow) * t, a.Sky + (b.Sky - a.Sky) * t,
        a.Light + (b.Light - a.Light) * t, a.Falling || b.Falling);
}
