using System;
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
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;

    private const string CommandName = "/fxshader";

    public Configuration Configuration { get; }
    public PassRecorder Recorder { get; }
    public TextureViewer Viewer { get; }
    public ToneMapEffect ToneMap { get; }
    public VolumetricEffect Volumetric { get; }
    /// <summary>DX12 device + our copy of the world, shared by every ray-traced effect.</summary>
    public RtScene Scene { get; }
    public WorldCheckView WorldCheck { get; }
    public MaterialView Materials { get; }
    public RendererTests Tests { get; }
    public CoreRenderer Core { get; }
    public ReflectionEffect Reflection { get; }
    public GiEffect Gi { get; }
    public PathTracerEffect PathTracer { get; }
    public RtShadowEffect RtShadows { get; }
    public CharacterDump CharacterDump { get; }
    public SkyDump SkyDump { get; }

    private readonly WindowSystem windowSystem = new("FFXIVShader");
    private readonly DebugWindow debugWindow;

    // Debug IPC, so other tools (or a DalamudMCP session) can query what we found.
    private readonly ICallGateProvider<string> ipcReport;
    private readonly ICallGateProvider<string> ipcCapture;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        Recorder = new PassRecorder(PluginInterface.GetPluginConfigDirectory());
        Viewer = new TextureViewer();
        ToneMap = new ToneMapEffect(Configuration.Tone, Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures")) { Enabled = Configuration.ToneEnabled };
        Scene = new RtScene { IncludeCharacter = Configuration.RtCharacter };
        Volumetric = new VolumetricEffect(Configuration.Volumetric, Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        Reflection = new ReflectionEffect(Configuration.Reflections, Scene, Volumetric.Sun);
        CharacterDump = new CharacterDump(Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        SkyDump = new SkyDump(Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        Gi = new GiEffect(Configuration.Gi, Scene, Volumetric.Sun, Reflection.Lights);
        Gi.Roughness = Configuration.Reflections;
        PathTracer = new PathTracerEffect(Configuration.PathTracer, Scene, Reflection.Lights, Volumetric);
        Gi.PathTraced = PathTracer;
        Gi.Atmosphere = Volumetric;
        PathTracer.Lighting = Configuration.Gi;
        Reflection.PathTraced = PathTracer;
        RtShadows = new RtShadowEffect(Configuration.RtShadows, Scene);
        PathTracer.Shadows = RtShadows;
        RtShadows.PathTraced = PathTracer;
        WorldCheck = new WorldCheckView(Scene);
        Materials = new MaterialView();
        Core = new CoreRenderer(Configuration.Core, Scene, Volumetric, Path.Combine(PluginInterface.GetPluginConfigDirectory(), "nvidia"),
                                Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        Tests = new RendererTests(Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"), Core) { Master = on => Configuration.MasterEnabled = on };
        PhotoMode.Enabled = Configuration.PhotoMode;
        RenderInfo.UseCameraSnapshot = Configuration.CameraSnapshot;
        unsafe
        {
            Recorder.BeforeSetTarget = cmd =>
            {
                Tests.OnSetTarget(cmd);
                if (Tests.Active) return;                   // a test shows the game alone
                if (!Configuration.MasterEnabled) return;   // master switch off: the game's own picture
                CharacterDump.OnSetTarget(cmd);
                if (Configuration.Core.Enabled)
                {
                    Core.OnSetTarget(cmd);                  // our renderer: replaces the solid picture before the water
                    Volumetric.OnSetTarget(cmd);            // sky, clouds, haze over it
                    ToneMap.OnSetTarget(cmd);               // the camera look
                    WorldCheck.OnSetTarget(cmd);
                    Materials.OnSetTarget(cmd);
                    return;                                 // the old lighting effects stand down
                }
                RtShadows.OnSetTarget(cmd);    // as lighting starts: our shadows become the game's shadow mask
                Gi.OnSetTarget(cmd);           // first: reflections then see the GI-lit scene
                Reflection.OnSetTarget(cmd);   // before the atmosphere: the haze also covers reflections
                Volumetric.OnSetTarget(cmd);
                PathTracer.OnSetTarget(cmd);   // after the atmosphere: it lights with this frame's sky map
                ToneMap.OnSetTarget(cmd);
                WorldCheck.OnSetTarget(cmd);   // diagnostics, last: over the finished scene
                Materials.OnSetTarget(cmd);
            };
        }
        Recorder.BeforePresent = () =>
        {
            CharacterDump.OnPresent();
            PhotoMode.OnPresent();
            Gi.OnPresent();
            RtShadows.OnPresent();
            Reflection.OnPresent();
            Volumetric.OnPresent();
            PathTracer.OnPresent();
            ToneMap.OnPresent();
            WorldCheck.OnPresent();
            Materials.OnPresent();
            Tests.OnPresent();
            Core.OnPresent();
            Scene.OnPresent();
            SunState.Update(Volumetric.Sun.CascadesLastFrame);   // after Volumetric counted this frame's cascades
            Viewer.Render();
        };

        debugWindow = new DebugWindow(this);
        windowSystem.AddWindow(debugWindow);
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
        Viewer.Dispose();
        ToneMap.Dispose();
        // Everything that uses the shared DX12 bridge goes before Scene, which owns it. Volumetric owns the
        // sun data (Sun) that GI and reflections read.
        WorldCheck.Dispose();
        Materials.Dispose();
        Tests.Dispose();
        Core.Dispose();
        Gi.Dispose();
        PathTracer.Dispose();
        RtShadows.Dispose();
        Reflection.Dispose();
        Volumetric.Dispose();
        Scene.Dispose();
    }

    private DateTime lastCalibrationSave = DateTime.MinValue;

    private void OnFrameworkUpdate(IFramework framework)
    {
        RenderInfo.SnapshotCamera();
        SunState.Territory = ClientState.TerritoryType;
        var physicalRelight = Configuration.Gi.Enabled && Configuration.Gi.Relight && Configuration.Gi.PhysicalSun;
        VolumetricEffect.WantSkyEnvironment = Configuration.Core.Enabled || Configuration.PathTracer.Enabled || physicalRelight;
        VolumetricEffect.LightingHasCloudShadows = Configuration.Core.Enabled || physicalRelight;
        VolumetricEffect.FixedLight = Configuration.Core.Enabled;
        ToneMapEffect.OurPicture = Configuration.Core.Enabled && Configuration.MasterEnabled && Core.LightsThePicture;
        if (Volumetric.CalibrationChanged && DateTime.UtcNow - lastCalibrationSave > TimeSpan.FromMinutes(1))
        {
            Volumetric.CalibrationChanged = false;
            lastCalibrationSave = DateTime.UtcNow;
            Configuration.Save();
        }
        Volumetric.Weather.OnFrameworkUpdate(ClientState.TerritoryType, (float)framework.UpdateDelta.TotalSeconds);
        UpdatePlayerFocus();
        CharacterDump.OnFrameworkUpdate();
        SkyDump.OnFrameworkUpdate();
        Reflection.OnFrameworkUpdate(ClientState.TerritoryType, Configuration.Core.Enabled || Configuration.Reflections.Enabled || Configuration.Gi.Enabled || Configuration.RtShadows.Enabled || Configuration.PathTracer.Enabled);
        Scene.Capture.OnFrameworkUpdate();
        NearbyCharacters.OnFrameworkUpdate(ObjectTable);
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
        else if (a.Equals("cut", System.StringComparison.OrdinalIgnoreCase))
        {
            // Milestone 1 test (docs/renderer-plan.md): solid surfaces magenta, to see what the game draws after us.
            var result = Tests.SetCut(Tests.CutPoint == 0 ? 2 : 0);
            ChatGui.Print($"FFXIV Shader cut test: {(Tests.CutPoint != 0 ? "on (type it again to switch off)" : "off. " + result)}");
        }
        else if (a.Equals("new", System.StringComparison.OrdinalIgnoreCase))
        {
            Configuration.Core.Enabled = !Configuration.Core.Enabled;
            Configuration.Save();
            ChatGui.Print($"FFXIV Shader: {(Configuration.Core.Enabled ? "the new renderer" : "the old effects")}.");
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
