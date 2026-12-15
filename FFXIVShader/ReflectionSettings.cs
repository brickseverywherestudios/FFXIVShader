using System;

namespace FFXIVShader;

/// <summary>Ray-traced reflection settings. Saved in the configuration.</summary>
[Serializable]
public class ReflectionSettings
{
    public bool Enabled = false;
    /// <summary>Overall reflection strength (multiplies the Fresnel term).</summary>
    public float Strength = 1.0f;
    /// <summary>Reflectivity looking straight down (0.02 water/stone .. 0.2 polished).</summary>
    public float F0 = 0.04f;
    /// <summary>Only upward-facing surfaces reflect ("wet ground"); off = every surface.</summary>
    public bool FloorsOnly = true;
    /// <summary>How far reflection rays travel, in world units.</summary>
    public float MaxDistance = 400f;
    /// <summary>Sunlight on reflected things the game didn't render on screen (relative to the sky's brightness).</summary>
    public float SunStrength = 2.0f;
    /// <summary>Skylight on reflected things the game didn't render on screen.</summary>
    public float AmbientStrength = 0.45f;
    /// <summary>Brightness of reflected sky when that part of the sky isn't on screen.</summary>
    public float SkyBrightness = 1.0f;
    /// <summary>The game's lanterns/lamps lighting reflected things the game didn't render on screen.</summary>
    public float LocalLightStrength = 1.0f;
    /// <summary>Material glow (lantern glass, windows, crystals) in reflections.</summary>
    public float EmissiveStrength = 1.0f;
    /// <summary>Width of the screen-edge band where the game's colour fades into ours (fraction of the screen).</summary>
    public float SeamWidth = 0.08f;
    /// <summary>Match our shading's brightness to the game's automatically.</summary>
    public bool AutoMatch = true;
    /// <summary>Ray-traced shadows from the game's local lights.</summary>
    public bool LightShadows = true;
    /// <summary>Debug: ignore the game's on-screen colours and shade every reflection ourselves.</summary>
    [NonSerialized] public bool ForceTraced;
}
