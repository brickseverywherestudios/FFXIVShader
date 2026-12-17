using System;
using System.Runtime.Versioning;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D_FEATURE_LEVEL;
using static TerraFX.Interop.DirectX.D3D12_COMMAND_LIST_TYPE;
using static TerraFX.Interop.DirectX.D3D12_FEATURE;
using static TerraFX.Interop.DirectX.D3D12_FENCE_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_HEAP_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_HEAP_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RAYTRACING_TIER;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_DIMENSION;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_STATES;
using static TerraFX.Interop.DirectX.D3D12_TEXTURE_LAYOUT;
using static TerraFX.Interop.Windows.Windows;

namespace FFXIVShader.Render;

/// <summary>
/// A DX12 device running next to the game's DX11 device, on the same GPU, for ray tracing.
///
/// Sharing: textures are created on the DX12 side (shared, simultaneous-access) and opened by DX11.
/// Synchronisation: one shared fence and one increasing counter. DX11 signals "inputs ready",
/// the DX12 queue waits for that ON THE GPU, does its work and signals "done", and DX11 waits for
/// that (also on the GPU) before reading the results. The CPU never blocks on the GPU, except
/// when re-using a command allocator that is still 3 frames behind, or when resizing/shutting down.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
public sealed unsafe class Dx12Bridge : IDisposable
{
    private const int FrameSlots = 3;

    public ID3D12Device5* Device { get; private set; }
    public string AdapterName { get; private set; } = "";
    public D3D12_RAYTRACING_TIER RaytracingTier { get; private set; }
    public bool Ready { get; private set; }
    public string? Error { get; private set; }

    private ID3D11Device* dev11;
    private ID3D11Device1* dev11_1;
    private ID3D11DeviceContext4* ctx11;
    private ID3D12CommandQueue* queue;
    private readonly nint[] allocators = new nint[FrameSlots];
    private readonly ulong[] slotFenceValue = new ulong[FrameSlots];
    private ID3D12GraphicsCommandList4* list;
    private ID3D12Fence* fence12;
    private ID3D11Fence* fence11;
    private ulong fenceValue;
    private int slot;

    /// <summary>Frame slot of the current Begin() (0..2). Its previous GPU work is finished, so per-slot upload buffers are safe to overwrite.</summary>
    public int CurrentSlot => slot;
    /// <summary>The graphics card's clock for timestamps (0 = none).</summary>
    public ulong TicksPerSecond { get { ulong f; return queue != null && queue->GetTimestampFrequency(&f).SUCCEEDED ? f : 0; } }
    public const int SlotCount = FrameSlots;
    private readonly AutoResetEvent fenceEvent = new(false);

    public Dx12Bridge()
    {
        current = this;
        try
        {
            Init();
            Ready = true;
        }
        catch (Exception e)
        {
            Error = e.Message;
            Plugin.Log.Error(e, "DX12 bridge init failed");
        }
    }

    private void Init()
    {
        D3DUtil.GetGameDevice(out var gameCtx, out var gameDev);
        dev11 = gameDev;
        try
        {
            ID3D11DeviceContext4* c4;
            Check(gameCtx->QueryInterface(__uuidof<ID3D11DeviceContext4>(), (void**)&c4), "ID3D11DeviceContext4 (needs Windows 10+)");
            ctx11 = c4;
        }
        finally { gameCtx->Release(); }
        ID3D11Device1* d1;
        Check(dev11->QueryInterface(__uuidof<ID3D11Device1>(), (void**)&d1), "ID3D11Device1");
        dev11_1 = d1;

        // Same physical GPU as the game: find its adapter LUID through DXGI.
        IDXGIDevice* dxgiDevice;
        Check(dev11->QueryInterface(__uuidof<IDXGIDevice>(), (void**)&dxgiDevice), "IDXGIDevice");
        IDXGIAdapter* gameAdapter;
        DXGI_ADAPTER_DESC adapterDesc;
        try
        {
            Check(dxgiDevice->GetAdapter(&gameAdapter), "GetAdapter");
            Check(gameAdapter->GetDesc(&adapterDesc), "GetDesc");
            gameAdapter->Release();
        }
        finally { dxgiDevice->Release(); }
        AdapterName = new string((char*)&adapterDesc.Description).TrimEnd('\0');

        IDXGIFactory4* factory;
        Check(DirectX.CreateDXGIFactory2(0, __uuidof<IDXGIFactory4>(), (void**)&factory), "CreateDXGIFactory2");
        IDXGIAdapter1* adapter;
        try { Check(factory->EnumAdapterByLuid(adapterDesc.AdapterLuid, __uuidof<IDXGIAdapter1>(), (void**)&adapter), "EnumAdapterByLuid"); }
        finally { factory->Release(); }

        ID3D12Device5* device;
        try { Check(DirectX.D3D12CreateDevice((IUnknown*)adapter, D3D_FEATURE_LEVEL_12_0, __uuidof<ID3D12Device5>(), (void**)&device), "D3D12CreateDevice"); }
        finally { adapter->Release(); }
        Device = device;

        D3D12_FEATURE_DATA_D3D12_OPTIONS5 options5;
        Check(Device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS5, &options5, (uint)sizeof(D3D12_FEATURE_DATA_D3D12_OPTIONS5)), "CheckFeatureSupport");
        RaytracingTier = options5.RaytracingTier;
        if (RaytracingTier < D3D12_RAYTRACING_TIER_1_1)
            throw new InvalidOperationException($"GPU ray tracing tier {RaytracingTier} is below 1.1 (inline ray tracing).");

        var queueDesc = new D3D12_COMMAND_QUEUE_DESC { Type = D3D12_COMMAND_LIST_TYPE_DIRECT };
        ID3D12CommandQueue* q;
        Check(Device->CreateCommandQueue(&queueDesc, __uuidof<ID3D12CommandQueue>(), (void**)&q), "CreateCommandQueue");
        queue = q;

        for (var i = 0; i < FrameSlots; i++)
        {
            ID3D12CommandAllocator* a;
            Check(Device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, __uuidof<ID3D12CommandAllocator>(), (void**)&a), "CreateCommandAllocator");
            allocators[i] = (nint)a;
        }
        ID3D12GraphicsCommandList4* l;
        Check(Device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, (ID3D12CommandAllocator*)allocators[0], null,
            __uuidof<ID3D12GraphicsCommandList4>(), (void**)&l), "CreateCommandList");
        list = l;
        list->Close();

        // The shared fence: created in DX12, opened by DX11.
        ID3D12Fence* f;
        Check(Device->CreateFence(0, D3D12_FENCE_FLAG_SHARED, __uuidof<ID3D12Fence>(), (void**)&f), "CreateFence");
        fence12 = f;
        HANDLE handle;
        Check(Device->CreateSharedHandle((ID3D12DeviceChild*)fence12, null, 0x10000000 /* GENERIC_ALL */, null, &handle), "CreateSharedHandle(fence)");
        ID3D11Device5* d5;
        Check(dev11->QueryInterface(__uuidof<ID3D11Device5>(), (void**)&d5), "ID3D11Device5");
        try
        {
            ID3D11Fence* f11;
            Check(d5->OpenSharedFence(handle, __uuidof<ID3D11Fence>(), (void**)&f11), "OpenSharedFence");
            fence11 = f11;
        }
        finally
        {
            d5->Release();
            CloseHandle(handle);
        }
        Plugin.Log.Information($"DX12 bridge ready on {AdapterName}, ray tracing tier {RaytracingTier}");
    }

    private static Dx12Bridge? current;

    private static void Check(HRESULT hr, string what)
    {
        if (!hr.FAILED) return;
        // 0x887A0005 = the GPU dropped the device (a GPU-side fault or hang): say why, and how to recover.
        if ((uint)hr.Value == 0x887A0005 && current?.Device != null)
        {
            var reason = current.Device->GetDeviceRemovedReason();
            throw new InvalidOperationException($"{what} failed: the GPU removed the DX12 device (reason 0x{(uint)reason.Value:X8}). " +
                                                "Reload the plugin to recover.");
        }
        throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    // ---------------------------------------------------------------- resources

    /// <summary>A texture both devices can use. Release with <see cref="SharedTexture.Dispose"/>.</summary>
    public sealed class SharedTexture : IDisposable
    {
        public ID3D12Resource* Resource12;
        public OwnTexture View11 = null!; // DX11 views onto the same memory
        public uint Width, Height;
        public DXGI_FORMAT Format;

        public void Dispose()
        {
            View11?.Dispose();
            D3DUtil.Release(ref Resource12);
        }
    }

    public SharedTexture CreateSharedTexture(uint width, uint height, DXGI_FORMAT format, bool dx12Writes)
    {
        var heap = new D3D12_HEAP_PROPERTIES { Type = D3D12_HEAP_TYPE_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
        var desc = new D3D12_RESOURCE_DESC
        {
            Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Width = width, Height = height, DepthOrArraySize = 1, MipLevels = 1, Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0), Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN,
            Flags = D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS | D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET |
                    (dx12Writes ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE),
        };
        ID3D12Resource* res;
        Check(Device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_SHARED, &desc, D3D12_RESOURCE_STATE_COMMON, null,
            __uuidof<ID3D12Resource>(), (void**)&res), "CreateCommittedResource(shared texture)");
        HANDLE handle;
        try
        {
            Check(Device->CreateSharedHandle((ID3D12DeviceChild*)res, null, 0x10000000, null, &handle), "CreateSharedHandle(texture)");
            ID3D11Texture2D* tex11;
            try { Check(dev11_1->OpenSharedResource1(handle, __uuidof<ID3D11Texture2D>(), (void**)&tex11), $"OpenSharedResource1({format}, {width}x{height})"); }
            finally { CloseHandle(handle); }
            var view = OwnTexture.Wrap(dev11, tex11);
            tex11->Release(); // the wrapper holds its own reference
            if (view == null) throw new InvalidOperationException("Could not create DX11 views on the shared texture");
            return new SharedTexture { Resource12 = res, View11 = view, Width = width, Height = height, Format = format };
        }
        catch
        {
            res->Release();
            throw;
        }
    }

    /// <summary>A DX12-only texture for compute shaders to read and write (UAV), in UNORDERED_ACCESS state.</summary>
    public ID3D12Resource* CreateTexture(uint width, uint height, DXGI_FORMAT format)
    {
        var heap = new D3D12_HEAP_PROPERTIES { Type = D3D12_HEAP_TYPE_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
        var desc = new D3D12_RESOURCE_DESC
        {
            Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Width = width, Height = height, DepthOrArraySize = 1, MipLevels = 1, Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0), Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN,
            Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
        };
        ID3D12Resource* res;
        Check(Device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, null,
            __uuidof<ID3D12Resource>(), (void**)&res), "CreateCommittedResource(texture)");
        return res;
    }

    public ID3D12Resource* CreateBuffer(ulong size, D3D12_HEAP_TYPE heapType, D3D12_RESOURCE_FLAGS flags, D3D12_RESOURCE_STATES state)
    {
        var heap = new D3D12_HEAP_PROPERTIES { Type = heapType, CreationNodeMask = 1, VisibleNodeMask = 1 };
        var desc = new D3D12_RESOURCE_DESC
        {
            Dimension = D3D12_RESOURCE_DIMENSION_BUFFER,
            Width = Math.Max(size, 256), Height = 1, DepthOrArraySize = 1, MipLevels = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, SampleDesc = new DXGI_SAMPLE_DESC(1, 0),
            Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR, Flags = flags,
        };
        ID3D12Resource* res;
        Check(Device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, state, null,
            __uuidof<ID3D12Resource>(), (void**)&res), "CreateCommittedResource(buffer)");
        return res;
    }

    // ---------------------------------------------------------------- frame flow

    /// <summary>DX11 side: everything recorded so far on the game's context must finish before DX12 starts.</summary>
    public ulong SignalFromDx11()
    {
        fenceValue++;
        ctx11->Signal(fence11, fenceValue);
        FrameProfiler.Step("flush: send the game's drawing so far to the graphics card");
        ctx11->Flush();
        return fenceValue;
    }

    /// <summary>Begin recording DX12 work for this frame.</summary>
    public ID3D12GraphicsCommandList4* Begin()
    {
        slot = (slot + 1) % FrameSlots;
        FrameProfiler.Step("wait for a free frame slot (the graphics card is still on earlier frames)");
        WaitForValue(slotFenceValue[slot]);
        FrameProfiler.Step("start the DX12 list");
        var allocator = (ID3D12CommandAllocator*)allocators[slot];
        allocator->Reset();
        list->Reset(allocator, null);
        return list;
    }

    /// <summary>Submit: the DX12 queue waits (on the GPU) for <paramref name="waitForDx11"/>, runs, then signals. Returns the "done" value.</summary>
    public ulong Submit(ulong waitForDx11)
    {
        list->Close();
        queue->Wait(fence12, waitForDx11);
        var lists = stackalloc ID3D12CommandList*[1] { (ID3D12CommandList*)list };
        queue->ExecuteCommandLists(1, lists);
        fenceValue++;
        queue->Signal(fence12, fenceValue);
        slotFenceValue[slot] = fenceValue;
        return fenceValue;
    }

    /// <summary>DX11 side: wait (on the GPU) until DX12 reached <paramref name="value"/> before using its results.</summary>
    public void WaitInDx11(ulong value) => ctx11->Wait(fence11, value);

    /// <summary>CPU wait for all submitted DX12 work (resizing, shutdown).</summary>
    public void WaitIdle() => WaitForValue(fenceValue);

    /// <summary>The latest fence value issued (by either side); waiting for it waits for everything so far.</summary>
    public ulong LatestValue => fenceValue;

    /// <summary>True when the GPU has passed <paramref name="value"/> (no waiting).</summary>
    public bool IsDone(ulong value) => fence12 != null && fence12->GetCompletedValue() >= value;

    /// <summary>CPU wait until the GPU passed <paramref name="value"/>.</summary>
    public void WaitFor(ulong value) => WaitForValue(value);

    private void WaitForValue(ulong value)
    {
        if (value == 0 || fence12 == null || fence12->GetCompletedValue() >= value) return;
        fence12->SetEventOnCompletion(value, (HANDLE)fenceEvent.SafeWaitHandle.DangerousGetHandle());
        if (!fenceEvent.WaitOne(2000))
            Plugin.Log.Warning("DX12 bridge: GPU wait timed out (2 s).");
    }

    public void Dispose()
    {
        if (Ready) WaitIdle();
        Ready = false;
        D3DUtil.Release(ref list);
        for (var i = 0; i < FrameSlots; i++)
        {
            var a = (ID3D12CommandAllocator*)allocators[i];
            D3DUtil.Release(ref a);
            allocators[i] = 0;
        }
        D3DUtil.Release(ref queue);
        D3DUtil.Release(ref fence11);
        D3DUtil.Release(ref fence12);
        var d = Device;
        D3DUtil.Release(ref d);
        Device = null;
        D3DUtil.Release(ref ctx11);
        D3DUtil.Release(ref dev11_1);
        D3DUtil.Release(ref dev11);
        fenceEvent.Dispose();
    }
}
