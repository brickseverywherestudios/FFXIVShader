using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.Interop;
using RenderCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;
using SceneCameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;

namespace FFXIVShader.Render;

/// <summary>
/// Read-only inspection of the game's renderer, via FFXIVClientStructs (no hand-made signatures).
/// </summary>
public static unsafe class RenderInfo
{
    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    /// <summary>One named texture slot inside RenderTargetManager (offset into the struct, plus a display name).</summary>
    private readonly record struct Slot(int Offset, string Name);

    private static readonly List<Slot> Slots = BuildSlots();

    /// <summary>
    /// Walk RenderTargetManager's fields by reflection so that every Texture* it owns gets a name,
    /// including ClientStructs' "UnkXXX" ones. Offsets come from ClientStructs, so they follow game patches.
    /// </summary>
    private static List<Slot> BuildSlots()
    {
        var result = new List<Slot>();
        foreach (var f in typeof(RenderTargetManager).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var offAttr = f.GetCustomAttribute<FieldOffsetAttribute>();
            if (offAttr == null) continue;
            var name = f.Name.TrimStart('_');
            var t = f.FieldType;

            if (t.IsPointer && t.GetElementType() == typeof(Texture))
            {
                result.Add(new Slot(offAttr.Value, name));
            }
            else if (t.IsGenericType && t.Name.StartsWith("FixedSizeArray", StringComparison.Ordinal)
                     && t.GetGenericArguments()[0] == typeof(Pointer<Texture>)
                     && int.TryParse(t.Name.AsSpan(14, t.Name.IndexOf('`') - 14), out var count))
            {
                for (var i = 0; i < count; i++)
                    result.Add(new Slot(offAttr.Value + i * 8, $"{name}[{i}]"));
            }
        }
        result.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        return result;
    }

    /// <summary>
    /// Offset of a RenderTargetManager texture field by its ClientStructs name, including the
    /// private "UnkXXX" ones. -1 if ClientStructs no longer has it (renamed after a patch).
    /// </summary>
    public static int OffsetOf(string fieldName)
    {
        foreach (var slot in Slots)
            if (slot.Name == fieldName) return slot.Offset;
        return -1;
    }

    /// <summary>Read a RenderTargetManager texture field by offset (from <see cref="OffsetOf"/>).</summary>
    public static Texture* TextureAt(RenderTargetManager* rtm, int offset)
        => rtm == null || offset < 0 ? null : *(Texture**)((byte*)rtm + offset);

    /// <summary>Map from Texture* address to its RenderTargetManager name (built fresh; cheap).</summary>
    public static Dictionary<nint, string> BuildNameMap()
    {
        var map = new Dictionary<nint, string>();
        var rtm = RenderTargetManager.Instance();
        if (rtm != null)
        {
            foreach (var slot in Slots)
            {
                var tex = *(nint*)((byte*)rtm + slot.Offset);
                if (tex != 0) map.TryAdd(tex, slot.Name);
            }
        }
        var dev = Device.Instance();
        if (dev != null && dev->SwapChain != null)
        {
            map.TryAdd((nint)dev->SwapChain->BackBuffer, "SwapChain.BackBuffer");
            map.TryAdd((nint)dev->SwapChain->DepthStencil, "SwapChain.DepthStencil");
        }
        return map;
    }

    /// <summary>A texture the viewer can show: offset inside RenderTargetManager, name, description.</summary>
    public readonly record struct ViewableTarget(int Offset, string Name, string Description);

    /// <summary>
    /// Unique RenderTargetManager textures that a float shader can read: plain 2D, not multisampled,
    /// has a shader view, not an integer format.
    /// </summary>
    public static List<ViewableTarget> ListViewable()
    {
        var list = new List<ViewableTarget>();
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return list;
        var seen = new HashSet<nint>();
        foreach (var slot in Slots)
        {
            var tex = *(Texture**)((byte*)rtm + slot.Offset);
            if (tex == null || tex->D3D11ShaderResourceView == null || !seen.Add((nint)tex)) continue;
            if (!TryGetD3DDesc(tex, out var d)) continue;
            if (d.ArraySize != 1 || d.SampleCount != 1 || (d.BindFlags & 0x8) == 0) continue;
            if (d.Format is 42 or 57 or 62) continue; // R32_UINT, R16_UINT, R8_UINT
            list.Add(new ViewableTarget(slot.Offset, slot.Name, Describe(tex)));
        }
        return list;
    }

    public static bool TryGetD3DDesc(Texture* tex, out D3D11Texture2DDesc desc)
    {
        desc = default;
        if (tex == null || tex->D3D11Texture2D == null) return false;
        var d3d = tex->D3D11Texture2D;
        // ID3D11Texture2D vtable: IUnknown(3) + ID3D11DeviceChild(4) + ID3D11Resource(3) => GetDesc is slot 10.
        var getDesc = (delegate* unmanaged<void*, D3D11Texture2DDesc*, void>)(*(void***)d3d)[10];
        fixed (D3D11Texture2DDesc* p = &desc) getDesc(d3d, p);
        return true;
    }

    /// <summary>One-line description: size, game format, real DXGI format, bind flags.</summary>
    public static string Describe(Texture* tex)
    {
        if (tex == null) return "(null)";
        var sb = new StringBuilder();
        sb.Append($"{tex->ActualWidth}x{tex->ActualHeight} {tex->TextureFormat}");
        if (TryGetD3DDesc(tex, out var d))
        {
            sb.Append($" | DXGI {DxgiName(d.Format)}");
            if (d.ArraySize > 1) sb.Append($" array={d.ArraySize}");
            if (d.SampleCount > 1) sb.Append($" msaa={d.SampleCount}");
            sb.Append($" bind={BindFlags(d.BindFlags)}");
        }
        return sb.ToString();
    }

    /// <summary>
    /// The camera for the frame being rendered. The render thread draws a frame while the game thread is
    /// already updating the next one, so the LIVE camera can be a frame ahead of the depth buffer we read:
    /// positions rebuilt from depth are then wrong while the camera turns (worse with distance), which
    /// showed as dark flickering areas. By default this returns a copy taken on the game thread at the start
    /// of its update (before the camera moves on). Copies are double-buffered so the render thread never
    /// reads one being written.
    /// </summary>
    public static RenderCamera* GetRenderCamera()
    {
        if (UseCameraSnapshot && published >= 0) return Snapshot(drawn >= 0 ? drawn : published);
        return LiveCamera();
    }

    public static RenderCamera* LiveCamera()
    {
        var mgr = SceneCameraManager.Instance();
        if (mgr == null) return null;
        var cam = mgr->CurrentCamera;
        return cam == null ? null : cam->RenderCamera;
    }

    /// <summary>Use the game-thread camera copy (true) or the live camera (false). See GetRenderCamera.</summary>
    public static volatile bool UseCameraSnapshot = true;
    /// <summary>Camera to the player's chest, world units (game thread, each update); -1 when unknown.</summary>
    public static volatile float PlayerFocusDistance = -1;

    private const int Kept = 8;
    private static readonly nint snapshots = (nint)NativeMemory.AllocZeroed((nuint)(sizeof(RenderCamera) * Kept));
    private static volatile int published = -1;
    private static RenderCamera* Snapshot(int i) => (RenderCamera*)snapshots + i % Kept;

    /// <summary>The number of the latest snapshot (counts up with every game update); -1 = none yet.</summary>
    public static int LatestMoment => published;
    /// <summary>Render thread: the snapshot this frame is drawn from, found by its camera; -1 = not (yet) known.</summary>
    public static int DrawnMoment => drawn;
    private static volatile int drawn = -1;
    private static int frames, lead = int.MinValue;
    /// <summary>Frames whose moment was found, and frames where no snapshot had the drawn camera.</summary>
    public static int MomentsFound, MomentsMissed;

    /// <summary>Game thread, at the start of each framework update: keep the camera the last update produced.</summary>
    public static bool TryCameraPosition(out System.Numerics.Vector3 at)
    {
        at = default;
        var live = LiveCamera();
        if (live == null) return false;
        var view = *(System.Numerics.Matrix4x4*)&live->ViewMatrix;
        view.M14 = view.M24 = view.M34 = 0; view.M44 = 1;              // the last column reads as 0
        if (!System.Numerics.Matrix4x4.Invert(view, out var inverse)) return false;
        at = inverse.Translation;
        return float.IsFinite(at.X + at.Y + at.Z);
    }

    public static void SnapshotCamera()
    {
        var live = LiveCamera();
        if (live == null) return;
        var next = published + 1;
        Buffer.MemoryCopy(live, Snapshot(next), sizeof(RenderCamera), sizeof(RenderCamera));
        published = next;
    }

    /// <summary>
    /// Render thread, at the first scene draw of a frame: which snapshot is this frame? The game's two threads keep no
    /// fixed distance (sometimes one update, sometimes two), so "the latest" is now and then a frame off. The camera the
    /// game draws with says it exactly. With a still camera several fit: then the one at the usual distance.
    /// </summary>
    /// <param name="block">The game's CameraParameter block; starts with the view matrix, 3 rows of 4, world to view.</param>
    public static void MatchDrawnCamera(nint block)
    {
        if (drawn >= 0 || published < 0) return;
        // Copied by Windows, which answers "can't" for a bad address; reading it ourselves would take the game down.
        var rows = stackalloc float[12];
        if (!ReadProcessMemory(-1, block, rows, 48, out var got) || got != 48) return;
        int last = published, best = -1;
        for (var n = last; n > last - Kept + 2 && n >= 0; n--)         // the two oldest may be being overwritten
        {
            var v = Snapshot(n)->ViewMatrix;
            var off = MathF.Abs(rows[0] - v.M11) + MathF.Abs(rows[1] - v.M21) + MathF.Abs(rows[2] - v.M31) + MathF.Abs(rows[4] - v.M12) + MathF.Abs(rows[5] - v.M22) +
                      MathF.Abs(rows[3] - v.M41) + MathF.Abs(rows[7] - v.M42) + MathF.Abs(rows[11] - v.M43);
            if (off > 0.0005f) continue;
            if (best < 0) best = n;
            else if (n - frames == lead) best = n;
        }
        if (best < 0) return;
        drawn = best;
        lead = best - frames;
    }

    [DllImport("kernel32.dll")]
    private static extern bool ReadProcessMemory(nint process, nint address, void* to, nuint size, out nuint read);

    /// <summary>Render thread, at Present.</summary>
    public static void EndMoment()
    {
        if (drawn >= 0) MomentsFound++; else MomentsMissed++;
        drawn = -1;
        frames++;
    }

    /// <summary>Full text report: device, render targets, camera. Also served over IPC.</summary>
    public static string BuildReport()
    {
        var sb = new StringBuilder();
        var dev = Device.Instance();
        sb.AppendLine("=== Device ===");
        if (dev == null) { sb.AppendLine("Device not available"); return sb.ToString(); }
        sb.AppendLine($"ID3D11Device*        0x{(nint)dev->D3D11Forwarder:X}");
        sb.AppendLine($"ID3D11DeviceContext* 0x{(nint)dev->D3D11DeviceContext:X}");
        sb.AppendLine($"FeatureLevel 0x{dev->D3DFeatureLevel:X}  Vendor 0x{dev->VendorId:X4} Device 0x{dev->DeviceId:X4}");
        sb.AppendLine($"Window {dev->Width}x{dev->Height}  Gamma {dev->GammaCorrection}");

        var rtm = RenderTargetManager.Instance();
        if (rtm != null)
        {
            sb.AppendLine();
            sb.AppendLine("=== RenderTargetManager ===");
            sb.AppendLine($"Resolution {rtm->Resolution_Width}x{rtm->Resolution_Height}  RenderHeight {rtm->RenderHeight}  " +
                          $"UpscalerScale {rtm->UpscalerRenderScale}  RezoScale {rtm->GraphicsRezoScale}");
            sb.AppendLine($"ShadowMap {rtm->ShadowMap_Width}x{rtm->ShadowMap_Height}  Near {rtm->NearShadowMap_Width}x{rtm->NearShadowMap_Height}  " +
                          $"Far {rtm->FarShadowMap_Width}x{rtm->FarShadowMap_Height}");
            var seen = new HashSet<nint>();
            foreach (var slot in Slots)
            {
                var tex = *(Texture**)((byte*)rtm + slot.Offset);
                if (tex == null) continue;
                var dup = seen.Add((nint)tex) ? "" : " (same texture as an earlier slot)";
                sb.AppendLine($"  +0x{slot.Offset:X3} {slot.Name,-34} {Describe(tex)}{dup}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("=== Sun shadow camera (EnvManager.ShadowCamera) ===");
        var env = FFXIVClientStructs.FFXIV.Client.Graphics.Environment.EnvManager.Instance();
        if (env == null) sb.AppendLine("EnvManager not available");
        else
        {
            var sc = &env->ShadowCamera;
            sb.AppendLine($"DayTimeSeconds {env->DayTimeSeconds}  ActiveWeather {env->ActiveWeather}");
            sb.AppendLine($"IsOrtho {sc->IsOrtho}  OrthoHeight {sc->OrthoHeight}  Near {sc->NearPlane}  Far {sc->FarPlane}  " +
                          $"FoV {sc->FoV}  Aspect {sc->AspectRatio}  StandardZ {sc->StandardZ}  FiniteFarPlane {sc->FiniteFarPlane}");
            sb.AppendLine($"Origin {(Vector3)sc->Origin}");
            AppendMatrix(sb, "ViewMatrix", sc->ViewMatrix);
            AppendMatrix(sb, "ProjectionMatrix", sc->ProjectionMatrix);
            AppendMatrix(sb, "ProjectionMatrix2", sc->ProjectionMatrix2);
        }

        sb.AppendLine();
        sb.AppendLine("=== Camera ===");
        var cam = GetRenderCamera();
        if (cam == null) sb.AppendLine("No render camera");
        else
        {
            sb.AppendLine($"FoV {cam->FoV}  Aspect {cam->AspectRatio}  Near {cam->NearPlane}  Far {cam->FarPlane}  " +
                          $"IsOrtho {cam->IsOrtho}  StandardZ {cam->StandardZ}  FiniteFarPlane {cam->FiniteFarPlane}");
            sb.AppendLine($"Origin {cam->Origin}");
            AppendMatrix(sb, "ViewMatrix", cam->ViewMatrix);
            AppendMatrix(sb, "ProjectionMatrix", cam->ProjectionMatrix);
            AppendMatrix(sb, "ProjectionMatrix2", cam->ProjectionMatrix2);
            sb.AppendLine("Depth probe (NDC z for a point straight ahead at distance d, row-vector convention):");
            foreach (var p in new[] { ("ProjectionMatrix", cam->ProjectionMatrix), ("ProjectionMatrix2", cam->ProjectionMatrix2) })
            {
                sb.Append($"  {p.Item1}:");
                foreach (var d in new[] { cam->NearPlane, 1f, 10f, 100f, 1000f })
                    sb.Append($"  d={d}: {NdcZ(p.Item2, -d):0.#####}");
                sb.AppendLine();
            }
            sb.AppendLine("  (near ~1 and far ~0 => reversed depth; near ~0 and far ~1 => standard depth)");
        }
        return sb.ToString();
    }

    private static float NdcZ(Matrix4x4 proj, float viewZ)
    {
        var clip = Vector4.Transform(new Vector4(0, 0, viewZ, 1), proj);
        return clip.W == 0 ? float.NaN : clip.Z / clip.W;
    }

    private static void AppendMatrix(StringBuilder sb, string name, Matrix4x4 m)
    {
        sb.AppendLine($"{name}:");
        sb.AppendLine($"  [{m.M11,10:0.####} {m.M12,10:0.####} {m.M13,10:0.####} {m.M14,10:0.####}]");
        sb.AppendLine($"  [{m.M21,10:0.####} {m.M22,10:0.####} {m.M23,10:0.####} {m.M24,10:0.####}]");
        sb.AppendLine($"  [{m.M31,10:0.####} {m.M32,10:0.####} {m.M33,10:0.####} {m.M34,10:0.####}]");
        sb.AppendLine($"  [{m.M41,10:0.####} {m.M42,10:0.####} {m.M43,10:0.####} {m.M44,10:0.####}]");
    }

    private static string BindFlags(uint f)
    {
        var parts = new List<string>();
        if ((f & 0x8) != 0) parts.Add("SRV");
        if ((f & 0x20) != 0) parts.Add("RTV");
        if ((f & 0x40) != 0) parts.Add("DSV");
        if ((f & 0x80) != 0) parts.Add("UAV");
        return parts.Count == 0 ? $"0x{f:X}" : string.Join("|", parts);
    }

    private static readonly Dictionary<uint, string> DxgiNames = new()
    {
        [0] = "UNKNOWN", [1] = "R32G32B32A32_TYPELESS", [2] = "R32G32B32A32_FLOAT", [9] = "R16G16B16A16_TYPELESS",
        [10] = "R16G16B16A16_FLOAT", [11] = "R16G16B16A16_UNORM", [13] = "R16G16B16A16_SNORM", [15] = "R32G32_TYPELESS",
        [16] = "R32G32_FLOAT", [19] = "R32G8X24_TYPELESS", [20] = "D32_FLOAT_S8X24_UINT", [21] = "R32_FLOAT_X8X24_TYPELESS",
        [23] = "R10G10B10A2_TYPELESS", [24] = "R10G10B10A2_UNORM", [26] = "R11G11B10_FLOAT", [27] = "R8G8B8A8_TYPELESS",
        [28] = "R8G8B8A8_UNORM", [29] = "R8G8B8A8_UNORM_SRGB", [33] = "R16G16_TYPELESS", [34] = "R16G16_FLOAT",
        [35] = "R16G16_UNORM", [37] = "R16G16_SNORM", [39] = "R32_TYPELESS", [40] = "D32_FLOAT", [41] = "R32_FLOAT",
        [42] = "R32_UINT", [44] = "R24G8_TYPELESS", [45] = "D24_UNORM_S8_UINT", [46] = "R24_UNORM_X8_TYPELESS",
        [48] = "R8G8_TYPELESS", [49] = "R8G8_UNORM", [53] = "R16_TYPELESS", [54] = "R16_FLOAT", [55] = "D16_UNORM",
        [56] = "R16_UNORM", [57] = "R16_UINT", [60] = "R8_TYPELESS", [61] = "R8_UNORM", [62] = "R8_UINT", [65] = "A8_UNORM",
        [71] = "BC1_UNORM", [74] = "BC2_UNORM", [77] = "BC3_UNORM", [80] = "BC4_UNORM", [83] = "BC5_UNORM",
        [87] = "B8G8R8A8_UNORM", [88] = "B8G8R8X8_UNORM", [90] = "B8G8R8A8_TYPELESS", [91] = "B8G8R8A8_UNORM_SRGB",
        [95] = "BC6H_UF16", [96] = "BC6H_SF16", [98] = "BC7_UNORM",
    };

    public static string DxgiName(uint fmt) => DxgiNames.TryGetValue(fmt, out var n) ? n : $"#{fmt}";
}
