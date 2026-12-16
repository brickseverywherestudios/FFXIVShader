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
    /// <summary>Bounce rays per pixel per frame: more = less noise/flicker when moving, slower.</summary>
    public int RaysPerPixel = 2;
    /// <summary>How far GI rays travel, in world units.</summary>
    public float MaxDistance = 200f;
    public float SkyBrightness = 1.0f;
    public float SunStrength = 2.0f;
    public float AmbientStrength = 0.45f;
    public float LocalLightStrength = 1.0f;
    public float EmissiveStrength = 1.0f;
    public bool LightShadows = true;

    // ---- Full relight: our lighting replaces the game's (see GiEffect.Relight) ----
    /// <summary>
    /// Light every surface with our sun, ray-traced sky + bounce light and the game's lamps, inside the game's
    /// own lighting buffer (before fog, transparency, bloom). Replaces the "Bounced light" composite.
    /// </summary>
    /// <summary>Sun brightness and colour from the sky model, the same as the path tracer (no jump when the camera
    /// stops); off = scaled from the game's own sun (SunToSky).</summary>
    public bool PhysicalSun = true;
    /// <summary>Lamps, torches and crystals cast ray-traced shadows: the game's own lamp light (measured from its
    /// lighting) is darkened where our rays find the lamp blocked; glowing surfaces keep it unchanged. Off = the
    /// game's lamp light as it is.</summary>
    public bool OurLamps = true;
    /// <summary>Under roofs, how much of the game's own ambient light stays (its stand-in for lamp light bounced
    /// around a room). 0 = only ours.</summary>
    public float IndoorFill = 1.0f;
    /// <summary>Also relight the see-through layer (soft hair edges, tail fur, leaf cards) with our light.</summary>
    public bool RelightSeeThrough = true;
    /// <summary>Dim our sky + bounce light so sunlit vs shaded matches the game's contrast (1 = fully, 0 = physical).</summary>
    public float MatchGameContrast = 1.0f;
    public bool Relight = true;
    /// <summary>0 = the game's lighting, 1 = fully ours.</summary>
    public float RelightStrength = 1.0f;
    /// <summary>How many times brighter direct sun is than the open sky's light (real clear day: about 5-8).</summary>
    public float SunToSky = 6.0f;
    /// <summary>Multiplier on our sun.</summary>
    public float RelightSun = 1.0f;
    /// <summary>How much of the game's sun colour to use: 0 = white sunlight, 1 = the game's (warm) colour.</summary>
    public float SunTint = 0.5f;
    /// <summary>Our sun's shine on surfaces (specular highlights and bright rims at grazing angles). 0 = none.</summary>
    public float Shine = 1.0f;
    /// <summary>Multiplier on our sky + bounce light (lower = deeper shade).</summary>
    public float RelightAmbient = 1.0f;
    /// <summary>Saturation of the sky + bounce light (blue sky in shade, warm bounce). 1 = as traced.</summary>
    public float RelightAmbientColour = 1.0f;
    /// <summary>Multiplier on the game's lamps, torches and crystals.</summary>
    public float RelightLamps = 1.0f;
    /// <summary>The game's lighting buffer already contains the surface colour (diffuse light x albedo).</summary>
    public bool LightingHasAlbedo = true;
    /// <summary>Debug view: 0 off, 1 sky + bounce only, 2 sun only, 3 lamps only, 4 reprojection check.</summary>
    [NonSerialized] public int RelightDebug = 0;
}
