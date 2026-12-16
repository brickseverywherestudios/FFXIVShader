using System;

namespace FFXIVShader;

/// <summary>Our own renderer (Render/Core/CoreRenderer.cs). Few settings on purpose: docs/renderer-plan.md.</summary>
[Serializable]
public class CoreSettings
{
    /// <summary>Quality: light paths per pixel per frame (photo mode: four times as many).</summary>
    public int Paths = 2;
    /// <summary>How many surfaces a light path may visit.</summary>
    public int Bounces = 4;

    // Debug tools, not saved.
    /// <summary>0 = the picture, 1 = before the clean-up, 2 = surface colours, 3 = directions, 4 = hair-edge layer, 5 = light only.</summary>
    [NonSerialized] public int View;
    /// <summary>The black test: with all our lights off, every solid surface must be exactly black.</summary>
    [NonSerialized] public bool LightsOff;
}
