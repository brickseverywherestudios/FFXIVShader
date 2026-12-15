using System;
using Dalamud.Configuration;

namespace FFXIVShader;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    /// <summary>Open the debug window automatically when the plugin loads.</summary>
    public bool OpenDebugOnLoad { get; set; } = true;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
