using System;

namespace FFXIVShader;

/// <summary>Ray-traced global illumination settings. Saved in the configuration.</summary>
[Serializable]
public class GiSettings
{
    public bool Enabled = false;
    /// <summary>
    /// Exposure-neutral mode (default): how strongly bounced light redistributes the game's lighting
    /// (brighter where more light bounces in, darker where occluded, tinted by bounce colour).
    /// </summary>
    public float Strength = 0.6f;
    /// <summary>Physically additive mode: scene + surface colour * bounced light. Doubles up with the game's own ambient.</summary>
    public bool Additive = false;
    public float AdditiveStrength = 0.15f;
    /// <summary>How much ray-traced ambient occlusion darkens the scene (0 = none).</summary>
    public float AoStrength = 0.5f;
    /// <summary>Ambient occlusion reach, in world units.</summary>
    public float AoRadius = 2.0f;
    /// <summary>How much of last frame's GI bounces again (multi-bounce). 0 = single bounce.</summary>
    public float Feedback = 0.4f;
    /// <summary>Frames blended together (more = smoother but slower to react to changes).</summary>
    public int MaxHistory = 32;
    /// <summary>How far GI rays travel, in world units.</summary>
    public float MaxDistance = 200f;
    public float SkyBrightness = 1.0f;
    public float SunStrength = 2.0f;
    public float AmbientStrength = 0.45f;
    public float LocalLightStrength = 1.0f;
    public float EmissiveStrength = 1.0f;
    public bool LightShadows = true;
}
