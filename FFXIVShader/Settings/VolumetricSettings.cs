using System;
using System.Numerics;

namespace FFXIVShader;

/// <summary>
/// Atmosphere settings: sky, clouds, light shafts and aerial-perspective haze.
/// Saved in the configuration. Brightness values are relative to the scene's average brightness,
/// so they hold up from day to night.
/// </summary>
[Serializable]
public class VolumetricSettings
{
    public bool Enabled = true;                 // our renderer needs its sky

    // --- Haze (shared density model: thick near the reference height, thinning with altitude) ---
    /// <summary>
    /// Real air: haze takes the sky's colour at the horizon (blue, warm towards the sun, orange at sunset)
    /// and uses AirDensity, about 10x thinner than the old stylised haze, so distance stays crisp but deep.
    /// </summary>
    public bool RealAir = true;
    /// <summary>Air thickness per world unit when RealAir is on (0.0003 crystal clear .. 0.003 hazy).</summary>
    public float AirDensity = 0.0003f;
    /// <summary>Haze thickness per world unit at the reference height.</summary>
    public float Density = 0.006f;
    /// <summary>How fast haze thins with height (per world unit). 0 = same everywhere.</summary>
    public float HeightFalloff = 0.012f;
    /// <summary>Camera height above the haze reference height (negative = camera is below it, in thicker haze).</summary>
    public float HeightOffset = 0f;
    /// <summary>Forward scattering: how much the haze glows around the sun (0 = evenly, 0.9 = tight glow).</summary>
    public float Anisotropy = 0.72f;
    /// <summary>Sunlight in the haze (light shafts and glow).</summary>
    public float Intensity = 1.5f;
    public Vector3 Color = new(1.0f, 0.72f, 0.45f);
    /// <summary>Skylight in the haze (the cool far-away colour).</summary>
    public float AmbientIntensity = 0.9f;
    public Vector3 AmbientColor = new(0.55f, 0.58f, 0.85f);
    /// <summary>Light shafts are traced (with shadows) up to this distance; beyond it the haze is analytic.</summary>
    public float MaxDistance = 150f;
    /// <summary>Quality: shadow samples per ray.</summary>
    public int Steps = 32;

    // --- Sky ---
    /// <summary>Replace the game's daytime sky with a physical sky (matched to the game's brightness).</summary>
    public bool SkyEnabled = true;
    /// <summary>0 = the game's sky, 1 = ours.</summary>
    public float SkyMix = 0.85f;
    public float SunDisk = 1.0f;
    /// <summary>How wide our moon is, degrees of the sky (the real one: 0.5). 0 = the game's moon.</summary>
    public float MoonSize = 3.0f;
    /// <summary>Off: the moon follows the game's moon phases.</summary>
    public bool AlwaysFullMoon = true;

    // --- Volumetric clouds ---
    public bool CloudsEnabled = true;
    /// <summary>Coverage, thickness, depth and ground shadows come from the game's weather (Render/Scene/WeatherClouds.cs).</summary>
    public bool CloudsFollowWeather = true;
    /// <summary>With CloudsFollowWeather: more or less cloud than the weather's normal amount (1 = normal).</summary>
    public float CloudAmount = 1f;
    // CloudCoverage to CloudThickness and CloudShadow are used only when CloudsFollowWeather is off.
    /// <summary>Low clouds: how much of the sky is covered (0 = clear, 1 = overcast).</summary>
    public float CloudCoverage = 0.42f;
    /// <summary>Low clouds: 0 = flat sheets, 1 = towering heaps.</summary>
    public float CloudHeaps = 0.6f;
    /// <summary>Cover of the thin, torn layer in the middle and of the ice veils high up.</summary>
    public float CloudMiddle = 0.4f, CloudHigh = 0.5f;
    /// <summary>Thickness (extinction per world unit) inside a cloud.</summary>
    public float CloudDensity = 0.03f;
    public float CloudThickness = 600f;
    public float WindSpeed = 12f;
    /// <summary>Wind direction in degrees.</summary>
    public float WindDirection = 35f;
    /// <summary>How dark cloud shadows on the ground are (0 = none).</summary>
    public float CloudShadow = 0.51f;
    /// <summary>Brightness of the sunlit haze (god rays through gaps in the clouds).</summary>
    public float SunRays = 1.0f;

    // --- Shadow lookup ---
    public float ShadowBias = 0.00089f;

    public VolumetricSettings Clone() => (VolumetricSettings)MemberwiseClone();

    public static readonly (string Name, VolumetricSettings Settings)[] Presets =
    {
        ("Golden haze", new VolumetricSettings { Enabled = true }),
        ("Morning mist", new VolumetricSettings
        {
            Enabled = true, Density = 0.02f, HeightFalloff = 0.04f, HeightOffset = 2f, Anisotropy = 0.6f,
            Intensity = 1.0f, Color = new(1.0f, 0.88f, 0.75f), AmbientIntensity = 1.1f, AmbientColor = new(0.7f, 0.76f, 0.9f),
        }),
        ("Clear & crisp", new VolumetricSettings
        {
            Enabled = true, Density = 0.0015f, HeightFalloff = 0.006f, Anisotropy = 0.8f, Intensity = 2.0f,
            Color = new(1.0f, 0.9f, 0.78f), AmbientIntensity = 0.6f, AmbientColor = new(0.5f, 0.65f, 1.0f),
        }),
    };
}
