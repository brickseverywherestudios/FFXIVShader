using System;

namespace FFXIVShader;

/// <summary>Ray-traced sun shadow settings. Saved in the configuration.</summary>
[Serializable]
public class RtShadowSettings
{
    public bool Enabled = false;
    /// <summary>Apparent size of the sun in degrees (radius): larger = softer shadows further from the caster.</summary>
    public float Softness = 0.5f;
    /// <summary>1 = our shadows replace the game's; 0 = the game's only.</summary>
    public float Strength = 1.0f;
    /// <summary>Also keep the game's shadows (other players, NPCs, moving props are only in the game's).</summary>
    public bool KeepGameShadows = false;
    /// <summary>How far shadow rays reach (world units).</summary>
    public float MaxDistance = 3000f;
    /// <summary>Temporal smoothing: frames blended (more = smoother penumbras, slower to follow movement).</summary>
    public int Smoothing = 6;
    /// <summary>Shadow rays per pixel per frame: more = smoother soft edges and less flicker when moving.</summary>
    public int RaysPerPixel = 4;
}
