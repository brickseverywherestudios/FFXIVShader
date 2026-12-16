using System;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Collects the sun's shadow data every frame, without any CPU readback (see docs/findings.md):
/// the game builds its screen-space sun-shadow mask (Unk48) with one pass per cascade, and each
/// of those passes has in its pixel-shader constants
///   cb3 (128 bytes): rows 0-2 = view-space -> shadow (u, v, depth) transform for that cascade
///   cb4 (512 bytes): row 1 = sun direction in view space
/// At the end of each such pass we GPU-copy cb3 into our buffer for that cascade (and cb4 once).
/// Our shaders bind these copies; the shadow atlas itself is RenderTargetManager.Unk128.
/// </summary>
public sealed unsafe class SunShadow : IDisposable
{
    public const int MaxCascades = 5;

    /// <summary>Cascades captured so far this frame (5 when the game drew normal sun shadows).</summary>
    public int CascadesThisFrame { get; private set; }
    public int CascadesLastFrame { get; private set; }

    private ID3D11DeviceContext* ctx;
    private ID3D11Device* device;
    private readonly nint[] cascadeBuffers = new nint[MaxCascades];
    private ID3D11Buffer* sunBuffer;
    private uint sunBufferSize;
    private nint previousTarget;
    private bool lightingSeen;

    private static readonly int Unk48Offset = RenderInfo.OffsetOf("Unk48");
    private static readonly int Unk128Offset = RenderInfo.OffsetOf("Unk128");
    private static readonly int LightDiffuseOffset = RenderInfo.OffsetOf("LightDiffuse");

    public SunShadow()
    {
        try { D3DUtil.GetGameDevice(out ctx, out device); }
        catch (Exception e) { Plugin.Log.Error(e, "SunShadow init"); }
    }

    /// <summary>The shadow atlas (2048x10240 depth, 5 slices) as a shader view, or 0.</summary>
    public nint AtlasSrv
    {
        get
        {
            var rtm = RenderTargetManager.Instance();
            return FullscreenPass.Srv(RenderInfo.TextureAt(rtm, Unk128Offset));
        }
    }

    /// <summary>Constant buffers to bind after our own b0: cascades 0-4 (b1-b5), then the sun (b6).</summary>
    public bool TryGetBuffers(Span<nint> six)
    {
        if (CascadesThisFrame < MaxCascades || sunBuffer == null) return false;
        for (var i = 0; i < MaxCascades; i++) six[i] = cascadeBuffers[i];
        six[MaxCascades] = (nint)sunBuffer;
        return true;
    }

    /// <summary>Render thread, from the DoSetTargetCommand hook, BEFORE the game performs the switch.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        var prev = previousTarget;
        previousTarget = cmd->RenderTargetCount >= 1 ? (nint)cmd->RenderTargets[0].Value : 0;
        if (device == null) return;

        var rtm = RenderTargetManager.Instance();
        if (rtm == null) return;
        if (previousTarget == (nint)RenderInfo.TextureAt(rtm, LightDiffuseOffset)) lightingSeen = true;

        // Only the sun-mask passes before lighting; later Unk48 passes are something else.
        if (lightingSeen || CascadesThisFrame >= MaxCascades || prev == 0 ||
            prev != (nint)RenderInfo.TextureAt(rtm, Unk48Offset)) return;

        var cbs = stackalloc ID3D11Buffer*[2];
        ctx->PSGetConstantBuffers(3, 2, cbs);
        try
        {
            if (cbs[0] == null || cbs[1] == null) return;
            D3D11_BUFFER_DESC d3, d4;
            cbs[0]->GetDesc(&d3);
            cbs[1]->GetDesc(&d4);
            if (d3.ByteWidth != 128 || d4.ByteWidth < 32) return; // the setup pass has no cascade data

            var k = CascadesThisFrame;
            var dst = (ID3D11Buffer*)cascadeBuffers[k];
            if (dst == null)
            {
                dst = CreateBuffer(128);
                if (dst == null) return;
                cascadeBuffers[k] = (nint)dst;
            }
            ctx->CopyResource((ID3D11Resource*)dst, (ID3D11Resource*)cbs[0]);

            if (k == 0)
            {
                if (sunBuffer == null || sunBufferSize != d4.ByteWidth)
                {
                    D3DUtil.Release(ref sunBuffer);
                    sunBuffer = CreateBuffer(d4.ByteWidth);
                    sunBufferSize = d4.ByteWidth;
                }
                if (sunBuffer != null) ctx->CopyResource((ID3D11Resource*)sunBuffer, (ID3D11Resource*)cbs[1]);
            }
            CascadesThisFrame = k + 1;
        }
        finally
        {
            if (cbs[0] != null) cbs[0]->Release();
            if (cbs[1] != null) cbs[1]->Release();
        }
    }

    private ID3D11Buffer* CreateBuffer(uint size)
    {
        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = size,
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER,
        };
        ID3D11Buffer* b;
        return device->CreateBuffer(&desc, null, &b).SUCCEEDED ? b : null;
    }

    /// <summary>Render thread, once per frame from the Present hook (after all effects ran).</summary>
    public void OnPresent()
    {
        CascadesLastFrame = CascadesThisFrame;
        CascadesThisFrame = 0;
        lightingSeen = false;
        previousTarget = 0;
    }

    public void Dispose()
    {
        for (var i = 0; i < cascadeBuffers.Length; i++)
        {
            var b = (ID3D11Buffer*)cascadeBuffers[i];
            D3DUtil.Release(ref b);
            cascadeBuffers[i] = 0;
        }
        D3DUtil.Release(ref sunBuffer);
        D3DUtil.Release(ref device);
        D3DUtil.Release(ref ctx);
    }
}
