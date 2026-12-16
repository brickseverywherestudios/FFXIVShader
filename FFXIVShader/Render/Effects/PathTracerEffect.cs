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
using RenderCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Phase 1 of the path-tracing plan: the reference picture. While the camera is still, every frame adds new light
/// paths per pixel (Shaders/PathTrace.hlsl) to a running average, converging to a clean, physically lit image.
/// Runs at the end of the 3D picture (switch to Unk260), after the atmosphere made this frame's sky map and sun
/// light. The NEXT frame's relight (GiEffect, inside the game's lighting) uses the result in place of its own sun
/// and ambient, once enough frames have built up and the camera hasn't moved. While the camera moves it doesn't
/// trace at all, and the normal relight shows.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class PathTracerEffect : IDisposable
{
    public PathTracerSettings Settings;
    /// <summary>Set by the plugin: its copy of the game's own shadow mask (for other characters' shadows).</summary>
    public RtShadowEffect? Shadows;
    /// <summary>The lighting settings (set by the plugin): OurLamps decides who lights the visible surfaces' lamps.</summary>
    public GiSettings? Lighting;
    public string Status { get; private set; } = "Off.";
    /// <summary>Frames averaged into the current result.</summary>
    public int FramesAccumulated { get; private set; }
    /// <summary>Frames to wait after the camera stops before the result replaces the normal lighting.</summary>
    public const int MinFrames = 8;
    /// <summary>Set by the relight when it used the result this frame (reflections then hold back).</summary>
    public volatile bool AppliedThisFrame;

    private readonly RtScene rt;
    private readonly LightCapture lights;
    private readonly VolumetricEffect volumetric;
    private ID3D12RootSignature* rootSignature;
    private ID3D12PipelineState* pipeline;
    private ID3D12DescriptorHeap* heap;
    private ID3D12RootSignature* filterRootSignature;
    private ID3D12PipelineState* filterPipeline;
    private ID3D12DescriptorHeap* filterHeap;
    private nint filterTemp;
    private ID3D12Resource* paramsRing, lightsRing, probeBuffer, probeReadback;
    private float* probeMapped;
    private ulong probeFence;
    public string ProbeReadout { get; private set; } = "";
    private byte* paramsMapped, lightsMapped;
    private Dx12Bridge.SharedTexture? skyTex, sunTex, cloudTex, diffuseOut, specularOut, gameMaskTex;
    private nint accDiffuse, accSpecular, accDiffuseB, accSpecularB;
    private Matrix4x4 prevView;
    private Vector3 prevCamPos;
    private uint lastRunFrame = uint.MaxValue - 1;
    private uint presentCount;
    /// <summary>Last frame's result was traced while moving (the relight re-projects it, like GI).</summary>
    public bool MovingResultValid { get; private set; }
    /// <summary>The path tracer's result is what the relight uses (moving or still): other effects can stand down.</summary>
    public bool LightsThePicture => Settings.Enabled && !broken && resultValid && (MovingResultValid || FramesAccumulated >= MinFrames);
    private uint texWidth, texHeight;
    private int inputsGeneration = -1;
    private bool broken, lightingSeen, transparentSeen, done;
    private uint frame;
    private Matrix4x4 resultView;
    private bool resultValid;
    private WorldAccel? resultWorld;
    private int resultSettings;

    private const int ParamsSlotSize = 2048;
    private static readonly int LightsSlotSize = LightCapture.MaxLights * sizeof(LightCapture.GpuLight);
    private static readonly int LightDiffuseOffset = RenderInfo.OffsetOf("LightDiffuse");
    private static readonly int UnkE0Offset = RenderInfo.OffsetOf("UnkE0");
    private static readonly int Unk260Offset = RenderInfo.OffsetOf("Unk260");

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float P11, P22, Width, Height;
        public Vector4 InvView0, InvView1, InvView2, InvView3;
        public Vector4 ViewX, ViewY, ViewZ;
        public Vector3 SunDir; public float SunCosAngle;
        public uint Frame, Bounces, LightCount, Flags;
        public float HistoryWeight, Samples, LocalLightStrength, EmissiveStrength;
        public float MaxDistance, FireflyClamp; public uint DebugView; public float ShineStrength;
        public uint ProbeX, ProbeY, ProbePad0, ProbePad1;
        public Vector4 CloudMap;
        public Vector4 PrevViewX, PrevViewY, PrevViewZ;
        public Vector3 PrevCamPos; public uint HistoryValid;
        public float MaxHistory; public uint Moving; public uint OccluderCount; public float StillFrames;
        public Vector3 GameShadowDir; public float GameShadowPad;
        // followed in the constant buffer by NearbyCharacters.Max float4s (other characters as cylinders)
    }

    public PathTracerEffect(PathTracerSettings settings, RtScene rt, LightCapture lights, VolumetricEffect volumetric)
    {
        Settings = settings;
        this.rt = rt;
        this.lights = lights;
        this.volumetric = volumetric;
    }

    /// <summary>The camera view (world -> view, 4th column cleared) the way the result is keyed by.</summary>
    public static Matrix4x4 ViewOf(RenderCamera* cam)
    {
        var v = (Matrix4x4)cam->ViewMatrix;
        v.M14 = 0; v.M24 = 0; v.M34 = 0; v.M44 = 1;
        return v;
    }

    /// <summary>The result can replace the normal lighting for a frame seen with this view.</summary>
    public bool ReadyFor(Matrix4x4 view) =>
        Settings.Enabled && !broken && resultValid && FramesAccumulated >= MinFrames && view == resultView;

    public nint DiffuseSrv => diffuseOut != null ? (nint)diffuseOut.View11.Srv : 0;
    public nint SpecularSrv => specularOut != null ? (nint)specularOut.View11.Srv : 0;

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (!Settings.Enabled || broken || done || cmd->RenderTargetCount < 1) return;
        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        var target = (nint)cmd->RenderTargets[0].Value;
        if (target == (nint)RenderInfo.TextureAt(rtm, LightDiffuseOffset)) lightingSeen = true;
        if (lightingSeen && target == (nint)RenderInfo.TextureAt(rtm, UnkE0Offset)) transparentSeen = true;
        if (!transparentSeen || target != (nint)RenderInfo.TextureAt(rtm, Unk260Offset)) return;
        done = true;
        try { Run(rtm); }
        catch (Exception e)
        {
            broken = true;
            resultValid = false;
            Status = "Stopped after an error: " + e.Message;
            Plugin.Log.Error(e, "Path tracer");
        }
    }

    public void OnPresent()
    {
        lightingSeen = transparentSeen = done = false;
        AppliedThisFrame = false;
        presentCount++;
        if (!Settings.Enabled && !broken) { Status = "Off."; resultValid = false; MovingResultValid = false; FramesAccumulated = 0; }
    }

    private void Run(RenderTargetManager* rtm)
    {
        // Only while the camera is still: a moving camera would need Phase 3 (reuse and denoising).
        var moving = PhotoMode.StillFrames < 2;
        if (moving && !Settings.WhileMoving)
        {
            resultValid = false;
            MovingResultValid = false;
            FramesAccumulated = 0;
            Status = "Waiting for the camera to stop (the normal lighting shows meanwhile).";
            return;
        }
        if (!SunState.Valid || !SunState.Outdoors) { resultValid = false; Status = "Outdoors only for now (needs the sky and sun)."; return; }
        var sky = volumetric.SkyEnvironment;
        var sunLight = volumetric.SunLight;
        if (sky == null || sunLight == null) { resultValid = false; Status = "Needs the Atmosphere effect on (it makes the sky light)."; return; }
        if (!volumetric.SkyKnown) { resultValid = false; Status = "Waiting to measure the sky: turn the camera so some sky is in view, once."; return; }
        if (!rt.EnsureBridge()) { Status = "DX12 unavailable: " + rt.Status; return; }
        var bridge = rt.Bridge!;
        if (pipeline == null) CreatePipeline(bridge);
        rt.ProcessPendingWorld();
        var world = rt.World;
        if (world?.Tlas == null) { Status = "Waiting for the world capture: " + rt.Capture.Status; return; }
        var cam = RenderInfo.GetRenderCamera();
        var depth = rtm->DepthStencil;
        var fi = rt.GetFrameInputs(rtm);
        if (cam == null || depth == null || fi == null) { Status = "Skipped: a required texture is missing."; return; }
        uint w = depth->ActualWidth, h = depth->ActualHeight;
        EnsureTextures(bridge, w, h, fi);

        var v = ViewOf(cam);
        if (!Matrix4x4.Invert(v, out var inv)) return;
        var s = Settings;
        var settingsKey = HashCode.Combine(s.Bounces, s.SamplesPerFrame, s.SunSize, s.LampStrength, s.GlowStrength, rt.CharacterInScene, HashCode.Combine(s.DebugView, s.ShineStrength, s.CharacterSelfShadow, Lighting?.OurLamps));
        // The history carries over (re-projected) between consecutive frames of the same world and settings.
        var historyValid = resultValid && world == resultWorld && settingsKey == resultSettings && lastRunFrame + 1 == presentCount;
        if (!historyValid || v != resultView) FramesAccumulated = 0;

        // 1. DX11: this frame's sky map and sun light (and the game's shadow mask) into the shared textures.
        Dx12Bridge.SharedTexture? gameMask;
        D3DUtil.GetGameDevice(out var ctx, out var dev);
        try
        {
            ctx->CopyResource((ID3D11Resource*)skyTex!.View11.Texture, (ID3D11Resource*)sky.Texture);
            ctx->CopyResource((ID3D11Resource*)sunTex!.View11.Texture, (ID3D11Resource*)sunLight.Texture);
            if (volumetric.CloudShadowMap is { } cm) ctx->CopyResource((ID3D11Resource*)cloudTex!.View11.Texture, (ID3D11Resource*)cm.Texture);
            gameMask = Shadows?.GameMask;
            if (gameMask != null && gameMask.Width == w && gameMask.Height == h)
                ctx->CopyResource((ID3D11Resource*)gameMaskTex!.View11.Texture, (ID3D11Resource*)gameMask.View11.Texture);
            else gameMask = null;
        }
        finally { ctx->Release(); dev->Release(); }
        var ready = bridge.SignalFromDx11();

        // 2. DX12: trace.
        var p = new Params
        {
            P11 = cam->ProjectionMatrix.M11, P22 = cam->ProjectionMatrix.M22, Width = w, Height = h,
            InvView0 = new Vector4(inv.M11, inv.M12, inv.M13, 0),
            InvView1 = new Vector4(inv.M21, inv.M22, inv.M23, 0),
            InvView2 = new Vector4(inv.M31, inv.M32, inv.M33, 0),
            InvView3 = new Vector4(inv.M41, inv.M42, inv.M43, 1),
            ViewX = new Vector4(v.M11, v.M21, v.M31, v.M41),
            ViewY = new Vector4(v.M12, v.M22, v.M32, v.M42),
            ViewZ = new Vector4(v.M13, v.M23, v.M33, v.M43),
            SunDir = SunState.ToVisibleBody,
            SunCosAngle = MathF.Cos(Math.Clamp(s.SunSize, 0.05f, 5f) * MathF.PI / 180),
            Frame = frame++,
            Bounces = (uint)Math.Clamp(moving ? Math.Min(s.Bounces, 2) : s.Bounces, 1, 8),   // fewer while moving: speed
            HistoryWeight = FramesAccumulated == 0 ? 1 : Math.Max(1f / (FramesAccumulated + 1), 1f / Math.Clamp(s.MaxFrames, 16, 65536)),
            Samples = Math.Clamp(s.SamplesPerFrame, 1, 8),
            LocalLightStrength = Math.Max(0, s.LampStrength) * GiEffect.LampScale,
            EmissiveStrength = Math.Max(0, s.GlowStrength),
            MaxDistance = 2000,
            FireflyClamp = 64,
            DebugView = (uint)Math.Clamp(s.DebugView, 0, 7),
            ShineStrength = Math.Max(0, s.ShineStrength),
            ProbeX = (uint)(w * 0.3f), ProbeY = (uint)(h * 0.8f),
            CloudMap = volumetric.CloudShadowMap != null ? volumetric.CloudMapParams : Vector4.Zero,
            PrevViewX = new Vector4(prevView.M11, prevView.M21, prevView.M31, prevView.M41),
            PrevViewY = new Vector4(prevView.M12, prevView.M22, prevView.M32, prevView.M42),
            PrevViewZ = new Vector4(prevView.M13, prevView.M23, prevView.M33, prevView.M43),
            PrevCamPos = prevCamPos, HistoryValid = historyValid ? 1u : 0,
            MaxHistory = moving ? Math.Clamp(s.MovingFrames, 2, 256) : Math.Clamp(s.MaxFrames, 16, 65536),
            Moving = moving ? 1u : 0, StillFrames = moving ? 0 : FramesAccumulated + 1,
            GameShadowDir = GameShadowDirection(),
        };
        var occluders = gameMask != null && s.OtherCharacterShadows ? NearbyCharacters.Cylinders : Array.Empty<Vector4>();
        p.OccluderCount = (uint)Math.Min(occluders.Length, NearbyCharacters.Max);
        var list = bridge.Begin();
        var slot = bridge.CurrentSlot;
        var tlas = rt.PrepareFrame(list);
        if (rt.CharacterInScene) p.Flags |= 8;
        if (s.CharacterSelfShadow) p.Flags |= 16;
        if (Lighting?.OurLamps == true) p.Flags |= 32;
        var lightArr = lights.Lights;
        p.LightCount = (uint)Math.Min(lightArr.Length, LightCapture.MaxLights);
        fixed (LightCapture.GpuLight* src = lightArr)
            Buffer.MemoryCopy(src, lightsMapped + slot * LightsSlotSize, LightsSlotSize, p.LightCount * (long)sizeof(LightCapture.GpuLight));
        *(Params*)(paramsMapped + slot * ParamsSlotSize) = p;
        var occDst = (Vector4*)(paramsMapped + slot * ParamsSlotSize + sizeof(Params));
        for (var i = 0; i < (int)p.OccluderCount; i++) occDst[i] = occluders[i];

        list->SetComputeRootSignature(rootSignature);
        var heaps = stackalloc ID3D12DescriptorHeap*[1] { heap };
        list->SetDescriptorHeaps(1, heaps);
        list->SetComputeRootConstantBufferView(0, paramsRing->GetGPUVirtualAddress() + (ulong)(slot * ParamsSlotSize));
        list->SetComputeRootShaderResourceView(1, tlas);
        list->SetComputeRootDescriptorTable(2, heap->GetGPUDescriptorHandleForHeapStart());
        for (var i = 0; i < 6; i++) list->SetComputeRootShaderResourceView((uint)(3 + i), world.PoolAddresses[i]);
        list->SetComputeRootShaderResourceView(9, lightsRing->GetGPUVirtualAddress() + (ulong)(slot * LightsSlotSize));
        Span<ulong> chr = stackalloc ulong[4];
        rt.GetCharacterAddresses(chr);
        for (var i = 0; i < 3; i++) list->SetComputeRootShaderResourceView((uint)(10 + i), chr[i]);
        list->SetComputeRootUnorderedAccessView(13, chr[3]);
        list->SetComputeRootUnorderedAccessView(14, probeBuffer->GetGPUVirtualAddress());
        list->SetPipelineState(pipeline);
        list->Dispatch((w + 7) / 8, (h + 7) / 8, 1);
        if (s.Denoise && s.DebugView == 0)
        {
            // Denoiser (Shaders/PtFilter.hlsl): 4 passes over the picture handed to the relight (not the history).
            var uavBarrier = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_UAV };
            list->ResourceBarrier(1, &uavBarrier);
            list->SetComputeRootSignature(filterRootSignature);
            var fheaps = stackalloc ID3D12DescriptorHeap*[1] { filterHeap };
            list->SetDescriptorHeaps(1, fheaps);
            list->SetComputeRootDescriptorTable(1, filterHeap->GetGPUDescriptorHandleForHeapStart());
            list->SetPipelineState(filterPipeline);
            for (uint it = 0; it < 4; it++)
            {
                var c = stackalloc uint[4] { w, h, 1u << (int)it, it };
                list->SetComputeRoot32BitConstants(0, 4, c, 0);
                list->Dispatch((w + 7) / 8, (h + 7) / 8, 1);
                list->ResourceBarrier(1, &uavBarrier);
            }
        }
        var toCopy = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION };
        toCopy.Transition.pResource = probeBuffer;
        toCopy.Transition.StateBefore = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
        toCopy.Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_SOURCE;
        toCopy.Transition.Subresource = 0xFFFFFFFF;
        list->ResourceBarrier(1, &toCopy);
        list->CopyBufferRegion(probeReadback, 0, probeBuffer, 0, 256);
        toCopy.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_SOURCE;
        toCopy.Transition.StateAfter = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
        list->ResourceBarrier(1, &toCopy);
        var finished = bridge.Submit(ready);
        if (probeFence != 0 && bridge.IsDone(probeFence)) ReadPixelProbe();
        probeFence = finished;

        // 3. DX11 waits (on the GPU) before anything reads the result: the next frame's relight.
        bridge.WaitInDx11(finished);
        FramesAccumulated++;
        prevView = v;
        prevCamPos = new Vector3(inv.M41, inv.M42, inv.M43);
        lastRunFrame = presentCount;
        MovingResultValid = moving;
        resultView = v;
        resultWorld = world;
        resultSettings = settingsKey;
        resultValid = true;
        Status = moving ? $"Tracing while moving ({p.MaxHistory:0} frames of history; {p.OccluderCount} other characters)."
            : FramesAccumulated < MinFrames
            ? $"Starting ({FramesAccumulated}/{MinFrames} frames)."
            : $"Path tracing: {FramesAccumulated * p.Samples:0} paths per pixel{(FramesAccumulated >= s.MaxFrames ? " (keeps refreshing the oldest)" : "")}.";
        Status += $" Other characters: {p.OccluderCount}{(gameMask == null ? " (no game shadow mask: needs ray-traced sun shadows on)" : "")}.";
    }

    /// <summary>The direction the game casts character shadows along: the sun's compass direction at the game's
    /// (raised) shadow-light height. Built this way because the stored light vector's sideways part pointed the wrong
    /// way in a test (2026-12-15, Limsa: the game's shadows fell opposite to our test).</summary>
    private static Vector3 GameShadowDirection()
    {
        var sun = SunState.ToVisibleBody;
        var up = Math.Clamp(MathF.Abs(SunState.ToLight.Y), 0.05f, 1f);
        var flat = new Vector2(sun.X, sun.Z);
        if (flat.LengthSquared() < 1e-6f) return Vector3.UnitY;
        flat = Vector2.Normalize(flat) * MathF.Sqrt(1 - up * up);
        return new Vector3(flat.X, up, flat.Y);
    }

    private void ReadPixelProbe()
    {
        var f = probeMapped;
        var line = FormattableString.Invariant(
            $"Pixel probe: sun light {f[0]:G3} {f[1]:G3} {f[2]:G3}, sun part {f[3]:G3}; diffuse {f[4]:G3} {f[5]:G3} {f[6]:G3}, shine {f[7]:G3}; ") +
            FormattableString.Invariant($"n {f[8]:F2} {f[9]:F2} {f[10]:F2} (n.sun {f[11]:F2}); smooth n {f[12]:F2} {f[13]:F2} {f[14]:F2}; distance {f[15]:G3}; ") +
            FormattableString.Invariant($"sun dir {f[16]:F2} {f[17]:F2} {f[18]:F2}; metal {f[19]:F2}; sky up {f[20]:G3} {f[21]:G3} {f[22]:G3}; type {f[23]:F0}");
        ProbeReadout = line;
    }

    private void CreatePipeline(Dx12Bridge bridge)
    {
        var device = bridge.Device;
        var bytes = RtScene.LoadShader("PathTrace.cso");
        fixed (byte* b = bytes)
        {
            ID3D12RootSignature* rs;
            Check(device->CreateRootSignature(0, b, (nuint)bytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rs), "CreateRootSignature(path tracer)");
            rootSignature = rs;
            var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
            {
                pRootSignature = rootSignature,
                CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = b, BytecodeLength = (nuint)bytes.Length },
            };
            ID3D12PipelineState* pso;
            Check(device->CreateComputePipelineState(&desc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "CreateComputePipelineState(path tracer)");
            pipeline = pso;
        }
        var fbytes = RtScene.LoadShader("PtFilter.cso");
        fixed (byte* b = fbytes)
        {
            ID3D12RootSignature* rs;
            Check(device->CreateRootSignature(0, b, (nuint)fbytes.Length, __uuidof<ID3D12RootSignature>(), (void**)&rs), "CreateRootSignature(denoiser)");
            filterRootSignature = rs;
            var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
            {
                pRootSignature = filterRootSignature,
                CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = b, BytecodeLength = (nuint)fbytes.Length },
            };
            ID3D12PipelineState* pso;
            Check(device->CreateComputePipelineState(&desc, __uuidof<ID3D12PipelineState>(), (void**)&pso), "CreateComputePipelineState(denoiser)");
            filterPipeline = pso;
        }
        var fheapDesc = new D3D12_DESCRIPTOR_HEAP_DESC
        {
            Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, NumDescriptors = 4, Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
        };
        ID3D12DescriptorHeap* fhp;
        Check(device->CreateDescriptorHeap(&fheapDesc, __uuidof<ID3D12DescriptorHeap>(), (void**)&fhp), "CreateDescriptorHeap(denoiser)");
        filterHeap = fhp;
        var heapDesc = new D3D12_DESCRIPTOR_HEAP_DESC
        {
            Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, NumDescriptors = 15, Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
        };
        ID3D12DescriptorHeap* hp;
        Check(device->CreateDescriptorHeap(&heapDesc, __uuidof<ID3D12DescriptorHeap>(), (void**)&hp), "CreateDescriptorHeap(path tracer)");
        heap = hp;
        paramsRing = bridge.CreateBuffer((ulong)(ParamsSlotSize * Dx12Bridge.SlotCount), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        lightsRing = bridge.CreateBuffer((ulong)(LightsSlotSize * Dx12Bridge.SlotCount), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mp, ml;
        Check(paramsRing->Map(0, null, &mp), "Map(path tracer params)");
        Check(lightsRing->Map(0, null, &ml), "Map(path tracer lights)");
        paramsMapped = (byte*)mp;
        lightsMapped = (byte*)ml;
        probeBuffer = bridge.CreateBuffer(256, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        probeReadback = bridge.CreateBuffer(256, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST);
        void* pr;
        Check(probeReadback->Map(0, null, &pr), "Map(path tracer probe)");
        probeMapped = (float*)pr;
    }

    private void EnsureTextures(Dx12Bridge bridge, uint w, uint h, RtScene.FrameInputs fi)
    {
        if (diffuseOut != null && texWidth == w && texHeight == h && inputsGeneration == fi.Generation) return;
        bridge.WaitIdle();
        ReleaseTextures();
        resultValid = false;
        FramesAccumulated = 0;
        texWidth = w;
        texHeight = h;
        inputsGeneration = fi.Generation;
        skyTex = bridge.CreateSharedTexture(128, 64, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false);
        sunTex = bridge.CreateSharedTexture(1, 1, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false);
        cloudTex = bridge.CreateSharedTexture(512, 512, DXGI_FORMAT_R32_FLOAT, dx12Writes: false);
        gameMaskTex = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: false);
        diffuseOut = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: true);
        specularOut = bridge.CreateSharedTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, dx12Writes: true);
        accDiffuse = (nint)bridge.CreateTexture(w, h, DXGI_FORMAT_R32G32B32A32_FLOAT);
        accSpecular = (nint)bridge.CreateTexture(w, h, DXGI_FORMAT_R32G32B32A32_FLOAT);
        accDiffuseB = (nint)bridge.CreateTexture(w, h, DXGI_FORMAT_R32G32B32A32_FLOAT);
        accSpecularB = (nint)bridge.CreateTexture(w, h, DXGI_FORMAT_R32G32B32A32_FLOAT);

        // t1..t4, t16..t20, u0..u5: the order of the descriptor table in PathTrace.hlsl.
        var device = bridge.Device;
        var step = device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        var cpu = heap->GetCPUDescriptorHandleForHeapStart();
        foreach (var t in new[] { fi.Distance, fi.Normals, fi.NormalsDetail, fi.Albedo, fi.Material, skyTex, sunTex, cloudTex, gameMaskTex })
        {
            var srv = RtScene.SrvDesc(t);
            device->CreateShaderResourceView(t.Resource12, &srv, cpu);
            cpu.ptr += step;
        }
        foreach (var (res, format) in new[]
                 {
                     (accDiffuse, DXGI_FORMAT_R32G32B32A32_FLOAT), (accSpecular, DXGI_FORMAT_R32G32B32A32_FLOAT),
                     ((nint)diffuseOut.Resource12, DXGI_FORMAT_R16G16B16A16_FLOAT), ((nint)specularOut.Resource12, DXGI_FORMAT_R16G16B16A16_FLOAT),
                     (accDiffuseB, DXGI_FORMAT_R32G32B32A32_FLOAT), (accSpecularB, DXGI_FORMAT_R32G32B32A32_FLOAT),
                 })
        {
            var uav = new D3D12_UNORDERED_ACCESS_VIEW_DESC { Format = format, ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D };
            device->CreateUnorderedAccessView((ID3D12Resource*)res, null, &uav, cpu);
            cpu.ptr += step;
        }

        // The denoiser's table: t1 distance, t2 normals, u0 the diffuse picture, u1 its scratch texture.
        filterTemp = (nint)bridge.CreateTexture(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT);
        var fcpu = filterHeap->GetCPUDescriptorHandleForHeapStart();
        foreach (var t in new[] { fi.Distance, fi.NormalsDetail })
        {
            var srv = RtScene.SrvDesc(t);
            device->CreateShaderResourceView(t.Resource12, &srv, fcpu);
            fcpu.ptr += step;
        }
        foreach (var res in new[] { (nint)diffuseOut.Resource12, filterTemp })
        {
            var uav = new D3D12_UNORDERED_ACCESS_VIEW_DESC { Format = DXGI_FORMAT_R16G16B16A16_FLOAT, ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D };
            device->CreateUnorderedAccessView((ID3D12Resource*)res, null, &uav, fcpu);
            fcpu.ptr += step;
        }
    }

    private void ReleaseTextures()
    {
        foreach (var t in new[] { skyTex, sunTex, cloudTex, diffuseOut, specularOut, gameMaskTex }) t?.Dispose();
        skyTex = sunTex = cloudTex = diffuseOut = specularOut = gameMaskTex = null;
        if (accDiffuse != 0) ((ID3D12Resource*)accDiffuse)->Release();
        if (accSpecular != 0) ((ID3D12Resource*)accSpecular)->Release();
        if (accDiffuseB != 0) ((ID3D12Resource*)accDiffuseB)->Release();
        if (accSpecularB != 0) ((ID3D12Resource*)accSpecularB)->Release();
        if (filterTemp != 0) ((ID3D12Resource*)filterTemp)->Release();
        accDiffuse = accSpecular = accDiffuseB = accSpecularB = filterTemp = 0;
    }

    private static void Check(TerraFX.Interop.Windows.HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    public void Dispose()
    {
        rt.Bridge?.WaitIdle();
        ReleaseTextures();
        D3DUtil.Release(ref heap);
        D3DUtil.Release(ref filterHeap);
        D3DUtil.Release(ref filterPipeline);
        D3DUtil.Release(ref filterRootSignature);
        D3DUtil.Release(ref pipeline);
        D3DUtil.Release(ref rootSignature);
        D3DUtil.Release(ref paramsRing);
        D3DUtil.Release(ref lightsRing);
        D3DUtil.Release(ref probeBuffer);
        D3DUtil.Release(ref probeReadback);
    }
}
