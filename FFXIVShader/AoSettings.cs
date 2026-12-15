using System;

namespace FFXIVShader;

/// <summary>Ambient occlusion settings. Saved in the plugin configuration.</summary>
[Serializable]
public class AoSettings
{
    public static readonly string[] TargetNames =
    {
        "Diffuse lighting only (recommended)",
        "Whole HDR scene (fallback)",
    };

    public bool Enabled = false;
    /// <summary>0 = multiply into LightDiffuse after opaque lighting; 1 = into the HDR scene before bloom.</summary>
    public int Target = 0;
    /// <summary>How far occlusion reaches, in world units (roughly metres / yalms).</summary>
    public float Radius = 1.2f;
    /// <summary>How dark occluded areas get (0 = off, 1 = normal, 2 = heavy).</summary>
    public float Strength = 1.0f;
    /// <summary>Quality: sampling directions per pixel.</summary>
    public int Directions = 6;
    /// <summary>Quality: steps along each direction.</summary>
    public int Steps = 5;
}
