using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Milestone 1, third test (docs/renderer-plan.md): NVIDIA Ray Reconstruction inside the game, with the game's live
/// depth, motion and materials. The game's finished solid picture gets heavy artificial grain (3 of 4 pixels black, the
/// rest 4 times too bright: what one light path per pixel looks like), then the denoiser must bring it back.
/// Mode 1 shows the grain, mode 2 the repaired picture. Runs at "cut 2" (see <see cref="RendererTests"/>).
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class RayReconstructionTest : IDisposable
{
    public volatile int Mode;
    public string Status { get; private set; } = "Off.";

    private readonly RtScene rt;
    private readonly string folder, logFolder;
    private readonly FullscreenPass prepare, compose;
    private readonly Streamline streamline = new();
    private Dx12Bridge.SharedTexture?[] tex = new Dx12Bridge.SharedTexture?[7];   // the Prepare outputs, then the result
    private static readonly DXGI_FORMAT[] Formats =
    {
        DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT,
        DXGI_FORMAT_R16G16_FLOAT, DXGI_FORMAT_R32_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT,
    };
    private static readonly int VelocityOffset = RenderInfo.OffsetOf("Velocity");
    private uint frame, width, height;
    private bool failed, ranThisFrame, ranLastFrame;
    private Matrix4x4 lastViewProjection;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params { public int Output; public uint Frame; public Vector2 Pad; }

    private const string PrepareHlsl = @"
Texture2D<float4> Scene : register(t0);
Texture2D<float4> G0 : register(t1);
Texture2D<float4> G1 : register(t2);
Texture2D<float4> G2 : register(t3);
Texture2D<float2> Velocity : register(t4);
Texture2D<float> Depth : register(t5);
cbuffer Params : register(b0) { int Output; uint Frame; float2 Pad; };
uint Hash(uint x) { x ^= x >> 16; x *= 0x7feb352d; x ^= x >> 15; x *= 0x846ca68b; x ^= x >> 16; return x; }

float4 PSMain(VsOut i) : SV_Target
{
    int3 p = int3(i.pos.xy, 0);
    float d = Depth.Load(p);
    float3 albedo = G2.Load(p).rgb; albedo *= albedo;
    if (Output == 0)                                                       // the picture, ruined
    {
        float3 c = Scene.Load(p).rgb;
        if (d <= 0) return float4(c, 1);
        uint h = Hash(p.x + Hash(p.y + Hash(Frame)));
        return float4((h & 3) == 0 ? c * 4 : 0, 1);
    }
    if (Output == 1) return float4(d > 0 ? albedo : 1, 1);
    if (Output == 2) return float4(d > 0 ? lerp(0.04, albedo, G1.Load(p).b) : 0, 1);
    if (Output == 3)
    {
        float3 n = G0.Load(p).rgb * 2 - 1;
        return float4(d > 0 && dot(n, n) > 0.01 ? normalize(n) : float3(0, 0, 1), d > 0 ? G1.Load(p).g : 1);
    }
    if (Output == 4) return float4(Velocity.Load(p), 0, 0);                // last - this position, in screen fractions
    return d;
}";

    private const string ComposeHlsl = @"
Texture2D<float4> Result : register(t0);
Texture2D<float> Depth : register(t1);
cbuffer Params : register(b0) { int Output; uint Frame; float2 Pad; };
float4 PSMain(VsOut i) : SV_Target
{
    if (Depth.Load(int3(i.pos.xy, 0)) <= 0) discard;                       // the sky stays the game's
    return float4(max(Result.Load(int3(i.pos.xy, 0)).rgb, 0), 1);
}";

    /// <param name="nvidiaFolder">Holds NVIDIA's four files; not part of this repository (their licence).</param>
    public RayReconstructionTest(RtScene rt, string nvidiaFolder, string logFolder)
    {
        this.rt = rt;
        folder = nvidiaFolder;
        this.logFolder = logFolder;
        prepare = new FullscreenPass("RR test inputs", PrepareHlsl, sizeof(Params), FullscreenPass.WriteAll());
        compose = new FullscreenPass("RR test result", ComposeHlsl, sizeof(Params), FullscreenPass.OverwriteRgb());
    }

    /// <summary>Render thread, at the cut: the solid picture is complete in <paramref name="scene"/>.</summary>
    public void Run(RenderTargetManager* rtm, FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture* scene)
    {
        if (Mode == 0 || failed) return;
        var cam = RenderInfo.GetRenderCamera();
        var velocity = RenderInfo.TextureAt(rtm, VelocityOffset);
        if (cam == null || velocity == null || !rt.EnsureBridge()) { Status = "Something is missing: " + rt.Status; return; }
        var bridge = rt.Bridge!;
        if (!streamline.Ready)
        {
            var luid = bridge.Device->GetAdapterLuid();
            if (!streamline.Start(folder, bridge.Device, (byte*)&luid, logFolder)) { Fail(streamline.Error); return; }
            Plugin.Log.Information("Ray Reconstruction started next to the game.");
        }
        uint w = scene->ActualWidth, h = scene->ActualHeight;
        if (tex[0] == null || w != width || h != height)
        {
            bridge.WaitIdle();
            for (var i = 0; i < tex.Length; i++) { tex[i]?.Dispose(); tex[i] = bridge.CreateSharedTexture(w, h, Formats[i], dx12Writes: i == 6); }
            width = w; height = h; ranLastFrame = false;
        }

        Span<nint> inputs = stackalloc nint[]
        {
            FullscreenPass.Srv(scene), FullscreenPass.Srv(rtm->GBuffers[0].Value), FullscreenPass.Srv(rtm->GBuffers[1].Value),
            FullscreenPass.Srv(rtm->GBuffers[2].Value), FullscreenPass.Srv(velocity), FullscreenPass.Srv(rtm->DepthStencil),
        };
        var p = new Params { Frame = frame };
        for (var i = 0; i < 6; i++)
        {
            p.Output = i;
            if (!prepare.Draw(tex[i]!.View11, inputs, &p)) { Fail("inputs: " + prepare.Error); return; }
        }

        var view = PathTracerEffect.ViewOf(cam);
        var proj = new Matrix4x4(cam->ProjectionMatrix.M11, 0, 0, 0, 0, cam->ProjectionMatrix.M22, 0, 0, 0, 0, 0, -1, 0, 0, cam->NearPlane, 0);
        Matrix4x4.Invert(proj, out var projInverse);
        Matrix4x4.Invert(view, out var viewInverse);
        var viewProjection = view * proj;
        Matrix4x4.Invert(viewProjection, out var clipToWorld);
        var clipToLast = ranLastFrame ? clipToWorld * lastViewProjection : Matrix4x4.Identity;
        Matrix4x4.Invert(clipToLast, out var lastToClip);
        lastViewProjection = viewProjection;
        Vector3 Row(Matrix4x4 m, int r) => new(m[r, 0], m[r, 1], m[r, 2]);
        var c = new Streamline.Constants
        {
            ViewToClip = proj, ClipToView = projInverse, ClipToLens = Matrix4x4.Identity, ClipToPrevClip = clipToLast, PrevClipToClip = lastToClip,
            MotionScale = Vector2.One, CameraPos = Row(viewInverse, 3), CameraRight = Row(viewInverse, 0), CameraUp = Row(viewInverse, 1), CameraForward = -Row(viewInverse, 2),
            Near = cam->NearPlane, Far = 1e5f, Fov = 2 * MathF.Atan(1 / cam->ProjectionMatrix.M22), Aspect = w / (float)h, MotionInvalid = float.MaxValue,
            DepthInverted = 1, CameraMotionIncluded = 1, Reset = (byte)(ranLastFrame ? 0 : 1),
        };
        if (!streamline.SetOptions(w, h, 6, view, viewInverse)) { Fail(streamline.Error); return; }

        var ready = bridge.SignalFromDx11();
        var list = bridge.Begin();
        nint R(int i) => (nint)tex[i]!.Resource12;
        var ok = streamline.Evaluate(list, frame++, c, new[]   // shared textures rest in COMMON (0)
        {
            (Streamline.Buffer.Input, R(0), 0u, w, h), (Streamline.Buffer.Albedo, R(1), 0u, w, h), (Streamline.Buffer.SpecularAlbedo, R(2), 0u, w, h),
            (Streamline.Buffer.NormalRoughness, R(3), 0u, w, h), (Streamline.Buffer.Motion, R(4), 0u, w, h), (Streamline.Buffer.SpecularMotion, R(4), 0u, w, h),
            (Streamline.Buffer.Depth, R(5), 0u, w, h), (Streamline.Buffer.Output, R(6), 0u, w, h),
        });
        bridge.WaitInDx11(bridge.Submit(ready));
        ranThisFrame = true;
        if (!ok) { Fail(streamline.Error); return; }
        var removed = bridge.Device->GetDeviceRemovedReason();
        if (removed.FAILED) { Fail($"the graphics card dropped our DX12 device (0x{(uint)removed.Value:X8})"); return; }

        Span<nint> result = stackalloc nint[] { (nint)tex[Mode == 1 ? 0 : 6]!.View11.Srv, FullscreenPass.Srv(rtm->DepthStencil) };
        Status = compose.Draw(scene, result, &p) ? "Running." : "Result: " + compose.Error;
    }

    private void Fail(string why)
    {
        failed = true;
        Status = "Stopped: " + why;
        Plugin.Log.Error("Ray Reconstruction test stopped: " + why);
    }

    public void OnPresent()
    {
        if (ranThisFrame) streamline.EndFrame();
        ranLastFrame = ranThisFrame;
        ranThisFrame = false;
    }

    /// <summary>Before the DX12 bridge goes.</summary>
    public void Dispose()
    {
        rt.Bridge?.WaitIdle();
        streamline.Dispose();
        foreach (var t in tex) t?.Dispose();
        prepare.Dispose();
        compose.Dispose();
    }
}
