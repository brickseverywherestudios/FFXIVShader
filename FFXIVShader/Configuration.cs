using System;
using Dalamud.Configuration;

namespace FFXIVShader;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    /// <summary>Master switch: off = the game's own picture, untouched (for comparing). "/fxshader toggle".</summary>
    public bool MasterEnabled { get; set; } = true;

    /// <summary>Our own renderer (docs/renderer-plan.md).</summary>
    public CoreSettings Core { get; set; } = new();

    /// <summary>Open the debug window automatically when the plugin loads.</summary>
    public bool OpenDebugOnLoad { get; set; } = true;

    /// <summary>Our tonemap + colour grading replaces the game's.</summary>
    public bool ToneEnabled { get; set; } = false;
    public ToneSettings Tone { get; set; } = ToneSettings.Presets[0].Settings.Clone();

    public VolumetricSettings Volumetric { get; set; } = new();
    /// <summary>More light paths and finer clouds while the camera is still.</summary>
    public bool PhotoMode { get; set; } = false;
    /// <summary>Use the camera copied at the start of the game update (fixes flicker while turning).</summary>
    public bool CameraSnapshot { get; set; } = true;

    /// <summary>Put your own character (posed live) into our 3D copy of the world.</summary>
    public bool RtCharacter { get; set; } = true;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
