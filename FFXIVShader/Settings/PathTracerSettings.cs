using System;

namespace FFXIVShader;

/// <summary>The path tracer (Phase 1: reference picture while the camera is still). Saved in the configuration.</summary>
[Serializable]
public class PathTracerSettings
{
    public bool Enabled = false;
    /// <summary>Phase 3: keep tracing while the camera moves (each pixel follows its surface; shorter history).</summary>
    public bool WhileMoving = true;
    /// <summary>Frames of history while moving: more = cleaner but slower to react to changing light.</summary>
    public int MovingFrames = 24;
    /// <summary>Phase 3: blur the grain of short histories (just-uncovered pixels, a moving camera) along surfaces.</summary>
    public bool Denoise = true;
    /// <summary>Shadows of other players and NPCs (not in our 3D copy): the game's own shadow where a sun ray
    /// passes through one of them.</summary>
    public bool OtherCharacterShadows = true;
    /// <summary>How many times light may bounce between surfaces (1 = straight from the sky and sun only).</summary>
    public int Bounces = 4;
    /// <summary>Light paths per pixel per frame (more = cleaner sooner, slower).</summary>
    public int SamplesPerFrame = 1;
    /// <summary>Frames to average at most (older frames fade out, so slow changes like the sun's movement follow).</summary>
    public int MaxFrames = 2048;
    /// <summary>Apparent size of the sun (radius, degrees): larger = softer shadows.</summary>
    public float SunSize = 0.5f;
    /// <summary>The game's lamps in bounced light.</summary>
    public float LampStrength = 1f;
    /// <summary>Glowing materials (lantern glass, crystals) in bounced light.</summary>
    public float GlowStrength = 1f;
    /// <summary>Shine (reflections and highlights) on the visible surfaces.</summary>
    public float ShineStrength = 1f;
    /// <summary>Your character shadows itself (arms on the body, hair on the neck).</summary>
    public bool CharacterSelfShadow = true;
    /// <summary>Debug: 0 = normal, 1 = the sky map in each surface's direction, 2 = the sun light on each surface.</summary>
    [NonSerialized] public int DebugView;
}
