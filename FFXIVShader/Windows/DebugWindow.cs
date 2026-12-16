using System.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using FFXIVShader.Render;

namespace FFXIVShader.Windows;

public sealed class DebugWindow : Window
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

        using (var tabs = ImRaii.TabBar("tabs"))
        {
            if (tabs.Success)
            {
                using (var tab = ImRaii.TabItem("Shader pack"))
                    if (tab.Success) DrawShaderPack();
                using (var tab = ImRaii.TabItem("Overview"))
                    if (tab.Success) DrawOverview();
                using (var tab = ImRaii.TabItem("Effects"))
                    if (tab.Success) DrawEffects();
                using (var tab = ImRaii.TabItem("DX12 ray tracing"))
                    if (tab.Success) DrawRayTracing();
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

    private void DrawOverview()
    {
        var rec = plugin.Recorder;
        ImGui.TextWrapped($"Hooks: {rec.HookStatus}");
        ImGui.Text($"Frames seen: {rec.FramesSeen}   Render-target switches last frame: {rec.SetTargetsLastFrame}");

        ImGui.Separator();
        if (ImGui.Button("Capture one frame's pass list"))
            rec.Arm();
        ImGui.SameLine();
        ImGui.Text(rec.CaptureStatus);
        if (rec.LastCapturePath is { } path)
        {
            ImGui.TextWrapped(path);
            if (ImGui.Button("Open capture file"))
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }

        var openOnLoad = plugin.Configuration.OpenDebugOnLoad;
        if (ImGui.Checkbox("Open this window when the plugin loads", ref openOnLoad))
        {
            plugin.Configuration.OpenDebugOnLoad = openOnLoad;
            plugin.Configuration.Save();
        }

        ImGui.Separator();
        if ((DateTime.Now - reportTime).TotalMilliseconds > 500)
        {
            try { report = RenderInfo.BuildReport(); }
            catch (Exception e) { report = "Report failed: " + e; }
            reportTime = DateTime.Now;
        }
        if (ImGui.Button("Copy report to clipboard"))
            ImGui.SetClipboardText(report);

        using var child = ImRaii.Child("report", Vector2.Zero, true, ImGuiWindowFlags.HorizontalScrollbar);
        if (child.Success)
            ImGui.TextUnformatted(report);
    }

    private void DrawShaderPack()
    {
        if (ImGui.Button("One click: golden hour look"))
        {
            // Everything on, tuned for the dramatic screenshot look.
            var cfg = plugin.Configuration;
            var vol = VolumetricSettings.Presets[0].Settings.Clone();
            vol.ShadowBias = cfg.Volumetric.ShadowBias;
            cfg.Volumetric = vol;
            plugin.Volumetric.Settings = vol;

            var tone = ToneSettings.Presets.First(x => x.Name == "Golden hour").Settings.Clone();
            tone.Mode = 0;                                       // grade the game's own tonemap
            cfg.Tone = tone;
            plugin.ToneMap.Settings = tone;
            cfg.ToneEnabled = true;
            plugin.ToneMap.Enabled = true;

            cfg.Ao.Enabled = true;
            cfg.Ao.Strength = Math.Max(cfg.Ao.Strength, 1.5f);
            cfg.Save();
        }
        ImGui.SameLine();
        ImGui.TextDisabled("(atmosphere + golden grade + stronger AO)");
        ImGui.Separator();
        ImGui.Spacing();

        var photo = PhotoMode.Enabled;
        if (ImGui.Checkbox("Photo mode: maximum quality while the camera is still", ref photo))
        {
            PhotoMode.Enabled = photo;
            plugin.Configuration.PhotoMode = photo;
            plugin.Configuration.Save();
        }
        ImGui.SameLine();
        ImGui.TextDisabled(!PhotoMode.Enabled ? "" : PhotoMode.Active
            ? $"accumulating: {PhotoMode.StillFrames} frames{(PhotoMode.StillFrames >= 256 ? " (clean: take the screenshot)" : "")}"
            : "waiting for the camera to stop");
        var snap = RenderInfo.UseCameraSnapshot;
        if (ImGui.Checkbox("Camera timing fix (use the game-update camera, not the live one)", ref snap))
        {
            RenderInfo.UseCameraSnapshot = snap;
            plugin.Configuration.CameraSnapshot = snap;
            plugin.Configuration.Save();
        }
        ImGui.TextDisabled("If ray-traced effects flicker dark while turning the camera, compare this on and off.");
        ImGui.Separator();
        DrawRtShadows();
        ImGui.Separator();
        DrawGi();
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        DrawReflections();
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        DrawVolumetric();
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        DrawAo();
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        DrawTone();
    }

    private void DrawRtShadows()
    {
        var cfg = plugin.Configuration;
        var s = cfg.RtShadows;
        const float w = 280;
        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "Ray-traced sun shadows (DX12)");
        ImGui.TextWrapped("Replaces the game's blurry shadow maps with traced shadows: sharp where things touch, softer " +
                          "further from the caster, reaching to the horizon. The game's own lighting uses them.");
        if (ImGui.Checkbox("Enable##rts", ref s.Enabled)) cfg.Save();
        ImGui.SameLine();
        ImGui.TextDisabled(plugin.RtShadows.Status);
        Slider("Softness (sun size, degrees)##rts", ref s.Softness, 0.05f, 3f, w, cfg);
        Slider("Strength (0 = game's shadows)##rts", ref s.Strength, 0f, 1f, w, cfg);
        if (ImGui.Checkbox("Also keep the game's shadows (other players, NPCs)##rts", ref s.KeepGameShadows)) cfg.Save();
        Slider("Shadow reach (world units)##rts", ref s.MaxDistance, 100f, 6000f, w, cfg);
        ImGui.SetNextItemWidth(w);
        ImGui.SliderInt("Smoothing (frames)##rts", ref s.Smoothing, 1, 32);
        SaveWhenDone(cfg);
        ImGui.SetNextItemWidth(w);
        ImGui.SliderInt("Rays per pixel##rts", ref s.RaysPerPixel, 1, 16);
        SaveWhenDone(cfg);
    }

    private void DrawGi()
    {
        var cfg = plugin.Configuration;
        var gi = plugin.Gi;
        var s = cfg.Gi;
        const float w = 280;

        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "Ray-traced global illumination (DX12)");
        ImGui.TextWrapped("Light bouncing between surfaces: coloured light bleeding onto nearby walls, interiors filled by " +
                          "bounced sunlight and lantern light, and ray-traced ambient occlusion. Builds up over a few frames.");
        if (ImGui.Checkbox("Enable##gi", ref s.Enabled)) cfg.Save();
        ImGui.SameLine();
        if (ImGui.Button("Reset to defaults##gi"))
        {
            s = new GiSettings { Enabled = s.Enabled };
            cfg.Gi = s;
            gi.Settings = s;
            cfg.Save();
        }
        ImGui.SameLine();
        ImGui.TextDisabled(gi.Status);

        if (ImGui.Checkbox("Replace the game's lighting with ours (sun, ray-traced sky + bounce, lamps)##gi", ref s.Relight)) cfg.Save();
        if (s.Relight)
        {
            ImGui.Indent();
            ImGui.TextDisabled(gi.RelightStatus);
            Slider("Our lighting (0 = the game's, 1 = ours)##gi", ref s.RelightStrength, 0f, 1f, w, cfg);
            Slider("Sun vs shade contrast (sun x times the sky)##gi", ref s.SunToSky, 1f, 15f, w, cfg);
            Slider("Sun##gi", ref s.RelightSun, 0f, 3f, w, cfg);
            Slider("Sun colour (0 = white, 1 = the game's warm tint)##gi", ref s.SunTint, 0f, 1.5f, w, cfg);
            Slider("Sun shine on surfaces (highlights, rims)##gi", ref s.Shine, 0f, 3f, w, cfg);
            Slider("Sky + bounce light##gi", ref s.RelightAmbient, 0f, 3f, w, cfg);
            Slider("Sky/bounce colour strength##gi", ref s.RelightAmbientColour, 0f, 3f, w, cfg);
            Slider("Lamps, torches, crystals##gi", ref s.RelightLamps, 0f, 3f, w, cfg);
            if (ImGui.TreeNode("Relight debug##gi"))
            {
                if (ImGui.Checkbox("The game's lighting buffer includes surface colour##gi", ref s.LightingHasAlbedo)) cfg.Save();
                ImGui.SetNextItemWidth(w);
                var views = new[] { "Off", "Sky + bounce light only", "Sun only", "Lamps only", "Re-projection (green = ok, red = fallback)" };
                ImGui.Combo("View##relightdbg", ref s.RelightDebug, views, views.Length);
                ImGui.TreePop();
            }
            ImGui.Unindent();
        }
        else
        {
            if (s.Additive) Slider("Bounced light (additive)##gi", ref s.AdditiveStrength, 0f, 2f, w, cfg);
            else Slider("Bounced light##gi", ref s.Strength, 0f, 2f, w, cfg);
            if (ImGui.Checkbox("Physically additive (brighter; doubles up with the game's own ambient light)##gi", ref s.Additive)) cfg.Save();
            Slider("Ambient occlusion##gi", ref s.AoStrength, 0f, 1f, w, cfg);
        }
        Slider("AO reach (world units)##gi", ref s.AoRadius, 0.2f, 10f, w, cfg);
        Slider("Multi-bounce (feedback)##gi", ref s.Feedback, 0f, 0.95f, w, cfg);
        ImGui.SetNextItemWidth(w);
        ImGui.SliderInt("Smoothing (frames)##gi", ref s.MaxHistory, 1, 128);
        SaveWhenDone(cfg);
        ImGui.SetNextItemWidth(w);
        ImGui.SliderInt("Rays per pixel##gi", ref s.RaysPerPixel, 1, 8);
        SaveWhenDone(cfg);
        DrawCharacterToggle("gi");
        if (ImGui.TreeNode("Lighting of hidden surfaces##gi"))
        {
            Slider("Sky##gi", ref s.SkyBrightness, 0f, 3f, w, cfg);
            Slider("Sun##gi", ref s.SunStrength, 0f, 6f, w, cfg);
            Slider("Ambient##gi", ref s.AmbientStrength, 0f, 2f, w, cfg);
            Slider("Game lights##gi", ref s.LocalLightStrength, 0f, 4f, w, cfg);
            Slider("Glow##gi", ref s.EmissiveStrength, 0f, 4f, w, cfg);
            if (ImGui.Checkbox("Shadows from the game's lights##gi", ref s.LightShadows)) cfg.Save();
            Slider("Ray length##gi", ref s.MaxDistance, 20f, 1000f, w, cfg);
            ImGui.TreePop();
        }
    }

    private void DrawReflections()
    {
        var cfg = plugin.Configuration;
        var refl = plugin.Reflection;
        var s = cfg.Reflections;
        const float w = 280;

        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "Ray-traced reflections (DX12)");
        ImGui.TextWrapped("Mirror reflections traced against a 3D copy of the scenery, so they include things off-screen " +
                          "and behind you. Characters, effects and leaf cut-outs aren't in the 3D copy yet.");
        if (ImGui.Checkbox("Enable##refl", ref s.Enabled)) cfg.Save();
        ImGui.SameLine();
        ImGui.TextDisabled(refl.Status);
        if (ImGui.Checkbox("Wet ground only (upward-facing surfaces)##refl", ref s.FloorsOnly)) cfg.Save();
        Slider("Strength##refl", ref s.Strength, 0f, 3f, w, cfg);
        Slider("Base reflectivity (F0)##refl", ref s.F0, 0f, 0.5f, w, cfg);
        Slider("Sunlight on hidden reflections##refl", ref s.SunStrength, 0f, 6f, w, cfg);
        Slider("Skylight on hidden reflections##refl", ref s.AmbientStrength, 0f, 2f, w, cfg);
        Slider("Sky brightness##refl", ref s.SkyBrightness, 0f, 3f, w, cfg);
        Slider("Game lights on hidden reflections##refl", ref s.LocalLightStrength, 0f, 4f, w, cfg);
        Slider("Glow (lanterns, windows)##refl", ref s.EmissiveStrength, 0f, 4f, w, cfg);
        Slider("Screen-edge blend width##refl", ref s.SeamWidth, 0f, 0.3f, w, cfg);
        if (ImGui.Checkbox("Match our brightness to the game's automatically##refl", ref s.AutoMatch)) cfg.Save();
        if (ImGui.Checkbox("Shadows from the game's lights##refl", ref s.LightShadows)) cfg.Save();
        ImGui.Checkbox("Debug: ray-traced shading everywhere (ignore the game's on-screen colours)##refl", ref s.ForceTraced);
        ImGui.TextDisabled($"Local lights nearby: {plugin.Reflection.Lights.Lights.Length} (of {plugin.Reflection.Lights.SceneLightCount} in the scene)");
        Slider("Ray length##refl", ref s.MaxDistance, 20f, 1000f, w, cfg);
        DrawCharacterToggle("refl");
        ImGui.Separator();
        ImGui.Text("Glossy reflections (PBR)");
        if (ImGui.Checkbox("Glossy: blurred reflections on rough surfaces##refl", ref s.Glossy)) cfg.Save();
        ImGui.SetNextItemWidth(w);
        if (ImGui.Combo("Roughness from gBuffers[1]##refl", ref s.RoughnessChannel, new[] { "Red", "Green", "Blue", "Alpha" }, 4)) cfg.Save();
        if (ImGui.Checkbox("Invert roughness##refl", ref s.InvertRoughness)) cfg.Save();
        Slider("Roughness scale##refl", ref s.RoughnessScale, 0f, 2f, w, cfg);
        ImGui.Checkbox("Debug: show the roughness used (dark = mirror, bright = rough)##refl", ref s.DebugRoughness);
        ImGui.Checkbox("Debug: tint detected water magenta##refl", ref s.DebugWater);
        ImGui.Separator();
        ImGui.Text("Water & rain");
        Slider("Water reflections##refl", ref s.WaterStrength, 0f, 4f, w, cfg);
        if (ImGui.Checkbox("Ground gets wet when it rains##refl", ref s.WetWhenRaining)) cfg.Save();
        Slider("Wet ground (manual, for screenshots)##refl", ref s.ManualWetness, 0f, 1f, w, cfg);
        Slider("Puddles##refl", ref s.PuddleAmount, 0f, 1f, w, cfg);
        ImGui.TextDisabled($"Rain now: {plugin.Reflection.RainNow:0.00}   wetness: {plugin.Reflection.Wetness:0.00}  (needs reflections on; recapture the world to find water)");
        ImGui.Separator();
        if (ImGui.Button("Recapture world##refl")) plugin.RayTest.Capture.Requested = true;
        ImGui.SameLine();
        ImGui.TextDisabled("(captured automatically on enable and zone change; recapture after walking far)");
        ImGui.TextWrapped(plugin.RayTest.Capture.Status);
    }

    private void DrawCharacterToggle(string id)
    {
        var on = plugin.RayTest.IncludeCharacter;
        if (ImGui.Checkbox($"Include my character (reflections, GI, shadows)##{id}", ref on))
        {
            plugin.RayTest.IncludeCharacter = on;
            plugin.Configuration.RtCharacter = on;
            plugin.Configuration.Save();
        }
        ImGui.TextDisabled(plugin.RayTest.CharacterStatus);
    }

    private void DrawVolumetric()
    {
        var cfg = plugin.Configuration;
        var vol = plugin.Volumetric;
        var s = cfg.Volumetric;
        const float w = 280;

        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "Atmosphere");
        ImGui.TextWrapped("Sun-coloured haze over the whole view distance, light shafts through the game's own sun shadows, " +
                          "warm sunlight / cool shade relighting, and a wide bloom. Built for screenshots, not FPS.");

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
            ImGui.Text("Weather:");
            foreach (var (name, cov, dens, thick, sh) in new[]
                     {
                         ("Clear", 0.15f, 0.02f, 400f, 0.3f), ("Fair", 0.42f, 0.03f, 600f, 0.5f),
                         ("Dramatic", 0.58f, 0.045f, 1100f, 0.65f), ("Overcast", 0.9f, 0.05f, 900f, 0.75f),
                     })
            {
                ImGui.SameLine();
                if (ImGui.Button(name + "##clouds"))
                {
                    s.CloudsEnabled = true;
                    s.CloudCoverage = cov; s.CloudDensity = dens; s.CloudThickness = thick; s.CloudShadow = sh;
                    cfg.Save();
                }
            }
            Slider("Coverage##cl", ref s.CloudCoverage, 0f, 1f, w, cfg);
            ImGui.SetNextItemWidth(w);
            ImGui.SliderFloat("Thickness inside clouds##cl", ref s.CloudDensity, 0.002f, 0.2f, "%.3f", ImGuiSliderFlags.Logarithmic);
            SaveWhenDone(cfg);
            Slider("Cloud base (above camera)##cl", ref s.CloudBottom, -200f, 2000f, w, cfg);
            Slider("Layer depth##cl", ref s.CloudThickness, 100f, 2500f, w, cfg);
            Slider("Cloud size##cl", ref s.CloudScale, 500f, 10000f, w, cfg);
            Slider("Sunlight on clouds##cl", ref s.CloudSunLight, 0f, 4f, w, cfg);
            Slider("Skylight on clouds##cl", ref s.CloudAmbient, 0f, 3f, w, cfg);
            Slider("Cloud shadows on the ground##cl", ref s.CloudShadow, 0f, 1f, w, cfg);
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
            ImGui.TextWrapped("Finding the real sun: point the camera straight at the sun or moon (in the exact middle of the " +
                              "screen), then save. Do it a few times at different in-game times.");
            if (ImGui.Button("Save sky data (camera on the sun/moon)##sky")) plugin.SkyDump.Requested = true;
            ImGui.SameLine();
            ImGui.TextDisabled(plugin.SkyDump.Status);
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

        if (ImGui.TreeNode("Sun & shade relighting##vol"))
        {
            Slider("Strength##relight", ref s.RelightStrength, 0f, 1f, w, cfg);
            Slider("Sun boost##relight", ref s.SunBoost, 0f, 3f, w, cfg);
            ImGui.SetNextItemWidth(w);
            ImGui.ColorEdit3("Sunlit tint##relight", ref s.SunTint);
            SaveWhenDone(cfg);
            ImGui.SetNextItemWidth(w);
            ImGui.ColorEdit3("Shade tint##relight", ref s.ShadowTint);
            SaveWhenDone(cfg);
            ImGui.TreePop();
        }

        if (ImGui.TreeNode("Bloom##vol"))
        {
            Slider("Intensity##bloom", ref s.BloomIntensity, 0f, 2f, w, cfg);
            Slider("Spread##bloom", ref s.BloomRadius, 0.5f, 3f, w, cfg);
            ImGui.TreePop();
        }

        if (ImGui.CollapsingHeader("Sun shadow check (calibration)"))
        {
            ImGui.TextWrapped("Left half: the game's own sun shadows. Right half: ours, red where they disagree. " +
                              "Expect only thin red outlines (the game softens its shadow edges differently).");
            var check = vol.ShowShadowCheck;
            if (ImGui.Checkbox("Show shadow check", ref check)) vol.ShowShadowCheck = check;
            ImGui.SameLine();
            ImGui.TextDisabled(vol.CheckStatus);
            if (ImGui.Button("Save shadow data for analysis")) vol.Dump.Requested = true;
            ImGui.SameLine();
            ImGui.TextDisabled(vol.Dump.Status);
            ImGui.SetNextItemWidth(w);
            ImGui.SliderFloat("Shadow bias", ref s.ShadowBias, 0f, 0.01f, "%.5f", ImGuiSliderFlags.Logarithmic);
            SaveWhenDone(cfg);
        }
    }

    private void DrawAo()
    {
        var cfg = plugin.Configuration;
        var ao = plugin.Ao;
        var s = cfg.Ao;
        const float w = 280;

        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "Ambient occlusion");
        ImGui.TextWrapped("Soft shadows where light can't easily reach: corners, under objects, where things meet the ground.");

        if (ImGui.Checkbox("Enable##ao", ref s.Enabled)) cfg.Save();
        ImGui.SameLine();
        ImGui.TextDisabled(ao.Status);

        var showOnly = ao.ShowAoOnly;
        if (ImGui.Checkbox("Show AO only (debug: white = open, dark = occluded)", ref showOnly))
            ao.ShowAoOnly = showOnly;

        Slider("Strength##ao", ref s.Strength, 0f, 3f, w, cfg);
        Slider("Radius (world units)##ao", ref s.Radius, 0.2f, 5f, w, cfg);
        ImGui.SetNextItemWidth(w);
        ImGui.SliderInt("Directions (quality)##ao", ref s.Directions, 2, 12);
        SaveWhenDone(cfg);
        ImGui.SetNextItemWidth(w);
        ImGui.SliderInt("Steps (quality)##ao", ref s.Steps, 2, 12);
        SaveWhenDone(cfg);
        ImGui.SetNextItemWidth(w);
        ImGui.Combo("Apply to##ao", ref s.Target, AoSettings.TargetNames, AoSettings.TargetNames.Length);
        SaveWhenDone(cfg);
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

        if (ImGui.Button("Calibrate (record the game's own tonemap)"))
        {
            tone.Calibrator.Requested = true;
            plugin.Recorder.Arm(); // same moment: also log which textures each pass reads
        }
        ImGui.SameLine();
        ImGui.TextDisabled(tone.Calibrator.Status);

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

    private void DrawRayTracing()
    {
        var rt = plugin.RayTest;
        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "DX12 ray tracing test");
        ImGui.TextWrapped("A second graphics device (DX12) runs next to the game's DX11 one on the same GPU and ray-traces " +
                          "a test cube placed in the world. The game's own depth hides it behind real scenery.");
        ImGui.Spacing();
        var enabled = rt.Enabled;
        if (ImGui.Checkbox("Enable ray tracing test", ref enabled)) rt.Enabled = enabled;
        ImGui.SameLine();
        if (ImGui.Button("Place cube 6 m in front of the camera")) rt.PlaceRequested = true;
        ImGui.TextWrapped($"DX12 device: {rt.BridgeInfo}");
        ImGui.TextWrapped($"Status: {rt.Status}");

        ImGui.Separator();
        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "Characters");
        DrawCharacterToggle("dx12");
        ImGui.TextDisabled("Check it with the world depth check below: your character should turn grey (= matches the game).");
        ImGui.TextWrapped("Analysis dump: saves your character's models, skeleton pose and this frame's depth for offline checks.");
        if (ImGui.Button("Save character data for analysis")) plugin.CharacterDump.Requested = true;
        ImGui.SameLine();
        ImGui.TextDisabled(plugin.CharacterDump.Status);

        ImGui.Separator();
        ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1f), "World capture");
        ImGui.TextWrapped("Copies the scenery that is loaded right now (buildings, props, terrain) into the ray tracer, " +
                          "from the game's live scene. Characters, effects and water aren't included yet. Expect a hitch.");
        if (ImGui.Button("Capture world")) rt.Capture.Requested = true;
        ImGui.TextWrapped(rt.Capture.Status);
        if (rt.WorldStatus.Length > 0) ImGui.TextWrapped(rt.WorldStatus);
        var check = rt.ShowWorldCheck;
        if (ImGui.Checkbox("Show world depth check (instead of the cube)", ref check))
        {
            rt.ShowWorldCheck = check;
            if (check) rt.Enabled = true;
        }
        ImGui.TextDisabled("Grey = matches the game. Red = wrong distance. Yellow = missing from our copy. Blue = extra in our copy. Cyan tint = water surface in our copy.");
        var cell = rt.TerrainAtCellCentre;
        if (ImGui.Checkbox("Terrain placement: grid-cell centre (try if the ground is red)", ref cell))
        {
            rt.TerrainAtCellCentre = cell;
            rt.RebuildRequested = true;
        }
        var tol = rt.Tolerance * 100f;
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderFloat("Tolerance (% of distance)", ref tol, 0.5f, 10f, "%.1f")) rt.Tolerance = tol / 100f;
    }

    private void DrawEffects()
    {
        var fx = plugin.TestEffect;
        ImGui.TextWrapped("Milestone 1 test effect. It is drawn into the game's own frame, after the 3D scene " +
                          "and before the UI, so the UI should stay completely untouched by it.");
        ImGui.Spacing();

        var enabled = fx.Enabled;
        if (ImGui.Checkbox("Enable test effect", ref enabled))
            fx.Enabled = enabled;

        var mode = fx.Mode;
        ImGui.SetNextItemWidth(300);
        if (ImGui.Combo("Mode", ref mode, TestEffect.ModeNames, TestEffect.ModeNames.Length))
            fx.Mode = mode;

        var strength = fx.Strength;
        ImGui.SetNextItemWidth(300);
        if (ImGui.SliderFloat("Strength", ref strength, 0f, 1f, "%.2f"))
            fx.Strength = strength;

        ImGui.Spacing();
        ImGui.TextWrapped($"Status: {fx.Status}");
        ImGui.Text($"Ran last frame: {(fx.AppliedLastFrame ? "yes" : "no")}   Frames applied: {fx.FramesApplied}");
    }

    private void DrawViewer()
    {
        var viewer = plugin.Viewer;

        if ((DateTime.Now - targetsTime).TotalSeconds > 1)
        {
            try { targets = RenderInfo.ListViewable(); }
            catch (Exception e) { Plugin.Log.Error(e, "Listing textures"); }
            targetsTime = DateTime.Now;
        }

        var selected = targets.FindIndex(t => t.Offset == viewer.SelectedOffset);
        var preview = selected >= 0 ? targets[selected].Name : "(pick a texture)";
        ImGui.SetNextItemWidth(260);
        using (var combo = ImRaii.Combo("Texture", preview))
        {
            if (combo.Success)
            {
                foreach (var t in targets)
                {
                    if (ImGui.Selectable($"{t.Name}  ({t.Description})", t.Offset == viewer.SelectedOffset))
                        viewer.SelectedOffset = t.Offset;
                }
            }
        }

        var mode = viewer.Mode;
        ImGui.SetNextItemWidth(260);
        if (ImGui.Combo("Show", ref mode, TextureViewer.ModeNames, TextureViewer.ModeNames.Length))
            viewer.Mode = mode;

        if (viewer.Mode == (int)TextureViewer.ViewMode.DepthDistance)
        {
            var maxDist = viewer.MaxDistance;
            ImGui.SetNextItemWidth(260);
            if (ImGui.SliderFloat("Max distance (white)", ref maxDist, 5f, 5000f, "%.0f", ImGuiSliderFlags.Logarithmic))
                viewer.MaxDistance = maxDist;
        }
        else
        {
            var scale = viewer.Scale;
            ImGui.SetNextItemWidth(260);
            if (ImGui.SliderFloat("Brightness", ref scale, 0.01f, 100f, "%.2f", ImGuiSliderFlags.Logarithmic))
                viewer.Scale = scale;
        }

        if (selected >= 0) ImGui.TextWrapped(targets[selected].Description);
        ImGui.TextWrapped(viewer.Status);

        var handle = viewer.OutputHandle;
        if (handle.IsNull || viewer.OutputWidth == 0) return;
        var avail = ImGui.GetContentRegionAvail();
        var aspect = (float)viewer.OutputHeight / viewer.OutputWidth;
        var size = new Vector2(avail.X, avail.X * aspect);
        if (size.Y > avail.Y && avail.Y > 50) size = new Vector2(avail.Y / aspect, avail.Y);
        ImGui.Image(handle, size);
    }
}
