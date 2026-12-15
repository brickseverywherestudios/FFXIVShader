using System;
using System.Numerics;

namespace FFXIVShader;

/// <summary>
/// Atmosphere settings: light shafts, aerial-perspective haze, sun/shade relighting and bloom.
/// Saved in the configuration. Brightness values are relative to the scene's average brightness,
/// so they hold up from day to night.
/// </summary>
[Serializable]
public class VolumetricSettings
{
    public bool Enabled = false;

    // --- Haze (shared density model: thick near the reference height, thinning with altitude) ---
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

    // --- Sun / shade relighting ---
    public float RelightStrength = 0.8f;
    /// <summary>Extra brightness where the sun hits.</summary>
    public float SunBoost = 0.6f;
    public Vector3 SunTint = new(1.0f, 0.86f, 0.68f);
    public Vector3 ShadowTint = new(0.72f, 0.8f, 1.05f);

    // --- Bloom ---
    public float BloomIntensity = 0.35f;
    /// <summary>Bloom spread (upsampling filter radius).</summary>
    public float BloomRadius = 1.0f;

    // --- Shadow lookup ---
    public float ShadowBias = 0.0005f;
    // FlipSliceV / CompareGreater: obsolete (the mapping is now decoded from the game shader), kept so old configs load.
    public bool FlipSliceV = false;
    public bool CompareGreater = false;

    public VolumetricSettings Clone() => (VolumetricSettings)MemberwiseClone();

    public static readonly (string Name, VolumetricSettings Settings)[] Presets =
    {
        ("Golden haze", new VolumetricSettings { Enabled = true }),
        ("Morning mist", new VolumetricSettings
        {
            Enabled = true, Density = 0.02f, HeightFalloff = 0.04f, HeightOffset = 2f, Anisotropy = 0.6f,
            Intensity = 1.0f, Color = new(1.0f, 0.88f, 0.75f), AmbientIntensity = 1.1f, AmbientColor = new(0.7f, 0.76f, 0.9f),
            RelightStrength = 0.6f, SunBoost = 0.35f, SunTint = new(1.0f, 0.93f, 0.85f), ShadowTint = new(0.8f, 0.85f, 1.0f),
            BloomIntensity = 0.3f,
        }),
        ("Clear & crisp", new VolumetricSettings
        {
            Enabled = true, Density = 0.0015f, HeightFalloff = 0.006f, Anisotropy = 0.8f, Intensity = 2.0f,
            Color = new(1.0f, 0.9f, 0.78f), AmbientIntensity = 0.6f, AmbientColor = new(0.5f, 0.65f, 1.0f),
            RelightStrength = 0.9f, SunBoost = 0.8f, SunTint = new(1.0f, 0.92f, 0.8f), ShadowTint = new(0.68f, 0.78f, 1.08f),
            BloomIntensity = 0.2f,
        }),
    };
}
