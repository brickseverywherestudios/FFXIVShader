using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D12_DESCRIPTOR_HEAP_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_DESCRIPTOR_HEAP_TYPE;
using static TerraFX.Interop.DirectX.D3D12_HEAP_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_BARRIER_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_STATES;
using static TerraFX.Interop.DirectX.D3D12_UAV_DIMENSION;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Our own renderer (docs/renderer-plan.md). At the one moment of the frame where everything solid is drawn and water,
/// effects and menus are not (<see cref="SceneCut"/>), it path traces all light on the solid surfaces
/// (Shaders/Core.hlsl), has NVIDIA Ray Reconstruction clean the result, and puts it in place of the game's picture.
/// The game gives: what is on screen, its materials, its motion. Never its light.
/// Sky, clouds and haze come from <see cref="VolumetricEffect"/>.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class CoreRenderer : IDisposable
{
    public CoreSettings Settings;
    public string Status { get; private set; } = "Off.";
    /// <summary>Numbers from the graphics card: the brightest solid pixel and the middle of the screen.</summary>
    public string Numbers { get; private set; } = "";
    public float Brightest { get; private set; }
    /// <summary>Our picture was shown in the last frame (outdoors, everything ready): the camera then is ours too.</summary>
    public bool LightsThePicture { get; private set; }
    private bool shownThisFrame;
    public readonly SceneCut Cut = new();

    private readonly RtScene rt;
    private readonly VolumetricEffect sky;
    private readonly string nvidiaFolder, logFolder;
    private readonly Streamline streamline = new();
    private readonly FullscreenPass hairDistancePass, composePass;

    private ID3D12RootSignature* rootSignature;
    private ID3D12PipelineState* pipeline;
    private ID3D12DescriptorHeap* heap;
    private ID3D12Resource* paramsRing, probe, probeZero, probeReadback;
    private byte* paramsMapped;
    private float* probeMapped;
    private ulong probeFence;

    private Dx12Bridge.SharedTexture? skyTex, sunTex, cloudTex, hairDistance, hair0, hair1, hair2, motion, colour, result;
    private nint albedo, shineAlbedo, normalRough, depth, hitDistance;   // guides, DX12 only
    private uint width, height;
    private int inputsGeneration = -1;
    private uint frame;
    private bool broken, ranThisFrame, ranLastFrame;
    private Matrix4x4 lastViewProjection;

    private static readonly int SceneOffset = RenderInfo.OffsetOf("Unk68");
    private static readonly int VelocityOffset = RenderInfo.OffsetOf("Velocity");
    private static readonly int HairDepthOffset = RenderInfo.OffsetOf("UnkE8");
    private static readonly int[] HairOffsets =
    {
        RenderInfo.OffsetOf("semitransparentGBuffers[0]"), RenderInfo.OffsetOf("semitransparentGBuffers[1]"), RenderInfo.OffsetOf("semitransparentGBuffers[2]"),
    };
    private const int ParamsSlot = 512;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float P11, P22, Width, Height;
        public Vector4 InvView0, InvView1, InvView2, InvView3, ViewX, ViewY, ViewZ;
        public Vector3 SunDir; public float SunCosAngle;
        public uint Frame, Bounces, Paths, Flags;
        public float Near, MaxDistance, EmissiveStrength; public uint View;
        public Vector4 CloudMap;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HairParams { public float P11, P22, Near, Pad; }

    // Camera distance of the see-through layer (its own depth buffer); 1e6 where nothing is drawn in it (its normals
    // are grey there).
    private const string HairDistanceHlsl = @"
Texture2D<float> Depth : register(t0);
Texture2D<float4> Hair0 : register(t1);
cbuffer Params : register(b0) { float P11; float P22; float Near; float Pad; };
float4 PSMain(VsOut i) : SV_Target
{
    int3 p = int3(i.pos.xy, 0);
    float d = Depth.Load(p);
    if (d <= 0 || all(abs(Hair0.Load(p).rgb - 0.5) < 0.01)) return 1e6;
    float z = Near / d;
    float2 ndc = float2(i.uv.x * 2 - 1, 1 - i.uv.y * 2);
    return length(float3(ndc.x * z / P11, ndc.y * z / P22, z)).xxxx;
}";

    private const string ComposeHlsl = @"
Texture2D<float4> Result : register(t0);
Texture2D<float> Depth : register(t1);
cbuffer Params : register(b0) { float4 Unused; };
float4 PSMain(VsOut i) : SV_Target
{
    if (Depth.Load(int3(i.pos.xy, 0)) <= 0) discard;      // sky
    return float4(max(Result.Load(int3(i.pos.xy, 0)).rgb, 0), 1);
}";

    /// <param name="nvidiaFolder">NVIDIA's four files (see <see cref="Streamline"/>); not part of this repository.</param>
    public CoreRenderer(CoreSettings settings, RtScene rt, VolumetricEffect sky, string nvidiaFolder, string logFolder)
    {
        Settings = settings;
        this.rt = rt;
        this.sky = sky;
        this.nvidiaFolder = nvidiaFolder;
        this.logFolder = logFolder;
        hairDistancePass = new FullscreenPass("Core hair distance", HairDistanceHlsl, sizeof(HairParams), FullscreenPass.WriteAll());
        composePass = new FullscreenPass("Core result", ComposeHlsl, 16, FullscreenPass.OverwriteRgb());
    }

    /// <summary>Render thread, before the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (cmd->RenderTargetCount < 1) return;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null || !Cut.OnSetTarget(rtm, (nint)cmd->RenderTargets[0].Value) || broken) return;
        try { Run(rtm); }
        catch (Exception e) { Fail(e.Message); }
    }

    private void Fail(string why)
    {
        broken = true;
        Status = "Stopped: " + why;
        Plugin.Log.Error("Core renderer stopped: " + why);
    }

    private void Run(RenderTargetManager* rtm)
    {
        if (!SunState.Valid || !SunState.Outdoors) { Status = "Outdoors only for now: the game's picture."; return; }
        if (sky.SkyEnvironment == null || sky.SunLight == null) { Status = "Waiting for the first sky (needs Atmosphere on)."; return; }
        if (!rt.EnsureBridge()) { Status = "DX12 unavailable: " + rt.Status; return; }
        var bridge = rt.Bridge!;
        rt.ProcessPendingWorld();
        var world = rt.World;
        if (world?.Tlas == null) { Status = "Waiting for the world copy: " + rt.Capture.Status; return; }
        if (!streamline.Ready)
        {
            var luid = bridge.Device->GetAdapterLuid();
            if (!streamline.Start(nvidiaFolder, bridge.Device, (byte*)&luid, logFolder)) { Fail("NVIDIA Ray Reconstruction: " + streamline.Error); return; }
        }
        if (pipeline == null) CreatePipeline(bridge);

        var scene = RenderInfo.TextureAt(rtm, SceneOffset);
        var velocity = RenderInfo.TextureAt(rtm, VelocityOffset);
        var hairDepth = RenderInfo.TextureAt(rtm, HairDepthOffset);
        var h0 = RenderInfo.TextureAt(rtm, HairOffsets[0]);
        var h1 = RenderInfo.TextureAt(rtm, HairOffsets[1]);
        var h2 = RenderInfo.TextureAt(rtm, HairOffsets[2]);
        var cam = RenderInfo.GetRenderCamera();
        var fi = rt.GetFrameInputs(rtm);
        if (cam == null || fi == null || scene == null || velocity == null || hairDepth == null || h0 == null || h1 == null || h2 == null)
        { Status = "Skipped: a texture is missing."; return; }
        uint w = fi.Distance.Width, h = fi.Distance.Height;
        EnsureTextures(bridge, w, h, fi, h0, h1, h2, velocity);

        // 1. DX11: this frame's extra inputs.
        var hp = new HairParams { P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Near = cam->NearPlane };
        Span<nint> hairIn = stackalloc nint[] { FullscreenPass.Srv(hairDepth), FullscreenPass.Srv(h0) };
        if (!hairDistancePass.Draw(hairDistance!.View11, hairIn, &hp)) { Fail("hair distance: " + hairDistancePass.Error); return; }
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try
        {
            CopyTo(ctx, skyTex!, sky.SkyEnvironment.Texture);
            CopyTo(ctx, sunTex!, sky.SunLight.Texture);
            if (sky.CloudShadowMap is { } clouds) CopyTo(ctx, cloudTex!, clouds.Texture);
            CopyTo(ctx, hair0!, h0->D3D11Texture2D);
            CopyTo(ctx, hair1!, h1->D3D11Texture2D);
            CopyTo(ctx, hair2!, h2->D3D11Texture2D);
            CopyTo(ctx, motion!, velocity->D3D11Texture2D);
        }
        finally { ctx->Release(); dev->Release(); }

        // 2. DX12: trace, then clean.
        var v = ViewOf(cam);
        if (!Matrix4x4.Invert(v, out var inv)) return;
        var s = Settings;
        var p = new Params
        {
            P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Width = w, Height = h,
            InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0), InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0),
            InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0), InvView3 = new Vector4(inv.M41, inv.M42, inv.M43, 1),
            ViewX = new Vector4(v.M11, v.M21, v.M31, v.M41), ViewY = new Vector4(v.M12, v.M22, v.M32, v.M42), ViewZ = new Vector4(v.M13, v.M23, v.M33, v.M43),
            SunDir = SunState.ToVisibleBody, SunCosAngle = MathF.Cos(0.5f * MathF.PI / 180),
            Frame = frame, Bounces = (uint)Math.Clamp(s.Bounces, 1, 8), Paths = (uint)Math.Clamp(PhotoMode.Active ? s.Paths * 4 : s.Paths, 1, 16), Flags = s.LightsOff ? 1u : 0,
            Near = cam->NearPlane, MaxDistance = 2000, EmissiveStrength = 1, View = (uint)Math.Clamp(s.View, 0, 5),
            CloudMap = sky.CloudShadowMap != null ? sky.CloudMapParams with { W = sky.CloudMapParams.W > 0 ? 1 : 0 } : Vector4.Zero,
        };
        if (!streamline.SetOptions(w, h, 6, v, inv)) { Fail(streamline.Error); return; }
        var constants = CameraConstants(cam, v, inv, w, h);

        var ready = bridge.SignalFromDx11();
        var list = bridge.Begin();
        var slot = bridge.CurrentSlot;
        var tlas = rt.PrepareFrame(list);
        *(Params*)(paramsMapped + slot * ParamsSlot) = p;
        Barrier(list, probe, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_DEST);
        list->CopyBufferRegion(probe, 0, probeZero, 0, 256);
        Barrier(list, probe, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        Barrier(list, colour!.Resource12, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        Barrier(list, result!.Resource12, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);

        list->SetComputeRootSignature(rootSignature);
        var heaps = stackalloc ID3D12DescriptorHeap*[1] { heap };
        list->SetDescriptorHeaps(1, heaps);
        list->SetComputeRootConstantBufferView(0, paramsRing->GetGPUVirtualAddress() + (ulong)(slot * ParamsSlot));
        list->SetComputeRootShaderResourceView(1, tlas);
        list->SetComputeRootDescriptorTable(2, heap->GetGPUDescriptorHandleForHeapStart());
        for (var i = 0; i < 6; i++) list->SetComputeRootShaderResourceView((uint)(3 + i), world.PoolAddresses[i]);
        Span<ulong> chr = stackalloc ulong[4];
        rt.GetCharacterAddresses(chr);
        for (var i = 0; i < 3; i++) list->SetComputeRootShaderResourceView((uint)(9 + i), chr[i]);
        list->SetComputeRootUnorderedAccessView(12, chr[3]);
        list->SetComputeRootUnorderedAccessView(13, probe->GetGPUVirtualAddress());
        list->SetPipelineState(pipeline);
        list->Dispatch((w + 7) / 8, (h + 7) / 8, 1);
        var all = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV };
        list->ResourceBarrier(1, &all);
        Barrier(list, probe, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE);
        list->CopyBufferRegion(probeReadback, 0, probe, 0, 256);
        Barrier(list, probe, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);

        const uint Uav = (uint)D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
        var ok = s.View != 0 || streamline.Evaluate(list, frame, constants, new[]
        {
            (Streamline.Buffer.Input, (nint)colour.Resource12, Uav, w, h), (Streamline.Buffer.Output, (nint)result.Resource12, Uav, w, h),
            (Streamline.Buffer.Albedo, albedo, Uav, w, h), (Streamline.Buffer.SpecularAlbedo, shineAlbedo, Uav, w, h),
            (Streamline.Buffer.NormalRoughness, normalRough, Uav, w, h), (Streamline.Buffer.Depth, depth, Uav, w, h),
            (Streamline.Buffer.SpecularHitDistance, hitDistance, Uav, w, h), (Streamline.Buffer.Motion, (nint)motion!.Resource12, 0u, w, h),
        });
        Barrier(list, colour.Resource12, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON);
        Barrier(list, result.Resource12, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON);
        var done = bridge.Submit(ready);
        bridge.WaitInDx11(done);
        if (probeFence == 0 || bridge.IsDone(probeFence))
        {
            if (probeFence != 0) ReadNumbers();
            probeFence = done;
        }
        frame++;
        ranThisFrame = s.View == 0;
        if (!ok) { Fail(streamline.Error); return; }
        var removed = bridge.Device->GetDeviceRemovedReason();
        if (removed.FAILED) { Fail($"the graphics card dropped our DX12 device (0x{(uint)removed.Value:X8}); restart the game"); return; }

        // 3. DX11: our picture in place of the game's.
        var none = Vector4.Zero;
        Span<nint> composeIn = stackalloc nint[] { (nint)(s.View == 0 ? result : colour).View11.Srv, FullscreenPass.Srv(rtm->DepthStencil) };
        if (!composePass.Draw(scene, composeIn, &none)) { Fail("result: " + composePass.Error); return; }
        shownThisFrame = true;
        Status = $"Running: {p.Paths} light paths per pixel.";
    }

    /// <summary>World to view, with the unused 4th column cleared (the game leaves zeros there).</summary>
    private static Matrix4x4 ViewOf(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera* cam)
    {
        var v = (Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        return v;
    }

    private static void CopyTo(ID3D11DeviceContext* ctx, Dx12Bridge.SharedTexture to, void* from) =>
        ctx->CopyResource((ID3D11Resource*)to.View11.Texture, (ID3D11Resource*)from);

    private Streamline.Constants CameraConstants(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera* cam, Matrix4x4 view, Matrix4x4 viewInverse, uint w, uint h)
    {
        var proj = new Matrix4x4(cam->ProjectionMatrix.M11, 0, 0, 0, 0, cam->ProjectionMatrix.M22, 0, 0, 0, 0, 0, -1, 0, 0, cam->NearPlane, 0);
        Matrix4x4.Invert(proj, out var projInverse);
        var viewProjection = view * proj;
        Matrix4x4.Invert(viewProjection, out var clipToWorld);
        var clipToLast = ranLastFrame ? clipToWorld * lastViewProjection : Matrix4x4.Identity;
        Matrix4x4.Invert(clipToLast, out var lastToClip);
        lastViewProjection = viewProjection;
        static Vector3 Row(Matrix4x4 m, int r) => new(m[r, 0], m[r, 1], m[r, 2]);
        return new Streamline.Constants
        {
            ViewToClip = proj, ClipToView = projInverse, ClipToLens = Matrix4x4.Identity, ClipToPrevClip = clipToLast, PrevClipToClip = lastToClip,
            MotionScale = Vector2.One, CameraPos = Row(viewInverse, 3), CameraRight = Row(viewInverse, 0), CameraUp = Row(viewInverse, 1), CameraForward = -Row(viewInverse, 2),
            Near = cam->NearPlane, Far = 1e5f, Fov = 2 * MathF.Atan(1 / cam->ProjectionMatrix.M22), Aspect = w / (float)h, MotionInvalid = float.MaxValue,
            DepthInverted = 1, CameraMotionIncluded = 1, Reset = (byte)(ranLastFrame ? 0 : 1),
        };
    }

    private void ReadNumbers()
    {
        var f = probeMapped;
        Brightest = f[0];
        Numbers = FormattableString.Invariant($"Brightest solid pixel {f[0]:G4}. Middle of the screen: picture {f[4]:G3} {f[5]:G3} {f[6]:G3}, distance {f[7]:G3}; ") +
                  FormattableString.Invariant($"light {f[8]:G3} {f[9]:G3} {f[10]:G3}, roughness {f[11]:F2}, material {f[15]:F0}; sun {f[12]:G3} {f[13]:G3} {f[14]:G3}; sky overhead {f[16]:G3} {f[17]:G3} {f[18]:G3}.");
    }

    private static void Barrier(ID3D12GraphicsCommandList4* list, ID3D12Resource* r, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to)
    {
        var b = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION };
        b.Transition.pResource = r;
        b.Transition.StateBefore = from;
        b.Transition.StateAfter = to;
        b.Transition.Subresource = 0xFFFFFFFF;
        list->ResourceBarrier(1, &b);
    }

    private void CreatePipeline(Dx12Bridge bridge)
    {
        var device = bridge.Device;
        var bytes = RtScene.LoadShader("Core.cso");
        fixed (byte* b = bytes)
        {
            ID3D12RootSignature* rs;
            Check(device->CreateRootSignature(0, b, (nuint)bytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rs), "root signature");
            rootSignature = rs;
            var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = rs, CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = b, BytecodeLength = (nuint)bytes.Length } };
            ID3D12PipelineState* pso;
            Check(device->CreateComputePipelineState(&desc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "pipeline");
            pipeline = pso;
        }
        var hd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, NumDescriptors = 18, Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE };
        ID3D12DescriptorHeap* hp;
        Check(device->CreateDescriptorHeap(&hd, __uuidof<ID3D12DescriptorHeap>(), (void**)&hp), "descriptor heap");
        heap = hp;
        paramsRing = bridge.CreateBuffer((ulong)(ParamsSlot * Dx12Bridge.SlotCount), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        probe = bridge.CreateBuffer(256, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        probeZero = bridge.CreateBuffer(256, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);   // new buffers are zeroed
        probeReadback = bridge.CreateBuffer(256, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST);
        void* m;
        Check(paramsRing->Map(0, null, &m), "map");
        paramsMapped = (byte*)m;
        Check(probeReadback->Map(0, null, &m), "map");
        probeMapped = (float*)m;
    }

    private static DXGI_FORMAT Format(GameTexture* t)
    {
        D3D11_TEXTURE2D_DESC d;
        ((ID3D11Texture2D*)t->D3D11Texture2D)->GetDesc(&d);
        return d.Format;
    }

    private void EnsureTextures(Dx12Bridge bridge, uint w, uint h, RtScene.FrameInputs fi, GameTexture* h0, GameTexture* h1, GameTexture* h2, GameTexture* velocity)
    {
        if (result != null && w == width && h == height && inputsGeneration == fi.Generation) return;
        bridge.WaitIdle();
        ReleaseTextures();
        width = w; height = h; inputsGeneration = fi.Generation;
        ranLastFrame = false;
        skyTex = bridge.CreateSharedTexture(128, 64, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false);
        sunTex = bridge.CreateSharedTexture(1, 1, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false);
        cloudTex = bridge.CreateSharedTexture(512, 512, DXGI_FORMAT_R32_FLOAT, dx12Writes: false);
        hairDistance = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R32_FLOAT, dx12Writes: false);
        hair0 = bridge.CreateSharedTexture(w, h, Format(h0), dx12Writes: false);
        hair1 = bridge.CreateSharedTexture(w, h, Format(h1), dx12Writes: false);
        hair2 = bridge.CreateSharedTexture(w, h, Format(h2), dx12Writes: false);
        motion = bridge.CreateSharedTexture(w, h, Format(velocity), dx12Writes: false);
        colour = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: true);
        result = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: true);
        albedo = (nint)bridge.CreateTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT);
        shineAlbedo = (nint)bridge.CreateTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT);
        normalRough = (nint)bridge.CreateTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT);
        depth = (nint)bridge.CreateTexture(w, h, DXGI_FORMAT_R32_FLOAT);
        hitDistance = (nint)bridge.CreateTexture(w, h, DXGI_FORMAT_R16_FLOAT);

        // The descriptor table of Core.hlsl: t1..t4, t16..t23, u0..u5.
        var device = bridge.Device;
        var step = device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        var cpu = heap->GetCPUDescriptorHandleForHeapStart();
        foreach (var t in new[] { fi.Distance, fi.Normals, fi.NormalsDetail, fi.Albedo, fi.Material, skyTex, sunTex, cloudTex, hairDistance, hair0, hair1, hair2 })
        {
            var srv = RtScene.SrvDesc(t);
            device->CreateShaderResourceView(t.Resource12, &srv, cpu);
            cpu.ptr += step;
        }
        foreach (var (res, format) in new[]
                 {
                     ((nint)colour.Resource12, DXGI_FORMAT_R16G16B16A16_FLOAT), (albedo, DXGI_FORMAT_R16G16B16A16_FLOAT), (shineAlbedo, DXGI_FORMAT_R16G16B16A16_FLOAT),
                     (normalRough, DXGI_FORMAT_R16G16B16A16_FLOAT), (depth, DXGI_FORMAT_R32_FLOAT), (hitDistance, DXGI_FORMAT_R16_FLOAT),
                 })
        {
            var uav = new D3D12_UNORDERED_ACCESS_VIEW_DESC { Format = format, ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D };
            device->CreateUnorderedAccessView((ID3D12Resource*)res, null, &uav, cpu);
            cpu.ptr += step;
        }
    }

    private void ReleaseTextures()
    {
        foreach (var t in new[] { skyTex, sunTex, cloudTex, hairDistance, hair0, hair1, hair2, motion, colour, result }) t?.Dispose();
        skyTex = sunTex = cloudTex = hairDistance = hair0 = hair1 = hair2 = motion = colour = result = null;
        foreach (var r in new[] { albedo, shineAlbedo, normalRough, depth, hitDistance })
            if (r != 0) ((ID3D12Resource*)r)->Release();
        albedo = shineAlbedo = normalRough = depth = hitDistance = 0;
    }

    private static void Check(TerraFX.Interop.Windows.HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    public void OnPresent()
    {
        if (ranThisFrame) streamline.EndFrame();
        ranLastFrame = ranThisFrame;
        ranThisFrame = false;
        LightsThePicture = shownThisFrame;
        shownThisFrame = false;
        Cut.OnPresent();
    }

    /// <summary>Before the DX12 bridge goes.</summary>
    public void Dispose()
    {
        rt.Bridge?.WaitIdle();
        streamline.Dispose();
        ReleaseTextures();
        hairDistancePass.Dispose();
        composePass.Dispose();
        D3DUtil.Release(ref heap);
        D3DUtil.Release(ref pipeline);
        D3DUtil.Release(ref rootSignature);
        D3DUtil.Release(ref paramsRing);
        D3DUtil.Release(ref probe);
        D3DUtil.Release(ref probeZero);
        D3DUtil.Release(ref probeReadback);
    }
}
