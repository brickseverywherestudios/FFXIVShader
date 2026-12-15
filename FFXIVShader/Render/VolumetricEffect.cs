using System;
using System.Numerics;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Effect #3: volumetric sunlight (god rays / sunlit haze), plus a shadow check view.
///
/// Shadow lookup (shared): a view-space position goes through each cascade's transform (copied
/// from the game every frame by <see cref="SunShadow"/>); the first cascade whose (u, v, depth)
/// lands inside 0..1 is used, and its depth is compared with the game's shadow atlas Unk128
/// (5 slices of 2048x2048 stacked vertically). Two details are still unverified and are therefore
/// settings: whether v is flipped inside a slice, and the comparison direction.
///
/// Shadow check view (debug): just before the UI, the left half shows the game's own sun-shadow
/// mask (Unk48), the right half ours, with red where they disagree.
///
/// Volumetric light: at the start of the game's bloom/exposure chain (HDR scene complete), march
/// each view ray in steps, adding light wherever the sample point is in sunlight, weighted by a
/// forward-scattering phase function and the haze density; then a depth-aware blur and a
/// fog-style composite into Unk68 (scene * transmittance + scattered light).
/// </summary>
public sealed unsafe class VolumetricEffect : IDisposable
{
    public VolumetricSettings Settings;
    public volatile bool ShowShadowCheck;

    public string Status { get; private set; } = "Off.";
    public string CheckStatus { get; private set; } = "";
    public SunShadow Sun { get; }
    public ShadowDump Dump { get; }

    private readonly FullscreenPass marchPass, compositePass, checkPass;
    private readonly OwnTexture scatter = new(DXGI_FORMAT_R16G16B16A16_FLOAT);
    // The game reuses Unk48 later in the frame, so the check view keeps a copy taken as lighting starts.
    private readonly OwnTexture maskCopy = new(DXGI_FORMAT_R8_UNORM);
    private bool maskCopied;
    private ID3D11DeviceContext* ctx;
    private ID3D11Device* device;

    private bool lightingSeen, transparentSeen, done, checkDrawn, ranThisFrame;
    private bool ranLastFrame;

    private static readonly int LightDiffuseOffset = RenderInfo.OffsetOf("LightDiffuse");
    private static readonly int UnkE0Offset = RenderInfo.OffsetOf("UnkE0");
    private static readonly int Unk260Offset = RenderInfo.OffsetOf("Unk260");
    private static readonly int Unk68Offset = RenderInfo.OffsetOf("Unk68");
    private static readonly int Unk48Offset = RenderInfo.OffsetOf("Unk48");

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float P11, P22, Near, Width;
        public float Height, MaxDistance, Density, Anisotropy;
        public Vector3 Color; public float Intensity;
        public int Steps, FlipSliceV, CompareGreater; public float ShadowBias;
        public Vector4 InvView0, InvView1, InvView2, InvView3; // view -> world (row-vector convention)
        public float HeightFalloff, CameraHeight, Pad0, Pad1;
    }

    // Shared: constants, view-space reconstruction, sun shadow lookup.
    private const string Common = @"
Texture2D<float> Depth : register(t0);
Texture2D<float> ShadowAtlas : register(t1);
SamplerState PointSamp : register(s0);
SamplerState LinearSamp : register(s1);
cbuffer Params : register(b0)
{
    float P11; float P22; float Near; float Width;
    float Height; float MaxDistance; float Density; float Anisotropy;
    float3 Color; float Intensity;
    int Steps; int FlipSliceV; int CompareGreater; float ShadowBias;
    float4 InvView0; float4 InvView1; float4 InvView2; float4 InvView3;
    float HeightFalloff; float CameraHeight; float Pad0; float Pad1;
};
// Copies of the game's per-cascade constants (rows 0-2: view -> shadow u, v, depth) and sun data.
cbuffer Cascade0 : register(b1) { float4 K0[8]; };
cbuffer Cascade1 : register(b2) { float4 K1[8]; };
cbuffer Cascade2 : register(b3) { float4 K2[8]; };
cbuffer Cascade3 : register(b4) { float4 K3[8]; };
cbuffer Cascade4 : register(b5) { float4 K4[8]; };
cbuffer SunData  : register(b6) { float4 SunRows[32]; };

float3 SunDirView() { return normalize(SunRows[1].xyz); }   // towards the sun, view space

float LinearDistance(float d) { return d > 0 ? Near / d : 1e6; }

float3 ViewPos(float2 uv)
{
    float dist = LinearDistance(Depth.SampleLevel(PointSamp, uv, 0));
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    return float3(ndc.x * dist / P11, ndc.y * dist / P22, -dist);
}

float3 ViewRay(float2 uv)
{
    float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
    return normalize(float3(ndc.x / P11, ndc.y / P22, -1));
}

float3 ToShadow(int k, float4 p)
{
    if (k == 0) return float3(dot(K0[0], p), dot(K0[1], p), dot(K0[2], p));
    if (k == 1) return float3(dot(K1[0], p), dot(K1[1], p), dot(K1[2], p));
    if (k == 2) return float3(dot(K2[0], p), dot(K2[1], p), dot(K2[2], p));
    if (k == 3) return float3(dot(K3[0], p), dot(K3[1], p), dot(K3[2], p));
    return float3(dot(K4[0], p), dot(K4[1], p), dot(K4[2], p));
}

// Row 6 of each cascade's constants: (from, to) view distance it covers.
float2 CascadeRange(int k)
{
    if (k == 0) return K0[6].xy;
    if (k == 1) return K1[6].xy;
    if (k == 2) return K2[6].xy;
    if (k == 3) return K3[6].xy;
    return K4[6].xy;
}

// 1 = sunlit, 0 = in shadow. Matches the game's own shadow-mask shader (decoded from its
// bytecode, verified at 97-98% pixel agreement): the cascade is chosen by view distance
// (row 6), its matrix maps straight into the whole atlas (no slice offset), and a point is lit
// when its depth <= the stored depth. Beyond the last cascade (300 m) counts as lit.
float SunVisibility(float3 viewPos, int taps)
{
    float4 p = float4(viewPos, 1);
    float dist = -viewPos.z;
    float result = 1;
    bool found = false;
    float2 texel = float2(1.0 / 2048.0, 1.0 / 10240.0);
    [unroll] for (int k = 0; k < 5; k++)
    {
        float2 range = CascadeRange(k);
        if (!found && dist > range.x && dist < range.y)
        {
            found = true;
            float3 s = ToShadow(k, p);
            float z = saturate(s.z) - ShadowBias;
            float lit = 0;
            [unroll] for (int t = 0; t < 4; t++)
            {
                if (t < taps)
                {
                    float2 o = taps > 1 ? (float2(t & 1, t >> 1) - 0.5) * texel : float2(0, 0);
                    lit += z <= ShadowAtlas.SampleLevel(PointSamp, s.xy + o, 0) ? 1.0 : 0.0;
                }
            }
            result = lit / taps;
        }
    }
    return result;
}

static const float Bayer[16] = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };
";

    private const string MarchHlsl = Common + @"
float Phase(float cosTheta, float g)
{
    float g2 = g * g;
    return (1 - g2) / (12.5663706 * pow(max(1 + g2 - 2 * g * cosTheta, 1e-4), 1.5));
}

// Output: rgb = scattered light, a = transmittance (how much of the scene still shows through).
float4 PSMain(VsOut i) : SV_Target
{
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    float3 dir = ViewRay(i.uv);
    float len = d > 0 ? min(length(ViewPos(i.uv)), MaxDistance) : MaxDistance;

    uint2 q = uint2(i.pos.xy) % 4;
    float jitter = (Bayer[q.y * 4 + q.x] + 0.5) / 16;
    float stepLen = len / Steps;
    float phase = Phase(dot(dir, SunDirView()), Anisotropy);
    float worldDirY = dot(float4(dir, 0), float4(InvView0.y, InvView1.y, InvView2.y, 0));

    float3 light = 0;
    float transmittance = 1;
    [loop] for (int s = 0; s < Steps; s++)
    {
        float t = (s + jitter) * stepLen;
        float heightAboveCam = worldDirY * t;
        float density = Density * exp(-max(heightAboveCam, -50) * HeightFalloff);
        float lit = SunVisibility(dir * t, 1);
        light += lit * density * transmittance * stepLen;
        transmittance *= exp(-density * stepLen);
    }
    return float4(light * phase * Color * Intensity, transmittance);
}";

    private const string CompositeHlsl = Common + @"
Texture2D<float4> Scatter : register(t2);

float4 PSMain(VsOut i) : SV_Target
{
    // Depth-aware 4x4 blur removes the 4x4 jitter pattern without bleeding across edges.
    float2 texel = float2(1 / Width, 1 / Height);
    float centre = LinearDistance(Depth.SampleLevel(PointSamp, i.uv, 0));
    float4 sum = 0; float weight = 0;
    [unroll] for (int y = -2; y <= 1; y++)
    [unroll] for (int x = -2; x <= 1; x++)
    {
        float2 uv = i.uv + float2(x, y) * texel;
        float dist = LinearDistance(Depth.SampleLevel(PointSamp, uv, 0));
        float w = exp(-abs(dist - centre) / (centre * 0.05 + 0.05));
        sum += Scatter.SampleLevel(PointSamp, uv, 0) * w;
        weight += w;
    }
    return sum / max(weight, 1e-4);     // blended: scene * a + rgb
}";

    private const string CheckHlsl = Common + @"
Texture2D<float> GameMask : register(t2);

float4 PSMain(VsOut i) : SV_Target
{
    float d = Depth.SampleLevel(PointSamp, i.uv, 0);
    float game = GameMask.SampleLevel(PointSamp, i.uv, 0);
    if (d <= 0) return float4(0.2, 0.3, 0.5, 1);                    // sky
    float ours = SunVisibility(ViewPos(i.uv), 4);
    if (i.uv.x < 0.5) return float4(game.xxx, 1);                    // left: game's own mask
    if (abs(i.uv.x - 0.5) < 0.0015) return float4(1, 1, 1, 1);
    if (abs(ours - game) > 0.5) return float4(1, 0.1, 0.1, 1);       // red: disagreement
    return float4(ours.xxx, 1);                                      // right: ours
}";

    public VolumetricEffect(VolumetricSettings settings, string captureDir)
    {
        Settings = settings;
        Dump = new ShadowDump(captureDir);
        Sun = new SunShadow();
        marchPass = new FullscreenPass("Volumetric march", MarchHlsl, sizeof(Params), FullscreenPass.WriteAll());
        compositePass = new FullscreenPass("Volumetric composite", CompositeHlsl, sizeof(Params), FullscreenPass.TransmitAndAdd());
        checkPass = new FullscreenPass("Shadow check", CheckHlsl, sizeof(Params), FullscreenPass.OverwriteRgb());
        try { D3DUtil.GetGameDevice(out ctx, out device); }
        catch (Exception e) { Status = "Init failed: " + e.Message; }
        foreach (var p in new[] { marchPass, compositePass, checkPass })
            if (!p.Ready) Status = "Init failed: " + p.Error;
    }

    private bool Ready => marchPass.Ready && compositePass.Ready && checkPass.Ready && device != null;

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        Sun.OnSetTarget(cmd);
        var s = Settings;
        if (!Ready || !(s.Enabled || ShowShadowCheck || Dump.Requested) || cmd->RenderTargetCount < 1) return;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var target = (nint)cmd->RenderTargets[0].Value;

        if (target == (nint)RenderInfo.TextureAt(rtm, LightDiffuseOffset))
        {
            if (!lightingSeen && ShowShadowCheck) CopyGameMask(rtm);
            if (!lightingSeen && Dump.Requested) QueueDump(rtm);
            lightingSeen = true;
        }
        if (lightingSeen && target == (nint)RenderInfo.TextureAt(rtm, UnkE0Offset)) transparentSeen = true;

        // HDR scene complete, bloom/exposure about to start: add the volumetric light.
        if (s.Enabled && !done && transparentSeen && target == (nint)RenderInfo.TextureAt(rtm, Unk260Offset))
        {
            done = true;
            RunVolumetric(rtm);
        }

        // Shadow check view, just before the UI.
        if (ShowShadowCheck && !checkDrawn)
        {
            var dev = Device.Instance();
            if (dev != null && dev->SwapChain != null && target == (nint)dev->SwapChain->BackBuffer)
            {
                checkDrawn = true;
                DrawCheck(rtm);
            }
        }
    }

    private Params MakeParams(GameTexture* size)
    {
        var s = Settings;
        var cam = RenderInfo.GetRenderCamera();
        var p = new Params
        {
            P11 = cam != null ? cam->ProjectionMatrix.M11 : 1.37f,
            P22 = cam != null ? cam->ProjectionMatrix.M22 : 2.43f,
            Near = cam != null ? cam->NearPlane : 0.1f,
            Width = size->ActualWidth,
            Height = size->ActualHeight,
            MaxDistance = Math.Max(5f, s.MaxDistance),
            Density = Math.Max(0f, s.Density),
            Anisotropy = Math.Clamp(s.Anisotropy, -0.95f, 0.95f),
            Color = s.Color,
            Intensity = Math.Max(0f, s.Intensity),
            Steps = Math.Clamp(s.Steps, 4, 96),
            FlipSliceV = s.FlipSliceV ? 1 : 0,
            CompareGreater = s.CompareGreater ? 1 : 0,
            ShadowBias = s.ShadowBias,
            HeightFalloff = Math.Max(0f, s.HeightFalloff),
        };
        if (cam != null)
        {
            // Inverse of the camera's view matrix (row-vector convention; its 4th column reads as 0).
            var v = (Matrix4x4)cam->ViewMatrix;
            v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
            if (Matrix4x4.Invert(v, out var inv))
            {
                p.InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0);
                p.InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0);
                p.InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0);
                p.InvView3 = new Vector4(inv.M41, inv.M42, inv.M43, 1);
                p.CameraHeight = inv.M42;
            }
        }
        return p;
    }

    private void RunVolumetric(RenderTargetManager* rtm)
    {
        Span<nint> cbs = stackalloc nint[6];
        if (!Sun.TryGetBuffers(cbs)) { Status = $"Waiting for sun shadows ({Sun.CascadesThisFrame}/5 cascades seen this frame)."; return; }
        var depth = rtm->DepthStencil;
        var scene = RenderInfo.TextureAt(rtm, Unk68Offset);
        var atlas = Sun.AtlasSrv;
        if (depth == null || scene == null || atlas == 0) { Status = "Skipped: a required texture is missing."; return; }
        if (!scatter.Ensure(device, depth->ActualWidth, depth->ActualHeight)) { Status = "Could not create scatter texture."; return; }

        var p = MakeParams(depth);
        var depthSrv = FullscreenPass.Srv(depth);
        Span<nint> marchIn = stackalloc nint[] { depthSrv, atlas };
        if (!marchPass.Draw(scatter, marchIn, &p, cbs)) { Status = "March pass: " + marchPass.Error; return; }
        Span<nint> compIn = stackalloc nint[] { depthSrv, atlas, (nint)scatter.Srv };
        if (!compositePass.Draw(scene, compIn, &p, cbs)) { Status = "Composite pass: " + compositePass.Error; return; }
        ranThisFrame = true;
        Status = "Running.";
    }

    private void QueueDump(RenderTargetManager* rtm)
    {
        Span<nint> cbs = stackalloc nint[6];
        if (!Sun.TryGetBuffers(cbs)) return; // try again next frame
        var depth = rtm->DepthStencil;
        var mask = RenderInfo.TextureAt(rtm, Unk48Offset);
        var atlas = RenderInfo.TextureAt(rtm, RenderInfo.OffsetOf("Unk128"));
        if (depth == null || mask == null || atlas == null) return;

        var cam = RenderInfo.GetRenderCamera();
        var meta = new System.Text.StringBuilder();
        meta.AppendLine($"cascadesThisFrame {Sun.CascadesThisFrame}");
        if (cam != null)
        {
            meta.AppendLine($"P11 {cam->ProjectionMatrix.M11.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}");
            meta.AppendLine($"P22 {cam->ProjectionMatrix.M22.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}");
            meta.AppendLine($"Near {cam->NearPlane.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}");
            var v = (Matrix4x4)cam->ViewMatrix;
            meta.AppendLine($"View {v.M11} {v.M12} {v.M13} | {v.M21} {v.M22} {v.M23} | {v.M31} {v.M32} {v.M33} | {v.M41} {v.M42} {v.M43}");
        }
        Dump.Queue(ctx, device,
            new[] { ("depth.bin", (nint)depth->D3D11Texture2D), ("mask.bin", (nint)mask->D3D11Texture2D), ("atlas.bin", (nint)atlas->D3D11Texture2D) },
            new[] { ("cascade0.txt", cbs[0]), ("cascade1.txt", cbs[1]), ("cascade2.txt", cbs[2]),
                    ("cascade3.txt", cbs[3]), ("cascade4.txt", cbs[4]), ("sun.txt", cbs[5]) },
            meta.ToString());
    }

    private void CopyGameMask(RenderTargetManager* rtm)
    {
        maskCopied = false;
        var mask = RenderInfo.TextureAt(rtm, Unk48Offset);
        if (mask == null || mask->D3D11Texture2D == null) return;
        if (!maskCopy.Ensure(device, mask->ActualWidth, mask->ActualHeight)) return;
        ctx->CopyResource((ID3D11Resource*)maskCopy.Texture, (ID3D11Resource*)mask->D3D11Texture2D);
        maskCopied = true;
    }

    private void DrawCheck(RenderTargetManager* rtm)
    {
        Span<nint> cbs = stackalloc nint[6];
        if (!Sun.TryGetBuffers(cbs)) { CheckStatus = $"No sun shadow data this frame ({Sun.CascadesThisFrame}/5 cascades)."; return; }
        var depth = rtm->DepthStencil;
        var atlas = Sun.AtlasSrv;
        if (depth == null || !maskCopied || atlas == 0) { CheckStatus = "A required texture is missing."; return; }
        var p = MakeParams(rtm->ToneAdjustSource);
        Span<nint> inputs = stackalloc nint[] { FullscreenPass.Srv(depth), atlas, (nint)maskCopy.Srv };
        CheckStatus = checkPass.Draw(rtm->ToneAdjustSource, inputs, &p, cbs) ? "Showing." : "Failed: " + checkPass.Error;
    }

    /// <summary>Render thread, once per frame from the Present hook.</summary>
    public void OnPresent()
    {
        ranLastFrame = ranThisFrame;
        ranThisFrame = false;
        lightingSeen = transparentSeen = done = checkDrawn = false;
        Dump.ReadbackIfPending(ctx);
        Sun.OnPresent();
        if (!Ready) return;
        if (!Settings.Enabled) Status = "Off.";
        else if (!ranLastFrame && Status == "Running.") Status = "Waiting: the expected passes were not seen this frame.";
    }

    public void Dispose()
    {
        marchPass.Dispose();
        compositePass.Dispose();
        checkPass.Dispose();
        scatter.Dispose();
        maskCopy.Dispose();
        Sun.Dispose();
        D3DUtil.Release(ref device);
        D3DUtil.Release(ref ctx);
    }
}
