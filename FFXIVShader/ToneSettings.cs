using System;
using System.Collections.Generic;
using System.Numerics;

namespace FFXIVShader;

/// <summary>Tonemapping and colour-grading settings. Saved in the plugin configuration.</summary>
[Serializable]
public class ToneSettings
{
    public static readonly string[] TonemapperNames = { "AgX (soft, natural)", "ACES (punchy, filmic)", "Hable (classic filmic)" };
    public static readonly string[] ModeNames = { "Grade the game's tonemap (recommended)", "Replace the game's tone curve (experimental)" };

    /// <summary>0 = keep the game's tone curve and auto-exposure, grade on top; 1 = our own tonemapper.</summary>
    public int Mode = 0;
    /// <summary>Only used when Mode = 1.</summary>
    public int Tonemapper = 0;

    /// <summary>In stops (EV): +1 doubles brightness.</summary>
    public float Exposure = 0f;
    public float Contrast = 1f;
    public float Saturation = 1f;
    /// <summary>Boosts dull colours more than already-vivid ones.</summary>
    public float Vibrance = 0f;
    /// <summary>-1 cool/blue .. +1 warm/orange.</summary>
    public float Temperature = 0f;
    /// <summary>-1 green .. +1 magenta.</summary>
    public float Tint = 0f;
    /// <summary>Colour pushed into the shadows; grey (0.5) = neutral.</summary>
    public Vector3 ShadowTint = new(0.5f, 0.5f, 0.5f);
    /// <summary>Colour pushed into the highlights; grey (0.5) = neutral.</summary>
    public Vector3 HighlightTint = new(0.5f, 0.5f, 0.5f);
    /// <summary>Midtone brightness; 1 = neutral, above 1 brightens.</summary>
    public float Midtones = 1f;
    public float Vignette = 0f;

    public ToneSettings Clone() => (ToneSettings)MemberwiseClone();

    public static readonly IReadOnlyList<(string Name, ToneSettings Settings)> Presets = new List<(string, ToneSettings)>
    {
        ("Natural filmic", new ToneSettings
        {
            Tonemapper = 0, Contrast = 1.05f, Saturation = 1.05f, Vibrance = 0.15f, Vignette = 0.15f,
        }),
        ("Vibrant shader pack", new ToneSettings
        {
            Tonemapper = 0, Exposure = 0.15f, Contrast = 1.15f, Saturation = 1.15f, Vibrance = 0.35f,
            Temperature = 0.1f, ShadowTint = new(0.47f, 0.49f, 0.54f), HighlightTint = new(0.54f, 0.52f, 0.47f),
            Vignette = 0.25f,
        }),
        ("Golden hour", new ToneSettings
        {
            Tonemapper = 2, Exposure = 0.1f, Contrast = 1.1f, Saturation = 1.1f, Vibrance = 0.25f,
            Temperature = 0.4f, Tint = 0.05f, ShadowTint = new(0.5f, 0.47f, 0.52f), HighlightTint = new(0.58f, 0.52f, 0.44f),
            Midtones = 1.05f, Vignette = 0.3f,
        }),
        ("Cinematic teal & orange", new ToneSettings
        {
            Tonemapper = 1, Contrast = 1.2f, Saturation = 0.95f, Vibrance = 0.1f,
            ShadowTint = new(0.44f, 0.5f, 0.56f), HighlightTint = new(0.57f, 0.52f, 0.45f), Vignette = 0.35f,
        }),
        ("Moody", new ToneSettings
        {
            Tonemapper = 0, Exposure = -0.35f, Contrast = 1.25f, Saturation = 0.8f, Temperature = -0.15f,
            ShadowTint = new(0.47f, 0.49f, 0.53f), Midtones = 0.95f, Vignette = 0.4f,
        }),
    };
}
