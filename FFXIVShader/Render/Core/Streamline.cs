using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace FFXIVShader.Render;

/// <summary>
/// NVIDIA Ray Reconstruction (DLSS-RR: AI denoiser + upscaler) through Streamline's plain C functions, so no C++ helper
/// is needed. Layouts follow the Streamline 2.14.16 headers (sl_core_types.h, sl_consts.h, sl_dlss_d.h).
/// "Manual hooking" mode: it never touches the game's own DX11 device or swap chain, only our DX12 device. No downloads
/// (the over-the-air flags stay off). Once per frame <see cref="EndFrame"/> must run: that is its clean-up.
///
/// Starts ONCE per game session: after slShutdown a second slInit crashes inside the library (tested 2026-12-15, with
/// and without unloading it). So a plugin reload leaves it running and reconnects. It stays bound to the DX12 device it
/// got first; we keep one reference to that device for good, and Windows then returns the same device to the reloaded
/// plugin (one DX12 device per graphics card and process). No log callback either: it would point into unloaded code.
/// </summary>
public sealed unsafe class Streamline : IDisposable
{
    public const uint RayReconstruction = 1001;
    public enum Buffer : uint
    {
        Depth = 0, Motion = 1, Input = 3, Output = 4, Albedo = 7, SpecularAlbedo = 8, SpecularMotion = 10, NormalRoughness = 14, SpecularHitDistance = 42,
    }

    public string Error { get; private set; } = "";
    public bool Ready { get; private set; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Head { public nint Next; public Guid Type; public ulong Version; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Preferences
    {
        public Head H; public byte ShowConsole; public uint LogLevel; public nint Paths; public uint PathCount; public nint LogPath;
        public nint Allocate, Release, LogCallback; public ulong Flags; public nint Features; public uint FeatureCount, ApplicationId, Engine;
        public nint EngineVersion, ProjectId; public uint RenderApi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterInfo { public Head H; public nint Luid; public uint LuidSize; public nint VkDevice; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Viewport { public Head H; public uint Id; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Resource
    {
        public Head H; public byte Type; public nint Native, Memory, View; public uint State, Width, Height, Format, Mips, Layers;
        public ulong GpuAddress; public uint Flags, Usage; public ushort Internal, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Tag { public Head H; public nint Resource; public uint Type; public int Lifecycle; public uint Top, Left, Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Constants
    {
        internal Head H;
        public Matrix4x4 ViewToClip, ClipToView, ClipToLens, ClipToPrevClip, PrevClipToClip;
        public Vector2 Jitter, MotionScale, Pinhole;
        public Vector3 CameraPos, CameraUp, CameraRight, CameraForward;
        public float Near, Far, Fov, Aspect, MotionInvalid;
        public byte DepthInverted, CameraMotionIncluded, Motion3D, Reset, Orthographic, MotionDilated, MotionJittered;
        internal float MinDepthSeparation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Options
    {
        public Head H; public uint Mode, Width, Height; public float Sharpness, PreExposure, ExposureScale;
        public byte Hdr, InvertX, InvertY; public uint NormalRoughnessPacked; public Matrix4x4 WorldToView, ViewToWorld;
        public byte Alpha; public uint Dlaa, Quality, Balanced, Performance, UltraPerformance, UltraQuality;
    }

    private static readonly Guid PreferencesId = new(0x1ca10965, 0xbf8e, 0x432b, 0x8d, 0xa1, 0x67, 0x16, 0xd8, 0x79, 0xfb, 0x14);
    private static readonly Guid AdapterId = new(0x0677315f, 0xa746, 0x4492, 0x9f, 0x42, 0xcb, 0x61, 0x42, 0xc9, 0xc3, 0xd4);
    private static readonly Guid ViewportId = new(0x171b6435, 0x9b3c, 0x4fc8, 0x99, 0x94, 0xfb, 0xe5, 0x25, 0x69, 0xaa, 0xa4);
    private static readonly Guid ResourceId = new(0x3a9d70cf, 0x2418, 0x4b72, 0x83, 0x91, 0x13, 0xf8, 0x72, 0x1c, 0x72, 0x61);
    private static readonly Guid TagId = new(0x4c6a5aad, 0xb445, 0x496c, 0x87, 0xff, 0x1a, 0xf3, 0x84, 0x5b, 0xe6, 0x53);
    private static readonly Guid ConstantsId = new(0xdcd35ad7, 0x4e4a, 0x4bad, 0xa9, 0x0c, 0xe0, 0xc4, 0x9e, 0xb2, 0x3a, 0xfe);
    private static readonly Guid OptionsId = new(0x0ad87504, 0x774e, 0x4bf3, 0x96, 0x33, 0xa4, 0x4d, 0x1f, 0x7f, 0x9c, 0xb8);
    private const ulong SdkVersion = (2UL << 48) | (14UL << 32) | (16UL << 16) | 0xfedc;

    private nint module, setOptions, presentHook;
    /// <summary>Set in the process environment once started: the device it is bound to. Survives plugin reloads.</summary>
    private const string Marker = "FFXIVSHADER_STREAMLINE_DEVICE";

    private static Head Make(Guid id, ulong version = 1) => new() { Type = id, Version = version };
    private nint Fn(string name) => NativeLibrary.GetExport(module, name);

    /// <param name="folder">Folder with sl.interposer.dll, sl.common.dll, sl.dlss_d.dll and nvngx_dlssd.dll.</param>
    /// <param name="device12">Our own DX12 device. <paramref name="luid"/>: the 8-byte id of its graphics card.</param>
    /// <param name="logFolder">Where it writes sl.log.</param>
    public bool Start(string folder, void* device12, byte* luid, string logFolder)
    {
        try
        {
            // The layouts must match the C++ ones exactly (offsets worked out by hand from the headers).
            if (sizeof(Preferences) != 144 || sizeof(Resource) != 112 || sizeof(Tag) != 64 || sizeof(Constants) != 456 || sizeof(Options) != 224 || sizeof(Viewport) != 40)
                return Fail($"struct sizes: {sizeof(Preferences)} {sizeof(Resource)} {sizeof(Tag)} {sizeof(Constants)} {sizeof(Options)} {sizeof(Viewport)}");
            module = NativeLibrary.Load(Path.Combine(folder, "sl.interposer.dll"));
            var running = Environment.GetEnvironmentVariable(Marker);
            if (running != null && running != ((nint)device12).ToString()) return Fail("already bound to another DX12 device: restart the game");
            if (running == null)
            {
                var feature = RayReconstruction;
                // Strings stay allocated: the library keeps pointers for as long as the game runs.
                var version = Marshal.StringToCoTaskMemUTF8("1.0");
                var project = Marshal.StringToCoTaskMemUTF8("7d1d8f5e-6a0c-4f0e-9c53-2f4b8f3d6a11");
                var paths = (nint*)Marshal.AllocCoTaskMem(sizeof(nint));
                paths[0] = Marshal.StringToCoTaskMemUni(folder);
                var p = new Preferences
                {
                    H = Make(PreferencesId), LogLevel = 1, Paths = (nint)paths, PathCount = 1, LogPath = Marshal.StringToCoTaskMemUni(logFolder),
                    Flags = 1 | 4 | 128,   // we restore state ourselves | manual hooking | tags belong to a frame
                    Features = (nint)(&feature), FeatureCount = 1, EngineVersion = version, ProjectId = project, RenderApi = 1,
                };
                if (!Ok(((delegate* unmanaged[Cdecl]<Preferences*, ulong, int>)Fn("slInit"))(&p, SdkVersion), "slInit")) return false;
                if (!Ok(((delegate* unmanaged[Cdecl]<void*, int>)Fn("slSetD3DDevice"))(device12), "slSetD3DDevice")) return false;
                Marshal.AddRef((nint)device12);   // never released, see above
                Environment.SetEnvironmentVariable(Marker, ((nint)device12).ToString());
            }
            var info = new AdapterInfo { H = Make(AdapterId), Luid = (nint)luid, LuidSize = 8 };
            if (!Ok(((delegate* unmanaged[Cdecl]<uint, AdapterInfo*, int>)Fn("slIsFeatureSupported"))(RayReconstruction, &info), "Ray Reconstruction support")) return false;
            var name = Marshal.StringToCoTaskMemUTF8("slDLSSDSetOptions");
            nint f;
            var r = ((delegate* unmanaged[Cdecl]<uint, nint, nint*, int>)Fn("slGetFeatureFunction"))(RayReconstruction, name, &f);
            Marshal.FreeCoTaskMem(name);
            if (!Ok(r, "slDLSSDSetOptions lookup")) return false;
            setOptions = f;
            // Its once-a-frame clean-up normally rides on the swap chain's Present; we call it ourselves.
            if (NativeLibrary.TryLoad(Path.Combine(folder, "sl.common.dll"), out var common) && NativeLibrary.TryGetExport(common, "slGetPluginFunction", out var get))
            {
                var hook = Marshal.StringToCoTaskMemUTF8("slHookPresent");
                presentHook = ((delegate* unmanaged[Cdecl]<nint, nint>)get)(hook);
                Marshal.FreeCoTaskMem(hook);
            }
            if (presentHook == 0) return Fail("no per-frame clean-up function");
            return Ready = true;
        }
        catch (Exception e) { return Fail(e.Message); }
    }

    /// <summary>Output size and camera. Input at the same size = pure denoising and anti-aliasing (DLAA, mode 6).</summary>
    public bool SetOptions(uint width, uint height, uint mode, Matrix4x4 worldToView, Matrix4x4 viewToWorld)
    {
        var v = new Viewport { H = Make(ViewportId), Id = 0 };
        var o = new Options
        {
            H = Make(OptionsId, 3), Mode = mode, Width = width, Height = height, PreExposure = 1, ExposureScale = 1, Hdr = 1,
            NormalRoughnessPacked = 1, WorldToView = worldToView, ViewToWorld = viewToWorld,
        };
        return Ok(((delegate* unmanaged[Cdecl]<Viewport*, Options*, int>)setOptions)(&v, &o), "slDLSSDSetOptions");
    }

    /// <summary>Record the denoiser into our command list. Changes the list's bound heaps, pipeline and root signature.</summary>
    public bool Evaluate(void* commandList, uint frame, Constants c, ReadOnlySpan<(Buffer Type, nint Texture, uint State, uint Width, uint Height)> buffers)
    {
        nint token;
        if (!Ok(((delegate* unmanaged[Cdecl]<nint*, uint*, int>)Fn("slGetNewFrameToken"))(&token, &frame), "slGetNewFrameToken")) return false;
        var v = new Viewport { H = Make(ViewportId), Id = 0 };
        c.H = Make(ConstantsId, 2);
        c.MinDepthSeparation = 40;
        if (!Ok(((delegate* unmanaged[Cdecl]<Constants*, nint, Viewport*, int>)Fn("slSetConstants"))(&c, token, &v), "slSetConstants")) return false;
        var res = stackalloc Resource[buffers.Length];
        var tags = stackalloc Tag[buffers.Length];
        for (var i = 0; i < buffers.Length; i++)
        {
            var b = buffers[i];
            res[i] = new Resource { H = Make(ResourceId), Native = b.Texture, State = b.State };
            tags[i] = new Tag { H = Make(TagId), Resource = (nint)(&res[i]), Type = (uint)b.Type, Lifecycle = 1, Width = b.Width, Height = b.Height };
        }
        if (!Ok(((delegate* unmanaged[Cdecl]<nint, Viewport*, Tag*, uint, void*, int>)Fn("slSetTagForFrame"))(token, &v, tags, (uint)buffers.Length, commandList), "slSetTagForFrame")) return false;
        var inputs = stackalloc nint[1] { (nint)(&v) };
        return Ok(((delegate* unmanaged[Cdecl]<uint, nint, nint*, uint, void*, int>)Fn("slEvaluateFeature"))(RayReconstruction, token, inputs, 1, commandList), "slEvaluateFeature");
    }

    public void EndFrame()
    {
        if (presentHook == 0) return;
        byte skip = 0;
        ((delegate* unmanaged[Cdecl]<nint, uint, uint, byte*, int>)presentHook)(0, 0, 0, &skip);
    }

    private bool Ok(int result, string what) => result == 0 || Fail($"{what}: error {result}");
    private bool Fail(string why) { Error = why; Ready = false; return false; }

    /// <summary>Gives back the video memory. The GPU must be idle. The library itself keeps running (see above).</summary>
    public void Dispose()
    {
        if (Ready)
        {
            var v = new Viewport { H = Make(ViewportId), Id = 0 };
            ((delegate* unmanaged[Cdecl]<uint, Viewport*, int>)Fn("slFreeResources"))(RayReconstruction, &v);
            EndFrame();
        }
        Ready = false;
        setOptions = presentHook = 0;
    }
}
