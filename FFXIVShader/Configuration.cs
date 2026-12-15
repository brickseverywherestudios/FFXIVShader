using System;
using Dalamud.Configuration;

namespace FFXIVShader;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    /// <summary>Open the debug window automatically when the plugin loads.</summary>
    public bool OpenDebugOnLoad { get; set; } = true;

    /// <summary>Our tonemap + colour grading replaces the game's.</summary>
    public bool ToneEnabled { get; set; } = false;
    public ToneSettings Tone { get; set; } = ToneSettings.Presets[1].Settings.Clone();

    public AoSettings Ao { get; set; } = new();
    public VolumetricSettings Volumetric { get; set; } = new();
    public ReflectionSettings Reflections { get; set; } = new();
    public GiSettings Gi { get; set; } = new();
    public RtShadowSettings RtShadows { get; set; } = new();
    /// <summary>Accumulate for a clean, maximum-quality image while the camera is still.</summary>
    public bool PhotoMode { get; set; } = false;

    /// <summary>Put your own character (posed live) into the ray-traced scene: reflections and GI.</summary>
    public bool RtCharacter { get; set; } = true;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
