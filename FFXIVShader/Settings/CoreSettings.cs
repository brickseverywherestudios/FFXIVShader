using System;

namespace FFXIVShader;

/// <summary>Our own renderer (Render/Core/CoreRenderer.cs). Few settings on purpose: docs/renderer-plan.md.</summary>
[Serializable]
public class CoreSettings
{
    /// <summary>Quality: light paths per pixel per frame (photo mode: four times as many).</summary>
    public int Paths = 1;
    /// <summary>How many surfaces a light path may visit.</summary>
    public int Bounces = 4;

    /// <summary>Real hair strands instead of the game's hair ribbons (test, docs/renderer-plan.md "Strand hair").</summary>
    public bool StrandHair = true;

    /// <summary>Test: grass in our 3D copy (shadows, reflections, bounced light). Off: its shapes are wrong (renderer-plan.md, milestone 5).
    /// A new name, so the "on" saved by the first version is not read back.</summary>
    public bool GrassCopy;

    /// <summary>Our own water instead of the game's (test, milestone 6).</summary>
    public bool OwnWater = true;

    // Debug tools, not saved.
    /// <summary>0 = the picture, 1 = before the clean-up, 2 = surface colours, 3 = directions, 4 = hair-edge layer, 5 = light only, 6 = hair strand direction, 7 = the character in our copy's colours.</summary>
    [NonSerialized] public int View;
    /// <summary>Test: light this place as if it had no sky (a dungeon).</summary>
    [NonSerialized] public bool TestNoSky;
    /// <summary>The black test: with all our lights off, every solid surface must be exactly black.</summary>
    [NonSerialized] public bool LightsOff;
    /// <summary>Take the game's water out of the picture (our own water replaces it, milestone 6).</summary>
    [NonSerialized] public bool HideGameWater;
}
