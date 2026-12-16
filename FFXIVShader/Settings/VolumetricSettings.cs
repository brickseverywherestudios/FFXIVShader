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
    public bool Enabled = false;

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
    /// <summary>Last measured sky calibration (the game's average sky colour; our sky -> the game's units), so a
    /// restart with no sky in view doesn't start from nothing. Kept up to date automatically.</summary>
    public Vector3 LastSkyColour;
    public Vector3 LastSkyToGame;

    // --- Volumetric clouds ---
    public bool CloudsEnabled = true;
    /// <summary>Coverage, thickness, depth and ground shadows come from the game's weather (Render/Scene/WeatherClouds.cs).</summary>
    public bool CloudsFollowWeather = true;
    /// <summary>With CloudsFollowWeather: more or less cloud than the weather's normal amount (1 = normal).</summary>
    public float CloudAmount = 1f;
    // CloudCoverage, CloudDensity, CloudThickness and CloudShadow are used only when CloudsFollowWeather is off.
    /// <summary>How much of the sky is covered (0 = clear, 1 = overcast).</summary>
    public float CloudCoverage = 0.5f;
    /// <summary>Thickness (extinction per world unit) inside a cloud.</summary>
    public float CloudDensity = 0.03f;
    /// <summary>Cloud base, in world units above the camera.</summary>
    public float CloudBottom = 350f;
    public float CloudThickness = 600f;
    /// <summary>Size of the cloud pattern (world units per noise tile): larger = bigger clouds.</summary>
    public float CloudScale = 2600f;
    public float CloudSunLight = 1.0f;
    public float CloudAmbient = 0.9f;
    /// <summary>Distance over which clouds fade into the sky towards the horizon.</summary>
    public float CloudFade = 14000f;
    public float WindSpeed = 12f;
    /// <summary>Wind direction in degrees.</summary>
    public float WindDirection = 35f;
    /// <summary>How dark cloud shadows on the ground are (0 = none).</summary>
    public float CloudShadow = 0.55f;
    /// <summary>Brightness of the sunlit haze (god rays through gaps in the clouds).</summary>
    public float SunRays = 1.0f;
    /// <summary>How hazy the air below the clouds is (extinction per world unit near the camera; 0 = off).</summary>
    public float RayHaze = 0.00007f;
    /// <summary>How quickly that haze thins with height (world units per e-fold).</summary>
    public float RayHazeHeight = 900f;
    /// <summary>Quality: samples per ray through the cloud layer (half resolution).</summary>
    public int CloudSteps = 64;

    // --- Shadow lookup ---
    public float ShadowBias = 0.0005f;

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
