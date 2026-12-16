using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using FFXIVShader.Render;

namespace FFXIVShader.Windows;

public sealed partial class DebugWindow : Window
{
    private readonly Plugin plugin;
    private string report = "";
    private DateTime reportTime = DateTime.MinValue;
    private List<RenderInfo.ViewableTarget> targets = new();
    private DateTime targetsTime = DateTime.MinValue;

    public DebugWindow(Plugin plugin) : base("FFXIV Shader: Debug###FFXIVShaderDebug")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(560, 450), MaximumSize = new Vector2(float.MaxValue) };
    }

    public override void OnClose() => plugin.Viewer.Enabled = false;

    public override void Draw()
    {
        // The viewer only renders while its tab is on screen.
        var viewerVisible = false;

        // Master switch, always on top: compare with the game's own picture.
        var master = plugin.Configuration.MasterEnabled;
        if (ImGui.Checkbox("FFXIV Shader ON (untick = the game's own lighting, to compare; also /fxshader toggle)", ref master))
        {
            plugin.Configuration.MasterEnabled = master;
            plugin.Configuration.Save();
        }
        DrawCore();

        using (var tabs = ImRaii.TabBar("tabs"))
        {
            if (tabs.Success)
            {
                using (var tab = ImRaii.TabItem("Look"))
                    if (tab.Success) DrawLook();
                using (var tab = ImRaii.TabItem("Diagnostics"))
                    if (tab.Success) DrawDiagnostics();
                using (var tab = ImRaii.TabItem("Texture viewer"))
                {
                    if (tab.Success)
                    {
                        viewerVisible = true;
                        DrawViewer();
                    }
                }
            }
        }

        plugin.Viewer.Enabled = viewerVisible;
    }

    private void DrawLook()
    {
        var photo = PhotoMode.Enabled;
        if (ImGui.Checkbox("Photo mode: four times the light paths while the camera is still", ref photo))
        {
            PhotoMode.Enabled = photo;
            plugin.Configuration.PhotoMode = photo;
            plugin.Configuration.Save();
        }
        ImGui.SameLine();
        ImGui.TextDisabled(!PhotoMode.Enabled ? "" : PhotoMode.Active
            ? "active"
            : "waiting for the camera to stop");
        ImGui.Separator();
        DrawVolumetric();
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        DrawTone();
    }

    private void DrawCharacterToggle(string id)
    {
        var on = plugin.Scene.IncludeCharacter;
        if (ImGui.Checkbox($"Include my character in the 3D copy (its shadow and reflection)##{id}", ref on))
        {
            plugin.Scene.IncludeCharacter = on;
            plugin.Configuration.RtCharacter = on;
            plugin.Configuration.Save();
        }
        ImGui.TextDisabled(plugin.Scene.CharacterStatus);
    }

    private void DrawVolumetric()
    {
        var cfg = plugin.Configuration;
        var vol = plugin.Volumetric;
        var s = cfg.Volumetric;
        const float w = 280;

        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "Atmosphere");
        ImGui.TextWrapped("Physical sky, volumetric clouds with god rays, light shafts, and air that fades the distance " +
                          "into the sky's colour. Built for screenshots, not FPS.");

        if (ImGui.Checkbox("Enable##vol", ref s.Enabled)) cfg.Save();
        ImGui.SameLine();
        ImGui.TextDisabled($"{vol.Status}  (sun cascades: {vol.Sun.CascadesLastFrame}/5)");

        ImGui.Text("Preset:");
        foreach (var (name, preset) in VolumetricSettings.Presets)
        {
            ImGui.SameLine();
            if (ImGui.Button(name + "##volpreset"))
            {
                var bias = s.ShadowBias;
                s = preset.Clone();
                s.ShadowBias = bias;
                cfg.Volumetric = s;
                vol.Settings = s;
                cfg.Save();
            }
        }

        ImGui.SetNextItemOpen(true, ImGuiCond.Once);
        if (ImGui.TreeNode("Sky & volumetric clouds##vol"))
        {
            if (ImGui.Checkbox("Volumetric clouds##vol", ref s.CloudsEnabled)) cfg.Save();
            ImGui.SameLine();
            if (ImGui.Checkbox("Physical sky (daytime)##vol", ref s.SkyEnabled)) cfg.Save();
            ImGui.TextDisabled("Clouds and sky need the sun (outdoors). The first second after loading builds the cloud noise.");
            if (ImGui.Checkbox("Clouds follow the game's weather##cl", ref s.CloudsFollowWeather)) cfg.Save();
            if (s.CloudsFollowWeather)
            {
                ImGui.TextDisabled(vol.Weather.Status);
                Slider("Cloud amount (1 = normal for the weather)##cl", ref s.CloudAmount, 0f, 2f, w, cfg);
            }
            else
            {
                ImGui.Text("Look:");
                foreach (var (name, look) in WeatherClouds.ManualLooks)
                {
                    ImGui.SameLine();
                    if (ImGui.Button(name + "##clouds"))
                    {
                        s.CloudsEnabled = true;
                        s.CloudCoverage = look.Coverage; s.CloudDensity = look.Density;
                        s.CloudThickness = look.Thickness; s.CloudShadow = look.Shadow;
                        cfg.Save();
                    }
                }
                Slider("Coverage##cl", ref s.CloudCoverage, 0f, 1f, w, cfg);
                ImGui.SetNextItemWidth(w);
                ImGui.SliderFloat("Thickness inside clouds##cl", ref s.CloudDensity, 0.002f, 0.2f, "%.3f", ImGuiSliderFlags.Logarithmic);
                SaveWhenDone(cfg);
                Slider("Layer depth##cl", ref s.CloudThickness, 100f, 2500f, w, cfg);
                Slider("Cloud shadows on the ground##cl", ref s.CloudShadow, 0f, 1f, w, cfg);
            }
            Slider("Cloud base (above camera)##cl", ref s.CloudBottom, -200f, 2000f, w, cfg);
            Slider("Cloud size##cl", ref s.CloudScale, 500f, 10000f, w, cfg);
            Slider("Sunlight on clouds##cl", ref s.CloudSunLight, 0f, 4f, w, cfg);
            Slider("Skylight on clouds##cl", ref s.CloudAmbient, 0f, 3f, w, cfg);
            ImGui.SetNextItemWidth(w);
            ImGui.SliderFloat("God-ray haze (air below the clouds)##cl", ref s.RayHaze, 0f, 0.002f, "%.5f", ImGuiSliderFlags.Logarithmic);
            SaveWhenDone(cfg);
            Slider("God-ray brightness##cl", ref s.SunRays, 0f, 5f, w, cfg);
            Slider("God-ray haze height##cl", ref s.RayHazeHeight, 100f, 4000f, w, cfg);
            Slider("Fade towards the horizon##cl", ref s.CloudFade, 2000f, 40000f, w, cfg);
            Slider("Wind speed##cl", ref s.WindSpeed, 0f, 100f, w, cfg);
            Slider("Wind direction##cl", ref s.WindDirection, 0f, 360f, w, cfg);
            ImGui.SetNextItemWidth(w);
            ImGui.SliderInt("Cloud quality (steps)##cl", ref s.CloudSteps, 16, 192);
            SaveWhenDone(cfg);
            Slider("Our sky vs the game's##sky", ref s.SkyMix, 0f, 1f, w, cfg);
            Slider("Sun disk##sky", ref s.SunDisk, 0f, 4f, w, cfg);
            ImGui.TreePop();
        }

        if (ImGui.Checkbox("Real air: distance fades into the sky's colour (not a fixed haze)##vol", ref s.RealAir)) cfg.Save();
        if (s.RealAir)
        {
            ImGui.SetNextItemWidth(w);
            ImGui.SliderFloat("Air thickness (clear .. hazy)##vol", ref s.AirDensity, 0.0001f, 0.01f, "%.5f", ImGuiSliderFlags.Logarithmic);
            SaveWhenDone(cfg);
        }
        if (ImGui.TreeNode("Haze##vol"))
        {
            ImGui.SetNextItemWidth(w);
            ImGui.SliderFloat("Thickness##vol", ref s.Density, 0.0005f, 0.1f, "%.4f", ImGuiSliderFlags.Logarithmic);
            SaveWhenDone(cfg);
            Slider("Thins with height##vol", ref s.HeightFalloff, 0f, 0.1f, w, cfg);
            Slider("Camera height above haze##vol", ref s.HeightOffset, -50f, 100f, w, cfg);
            Slider("Glow around the sun##vol", ref s.Anisotropy, 0f, 0.95f, w, cfg);
            Slider("Sunlight in haze##vol", ref s.Intensity, 0f, 6f, w, cfg);
            ImGui.SetNextItemWidth(w);
            ImGui.ColorEdit3("Sunlight colour##vol", ref s.Color);
            SaveWhenDone(cfg);
            Slider("Skylight in haze##vol", ref s.AmbientIntensity, 0f, 4f, w, cfg);
            ImGui.SetNextItemWidth(w);
            ImGui.ColorEdit3("Skylight colour##vol", ref s.AmbientColor);
            SaveWhenDone(cfg);
            Slider("Light shaft range##vol", ref s.MaxDistance, 20f, 300f, w, cfg);
            ImGui.SetNextItemWidth(w);
            ImGui.SliderInt("Light shaft quality##vol", ref s.Steps, 8, 96);
            SaveWhenDone(cfg);
            ImGui.TreePop();
        }

    }

    private void DrawTone()
    {
        var cfg = plugin.Configuration;
        var tone = plugin.ToneMap;
        var s = cfg.Tone;

        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "Tonemapping & colour grading");
        ImGui.TextWrapped("Replaces the game's own tonemap (how bright HDR light becomes screen colour). " +
                          "Runs before the UI, so the UI keeps its normal colours.");
        ImGui.Spacing();

        var enabled = tone.Enabled;
        if (ImGui.Checkbox("Enable", ref enabled))
        {
            tone.Enabled = enabled;
            cfg.ToneEnabled = enabled;
            cfg.Save();
        }
        ImGui.SameLine();
        ImGui.TextDisabled(tone.Status);

        var split = tone.Split > 0;
        if (ImGui.Checkbox("Compare: left side = game's original", ref split))
            tone.Split = split ? 0.5f : 0f;

        if (ImGui.Button("One click: cinematic camera (film curve, auto exposure, bloom, depth of field)"))
        {
            s = ToneSettings.Presets.First(x => x.Name == "Cinematic (FF-style)").Settings.Clone();
            cfg.Tone = s;
            tone.Settings = s;
            tone.Enabled = true;
            cfg.ToneEnabled = true;
            cfg.Save();
        }

        ImGui.Separator();
        ImGui.Text("Preset:");
        foreach (var (name, preset) in ToneSettings.Presets)
        {
            ImGui.SameLine();
            if (ImGui.Button(name))
            {
                // Keep the mode: presets describe a look, not which pipeline to use (except the cinematic one).
                var mode = s.Mode;
                s = preset.Clone();
                if (preset.Mode != 2) s.Mode = mode;
                cfg.Tone = s;
                tone.Settings = s;
                cfg.Save();
            }
        }

        ImGui.Spacing();
        const float w = 280;
        ImGui.SetNextItemWidth(w);
        ImGui.Combo("Mode", ref s.Mode, ToneSettings.ModeNames, ToneSettings.ModeNames.Length);
        SaveWhenDone(cfg);
        if (s.Mode == 2 && ImGui.Checkbox("Use our own film curve, exposure and bloom (off = the game's)##cine", ref s.CinematicOwnCurve)) cfg.Save();
        if (s.Mode == 1 || (s.Mode == 2 && s.CinematicOwnCurve))
        {
            ImGui.SetNextItemWidth(w);
            ImGui.Combo("Tonemapper", ref s.Tonemapper, ToneSettings.TonemapperNames, ToneSettings.TonemapperNames.Length);
            SaveWhenDone(cfg);
            if (s.Mode == 1) ImGui.TextDisabled("Exposure is manual in this mode: the game's auto-exposure isn't applied yet.");
        }
        if (s.Mode == 2)
        {
            if (s.CinematicOwnCurve)
            {
                if (ImGui.Checkbox("Auto exposure##cine", ref s.AutoExposure)) cfg.Save();
                if (s.AutoExposure) Slider("Exposure adapt speed##cine", ref s.AdaptSpeed, 0.005f, 0.2f, w, cfg);
                Slider("Bloom (soft glow)##cine", ref s.Bloom, 0f, 0.5f, w, cfg);
            }
            Slider("Film grain##cine", ref s.Grain, 0f, 0.1f, w, cfg);
            Slider("Lens colour fringing##cine", ref s.Aberration, 0f, 3f, w, cfg);
            if (ImGui.Checkbox("Depth of field (blur away from the focus)##cine", ref s.DepthOfField)) cfg.Save();
            if (s.DepthOfField)
            {
                ImGui.Indent();
                Slider("Blur strength (aperture)##cine", ref s.DofStrength, 0f, 5f, w, cfg);
                Slider("Largest blur (pixels)##cine", ref s.DofMaxBlur, 2f, 40f, w, cfg);
                Slider("Bokeh (bright round lights)##cine", ref s.Bokeh, 0f, 3f, w, cfg);
                ImGui.SetNextItemWidth(w);
                if (ImGui.Combo("Focus on##cine", ref s.DofFocusMode, ToneSettings.FocusModeNames, ToneSettings.FocusModeNames.Length)) cfg.Save();
                if (s.DofFocusMode == 2) Slider("Focus distance (world units)##cine", ref s.DofFocus, 0.5f, 200f, w, cfg);
                ImGui.Unindent();
            }
        }
        Slider("Exposure (stops)", ref s.Exposure, -3f, 3f, w, cfg);
        Slider("Contrast", ref s.Contrast, 0.5f, 2f, w, cfg);
        Slider("Midtones", ref s.Midtones, 0.5f, 2f, w, cfg);
        Slider("Saturation", ref s.Saturation, 0f, 2f, w, cfg);
        Slider("Vibrance", ref s.Vibrance, -1f, 1f, w, cfg);
        Slider("Temperature (cool / warm)", ref s.Temperature, -1f, 1f, w, cfg);
        Slider("Tint (green / magenta)", ref s.Tint, -1f, 1f, w, cfg);
        ImGui.SetNextItemWidth(w);
        ImGui.ColorEdit3("Shadow tint (grey = none)", ref s.ShadowTint);
        SaveWhenDone(cfg);
        ImGui.SetNextItemWidth(w);
        ImGui.ColorEdit3("Highlight tint (grey = none)", ref s.HighlightTint);
        SaveWhenDone(cfg);
        Slider("Vignette", ref s.Vignette, 0f, 1f, w, cfg);

    }

    private static void Slider(string label, ref float value, float min, float max, float width, Configuration cfg)
    {
        ImGui.SetNextItemWidth(width);
        ImGui.SliderFloat(label, ref value, min, max, "%.2f");
        SaveWhenDone(cfg);
    }

    /// <summary>Save once the user lets go of the control just edited (not on every drag step).</summary>
    private static void SaveWhenDone(Configuration cfg)
    {
        if (ImGui.IsItemDeactivatedAfterEdit()) cfg.Save();
    }
}
