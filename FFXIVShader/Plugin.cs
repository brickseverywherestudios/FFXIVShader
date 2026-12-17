using System;
using System.Diagnostics;
using System.IO;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVShader.Render;
using FFXIVShader.Windows;

namespace FFXIVShader;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;

    private const string CommandName = "/fxshader";

    public Configuration Configuration { get; }
    public PassRecorder Recorder { get; }
    public TextureViewer Viewer { get; }
    public ToneMapEffect ToneMap { get; }
    public VolumetricEffect Volumetric { get; }
    /// <summary>DX12 device + our copy of the world.</summary>
    public RtScene Scene { get; }
    public WorldCheckView WorldCheck { get; }
    public MaterialView Materials { get; }
    public RendererTests Tests { get; }
    public HairDraws Hair { get; }
    public GameWind GameWind { get; }
    public LensFlare Flare { get; }
    /// <summary>Our renderer: all light on everything solid (docs/renderer-plan.md).</summary>
    public CoreRenderer Core { get; }
    public CharacterDump CharacterDump { get; }
    public SkyDump SkyDump { get; }

    private readonly WindowSystem windowSystem = new("FFXIVShader");
    private readonly DebugWindow debugWindow;
    public TimelineWindow Timeline { get; } = new();

    // Debug IPC, so other tools (or a DalamudMCP session) can query what we found.
    private readonly ICallGateProvider<string> ipcReport;
    private readonly ICallGateProvider<string> ipcCapture;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration { Version = Configuration.Current };
        if (Configuration.Version < 1)
        {
            // 0.0.2 shipped with the atmosphere and our camera off: our renderer waits for the atmosphere's sky, so new
            // users saw almost nothing. Switch both on once, with the camera as tuned.
            Configuration.Volumetric.Enabled = true;
            Configuration.ToneEnabled = true;
            Configuration.Tone = ToneSettings.Tested();
        }
        if (Configuration.Version < Configuration.Current) { Configuration.Version = Configuration.Current; Configuration.Save(); }

        Recorder = new PassRecorder(PluginInterface.GetPluginConfigDirectory());
        Viewer = new TextureViewer();
        ToneMap = new ToneMapEffect(Configuration.Tone, Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures")) { Enabled = Configuration.ToneEnabled };
        Scene = new RtScene { IncludeCharacter = Configuration.RtCharacter };
        Volumetric = new VolumetricEffect(Configuration.Volumetric, Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        CharacterDump = new CharacterDump(Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        SkyDump = new SkyDump(Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        WorldCheck = new WorldCheckView(Scene);
        Materials = new MaterialView();
        Hair = new HairDraws();
        Flare = new LensFlare();
        GameWind = new GameWind();
        Scene.Sway.Wind = GameWind;
        NvidiaFiles.Init(Path.Combine(PluginInterface.GetPluginConfigDirectory(), "nvidia"));
        Core = new CoreRenderer(Configuration.Core, Scene, Volumetric, Hair, Path.Combine(PluginInterface.GetPluginConfigDirectory(), "nvidia"),
                                Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        Tests = new RendererTests(Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"), Core) 
        {
            Master = on => Configuration.MasterEnabled = on,
            Front = n => Volumetric.Weather.TestFront = n,
            Wind = n => Volumetric.Wind.Test = n,
            Sway = on => Scene.Sway.Enabled = on,
            Clouds = n => Volumetric.TestLook = n >= 1 && n <= WeatherClouds.ManualLooks.Length ? WeatherClouds.ManualLooks[n - 1].Look : null,
        };
        Hair.Lamps = new LampDump(Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        Tests.DumpLamps = Hair.Lamps.Ask;
        Tests.DumpWaving = () => GameWind.DumpFile = System.IO.Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures", "waving.txt");
        Tests.DumpShaders = () => Hair.ShaderDumpFile = System.IO.Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures", "shaders.txt");
        PhotoMode.Enabled = Configuration.PhotoMode;
        RenderInfo.UseCameraSnapshot = Configuration.CameraSnapshot;
        unsafe
        {
            Recorder.BeforeSetTarget = cmd =>
            {
                // Frame timing: our work at this switch is one stretch, named after the parts that did something.
                var timing = FrameProfiler.Recording;
                if (timing) FrameProfiler.Begin();
                var mark = Stopwatch.GetTimestamp();
                string? did = null;
                void Took(string what)
                {
                    if (!timing) return;
                    var now = Stopwatch.GetTimestamp();
                    if (now - mark > Stopwatch.Frequency / 50000)                    // over 20 microseconds: it did something
                    {
                        did = did == null ? what : did + ", " + what;
                        FrameProfiler.Child(what);
                    }
                    mark = now;
                }
                try
                {
                    Tests.OnSetTarget(cmd); Took("tests");
                    if (Tests.Active) return;                   // a test shows the game alone
                    if (!Configuration.MasterEnabled) return;   // master switch off: the game's own picture
                    CharacterDump.OnSetTarget(cmd); Took("character dump");
                    Hair.OnSetTarget((nint)(cmd->RenderTargetCount > 0 ? cmd->RenderTargets[0].Value : null)); Took("game hair");
                    Flare.OnSetTarget((nint)(cmd->RenderTargetCount > 0 ? cmd->RenderTargets[0].Value : null)); Took("lens flare");
                    Core.OnSetTarget(cmd); Took("light (ray tracing)");          // our renderer: replaces the solid picture before the water
                    Volumetric.OnSetTarget(cmd); Took("sky, clouds, fog");       // sky, clouds, haze over it
                    Core.HairOverSky(cmd); Took("hair over sky");                // our hair in front of that sky
                    ToneMap.OnSetTarget(cmd); Took("camera (tone map)");         // the camera
                    WorldCheck.OnSetTarget(cmd); Took("world check");            // diagnostics, last: over the finished scene
                    Materials.OnSetTarget(cmd); Took("material view");
                }
                finally { if (timing) FrameProfiler.End(did ?? ""); }
            };
        }
        Recorder.BeforePresent = () =>
        {
            if (FrameProfiler.Recording) FrameProfiler.Begin();
            try { EndOfFrame(); }
            finally { if (FrameProfiler.Recording) FrameProfiler.End("end of frame (bookkeeping)"); }
        };
        void EndOfFrame()
        {
            CharacterDump.OnPresent();
            Scene.Characters.WatchHairParts(Hair.Seen);
            Hair.OnPresent();
            Hair.Lamps?.OnPresent();
            PhotoMode.OnPresent();
            Volumetric.OnPresent();
            ToneMap.OnPresent();
            WorldCheck.OnPresent();
            Materials.OnPresent();
            Tests.OnPresent();
            Core.OnPresent();
            Hair.Draws = Scene.Characters.HairDraws;
            Hair.HideWater = Configuration.MasterEnabled && Core.LightsThePicture && (Core.Settings.HideGameWater || Core.Settings.OwnWater);
            Hair.Hide = Configuration.MasterEnabled && Core.LightsThePicture && Core.Settings.StrandHair && Scene.Characters.StrandsReady;
            Flare.Share = Configuration.MasterEnabled && Core.LightsThePicture ? Core.SunThroughClouds : 1;
            Flare.Glow = !(Configuration.MasterEnabled && Core.LightsThePicture) ? 1 : !SunState.Outdoors ? 0.3f : 0.15f + 0.85f * SunState.Daylight;
            Scene.OnPresent();
            SunState.Update(Volumetric.Sun.CascadesLastFrame);   // after Volumetric counted this frame's cascades
            Viewer.Render();
        }
        FrameProfiler.Folder = Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures");
        Tests.TimeFrame = FrameProfiler.Arm;
        Tests.OpenTimeline = () => Timeline.IsOpen = true;

        debugWindow = new DebugWindow(this);
        windowSystem.AddWindow(debugWindow);
        windowSystem.AddWindow(Timeline);
        debugWindow.IsOpen = Configuration.OpenDebugOnLoad;

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the FFXIV Shader debug window. '/fxshader toggle' switches everything on/off (compare with the game's own look; " +
                          "put it in a macro on your hotbar). '/fxshader capture' records one frame's pass list.",
        });

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        Framework.Update += OnFrameworkUpdate;
        PluginInterface.UiBuilder.OpenMainUi += debugWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += debugWindow.Toggle;

        ipcReport = PluginInterface.GetIpcProvider<string>("FFXIVShader.GetReport");
        ipcReport.RegisterFunc(RenderInfo.BuildReport);
        ipcCapture = PluginInterface.GetIpcProvider<string>("FFXIVShader.CaptureFrame");
        ipcCapture.RegisterFunc(() => { Recorder.Arm(); return "armed"; });

        Log.Information("FFXIV Shader loaded. Hooks: " + Recorder.HookStatus);
    }

    public void Dispose()
    {
        ipcReport.UnregisterFunc();
        ipcCapture.UnregisterFunc();

        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.OpenMainUi -= debugWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= debugWindow.Toggle;
        windowSystem.RemoveAllWindows();

        CommandManager.RemoveHandler(CommandName);
        // Unhook first so the render thread stops calling the viewer, then free its D3D objects.
        Recorder.BeforePresent = null;
        Recorder.BeforeSetTarget = null;
        Recorder.Dispose();
        Hair.Dispose();
        Flare.Dispose();
        GameWind.Dispose();
        FrameProfiler.Dispose();
        Viewer.Dispose();
        ToneMap.Dispose();
        // Everything that uses the shared DX12 bridge goes before Scene, which owns it.
        WorldCheck.Dispose();
        Materials.Dispose();
        Tests.Dispose();
        Core.Dispose();
        Volumetric.Dispose();
        Scene.Dispose();
    }

    private bool toldAboutNvidia;

    private void OnFrameworkUpdate(IFramework framework)
    {
        // First start: NVIDIA's files are missing. Say so once, and open the window where they are fetched.
        if (!toldAboutNvidia && Configuration.MasterEnabled && NvidiaFiles.Now is NvidiaFiles.State.Missing or NvidiaFiles.State.AwaitingConsent)
        {
            toldAboutNvidia = true;
            ChatGui.Print("FFXIV Shader needs NVIDIA's Ray Reconstruction files, downloaded once from NVIDIA. The window that does it is open now (also /fxshader).");
            debugWindow.IsOpen = true;
        }
        RenderInfo.SnapshotCamera();
        Scene.Characters.SnapshotPose();
        Scene.Crowd.Wanted = Configuration.MasterEnabled;
        Scene.Crowd.Update();
        SunState.Territory = ClientState.TerritoryType;
        ToneMapEffect.OurPicture = Configuration.MasterEnabled && Core.LightsThePicture;
        Volumetric.Weather.OnFrameworkUpdate(ClientState.TerritoryType, (float)framework.UpdateDelta.TotalSeconds);
        Volumetric.Wind.Update(Volumetric.Weather.Name, Configuration.Volumetric.WindSpeed, Configuration.Volumetric.WindDirection,
                               (float)framework.UpdateDelta.TotalSeconds, Volumetric.Weather.ZoneChanged);
        GameWind.Set(Configuration.MasterEnabled ? Volumetric.Wind.Now.Speed : null);
        UpdatePlayerFocus();
        CharacterDump.OnFrameworkUpdate();
        SkyDump.OnFrameworkUpdate();
        Scene.OnFrameworkUpdate(ClientState.TerritoryType, Configuration.MasterEnabled);
        Scene.Capture.Grass = Configuration.Core.GrassCopy;
        Scene.Capture.OnFrameworkUpdate();
        Tests.OnFrameworkUpdate();
    }

    /// <summary>Distance from the camera to the player's chest: what the cinematic camera focuses on.</summary>
    private static unsafe void UpdatePlayerFocus()
    {
        var cam = RenderInfo.GetRenderCamera();
        var control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.Instance();
        var player = control != null ? control->LocalPlayer : null;
        if (cam == null || player == null) { RenderInfo.PlayerFocusDistance = -1; return; }
        var v = (System.Numerics.Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        if (!System.Numerics.Matrix4x4.Invert(v, out var inv)) return;
        var p = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)player)->Position;
        RenderInfo.PlayerFocusDistance = System.Numerics.Vector3.Distance(
            new System.Numerics.Vector3(inv.M41, inv.M42, inv.M43), new System.Numerics.Vector3(p.X, p.Y + 1.2f, p.Z));
    }

    private void OnCommand(string command, string args)
    {
        var a = args.Trim();
        if (a.Equals("capture", System.StringComparison.OrdinalIgnoreCase))
            Recorder.Arm();
        else if (a.Equals("timeline", System.StringComparison.OrdinalIgnoreCase) || a.Equals("profiler", System.StringComparison.OrdinalIgnoreCase))
            Timeline.Toggle();
        else if (a.Equals("cut", System.StringComparison.OrdinalIgnoreCase))
        {
            // Milestone 1 test (docs/renderer-plan.md): solid surfaces magenta, to see what the game draws after us.
            var result = Tests.SetCut(Tests.CutPoint == 0 ? 2 : 0);
            ChatGui.Print($"FFXIV Shader cut test: {(Tests.CutPoint != 0 ? "on (type it again to switch off)" : "off. " + result)}");
        }
        else if (a.Equals("toggle", System.StringComparison.OrdinalIgnoreCase) || a.Equals("on", System.StringComparison.OrdinalIgnoreCase) ||
                 a.Equals("off", System.StringComparison.OrdinalIgnoreCase))
        {
            Configuration.MasterEnabled = a.Equals("toggle", System.StringComparison.OrdinalIgnoreCase) ? !Configuration.MasterEnabled : a.Equals("on", System.StringComparison.OrdinalIgnoreCase);
            Configuration.Save();
            ChatGui.Print($"FFXIV Shader: {(Configuration.MasterEnabled ? "on" : "off (the game's own picture)")}.");
        }
        else
            debugWindow.Toggle();
    }
}
