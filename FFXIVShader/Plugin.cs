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
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;

    private const string CommandName = "/fxshader";

    public Configuration Configuration { get; }
    public PassRecorder Recorder { get; }
    public TextureViewer Viewer { get; }
    public TestEffect TestEffect { get; }
    public ToneMapEffect ToneMap { get; }
    public AoEffect Ao { get; }
    public VolumetricEffect Volumetric { get; }
    public RayTestEffect RayTest { get; }
    public ReflectionEffect Reflection { get; }
    public GiEffect Gi { get; }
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
        TestEffect = new TestEffect();
        ToneMap = new ToneMapEffect(Configuration.Tone, Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures")) { Enabled = Configuration.ToneEnabled };
        Ao = new AoEffect(Configuration.Ao);
        RayTest = new RayTestEffect { IncludeCharacter = Configuration.RtCharacter };
        Volumetric = new VolumetricEffect(Configuration.Volumetric, Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        Reflection = new ReflectionEffect(Configuration.Reflections, RayTest, Volumetric.Sun);
        CharacterDump = new CharacterDump(Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        SkyDump = new SkyDump(Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures"));
        Gi = new GiEffect(Configuration.Gi, RayTest, Volumetric.Sun, Reflection.Lights);
        RtShadows = new RtShadowEffect(Configuration.RtShadows, RayTest);
        PhotoMode.Enabled = Configuration.PhotoMode;
        unsafe
        {
            Recorder.BeforeSetTarget = cmd =>
            {
                CharacterDump.OnSetTarget(cmd);
                RtShadows.OnSetTarget(cmd);    // as lighting starts: our shadows become the game's shadow mask
                Gi.OnSetTarget(cmd);           // first: reflections then see the GI-lit scene
                Reflection.OnSetTarget(cmd);   // before the atmosphere: the haze also covers reflections
                Volumetric.OnSetTarget(cmd);
                RayTest.OnSetTarget(cmd);
                Ao.OnSetTarget(cmd);
                ToneMap.OnSetTarget(cmd);
                TestEffect.OnSetTarget(cmd);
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
            RayTest.OnPresent();
            Ao.OnPresent();
            ToneMap.OnPresent();
            TestEffect.OnPresent();
            Viewer.Render();
        };

        debugWindow = new DebugWindow(this);
        windowSystem.AddWindow(debugWindow);
        debugWindow.IsOpen = Configuration.OpenDebugOnLoad;

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the FFXIV Shader debug window. '/fxshader capture' records one frame's pass list.",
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
        TestEffect.Dispose();
        ToneMap.Dispose();
        Ao.Dispose();
        Volumetric.Dispose();
        Gi.Dispose();           // before RayTest: it uses RayTest's DX12 bridge
        RtShadows.Dispose();
        Reflection.Dispose();   // before RayTest: it uses RayTest's DX12 bridge
        RayTest.Dispose();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        CharacterDump.OnFrameworkUpdate();
        SkyDump.OnFrameworkUpdate();
        Reflection.OnFrameworkUpdate(ClientState.TerritoryType, Configuration.Reflections.Enabled || Configuration.Gi.Enabled || Configuration.RtShadows.Enabled);
        RayTest.Capture.OnFrameworkUpdate();
    }

    private void OnCommand(string command, string args)
    {
        if (args.Trim().Equals("capture", System.StringComparison.OrdinalIgnoreCase))
            Recorder.Arm();
        else
            debugWindow.Toggle();
    }
}
