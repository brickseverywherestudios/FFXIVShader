using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace FFXIVShader.Render;

/// <summary>
/// Saves and restores every piece of D3D11 pipeline state our passes can touch.
///
/// This matters more than usual in FFXIV: the game caches its own copy of the bound state
/// (see ImmediateContext.CurrentPixelShader etc.) and skips "redundant" Set calls. If we left
/// anything changed, the game would believe its old state is still bound and render wrong.
/// So: Capture() before our pass, Restore() after, always in pairs, on the render thread.
///
/// Compute-shader state is not covered; capture it here before any pass that uses compute.
/// </summary>
public sealed unsafe class StateBlock
{
    private const int MaxClassInstances = 256;
    private const int MaxViewports = D3D11.D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE;
    private const int MaxRenderTargets = D3D11.D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT;
    private const int MaxSrvs = D3D11.D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT;          // 128
    private const int MaxSamplers = D3D11.D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT;             // 16
    private const int MaxCbs = D3D11.D3D11_COMMONSHADER_CONSTANT_BUFFER_API_SLOT_COUNT;      // 14

    // Input assembler
    private ID3D11InputLayout* inputLayout;
    private D3D_PRIMITIVE_TOPOLOGY topology;
    private ID3D11Buffer* vertexBuffer0;
    private uint vbStride, vbOffset;
    private ID3D11Buffer* indexBuffer;
    private DXGI_FORMAT ibFormat;
    private uint ibOffset;

    // Shader stages (shader + class instances)
    private readonly ShaderSlot vs = new(), hs = new(), ds = new(), gs = new(), ps = new();

    // Shader inputs. All pixel-shader slots are saved, because binding a texture as a render
    // target silently unbinds it from every input slot it was in, not just the ones we use.
    private readonly nint[] vsCbs = new nint[MaxCbs];
    private readonly nint[] psCbs = new nint[MaxCbs];
    private readonly nint[] psSrvs = new nint[MaxSrvs];
    private readonly nint[] psSamplers = new nint[MaxSamplers];

    // Rasterizer
    private ID3D11RasterizerState* rasterizer;
    private uint viewportCount, scissorCount;
    private readonly D3D11_VIEWPORT[] viewports = new D3D11_VIEWPORT[MaxViewports];
    private readonly RECT[] scissors = new RECT[MaxViewports];

    // Output merger
    private readonly nint[] renderTargets = new nint[MaxRenderTargets];
    private ID3D11DepthStencilView* depthStencilView;
    private ID3D11BlendState* blendState;
    private readonly float[] blendFactor = new float[4];
    private uint sampleMask;
    private ID3D11DepthStencilState* depthStencilState;
    private uint stencilRef;

    private bool captured;

    private sealed class ShaderSlot
    {
        public void* Shader;
        public readonly nint[] Instances = new nint[MaxClassInstances];
        public uint InstanceCount;
    }

    public void Capture(ID3D11DeviceContext* c)
    {
        if (captured) Restore(c); // never leak a previous capture

        ID3D11InputLayout* il; c->IAGetInputLayout(&il); inputLayout = il;
        D3D_PRIMITIVE_TOPOLOGY topo; c->IAGetPrimitiveTopology(&topo); topology = topo;
        ID3D11Buffer* vb; uint stride, off;
        c->IAGetVertexBuffers(0, 1, &vb, &stride, &off); vertexBuffer0 = vb; vbStride = stride; vbOffset = off;
        ID3D11Buffer* ib; DXGI_FORMAT fmt; uint ibOff;
        c->IAGetIndexBuffer(&ib, &fmt, &ibOff); indexBuffer = ib; ibFormat = fmt; ibOffset = ibOff;

        fixed (nint* inst = vs.Instances) { ID3D11VertexShader* s; uint n = MaxClassInstances; c->VSGetShader(&s, (ID3D11ClassInstance**)inst, &n); vs.Shader = s; vs.InstanceCount = n; }
        fixed (nint* inst = hs.Instances) { ID3D11HullShader* s; uint n = MaxClassInstances; c->HSGetShader(&s, (ID3D11ClassInstance**)inst, &n); hs.Shader = s; hs.InstanceCount = n; }
        fixed (nint* inst = ds.Instances) { ID3D11DomainShader* s; uint n = MaxClassInstances; c->DSGetShader(&s, (ID3D11ClassInstance**)inst, &n); ds.Shader = s; ds.InstanceCount = n; }
        fixed (nint* inst = gs.Instances) { ID3D11GeometryShader* s; uint n = MaxClassInstances; c->GSGetShader(&s, (ID3D11ClassInstance**)inst, &n); gs.Shader = s; gs.InstanceCount = n; }
        fixed (nint* inst = ps.Instances) { ID3D11PixelShader* s; uint n = MaxClassInstances; c->PSGetShader(&s, (ID3D11ClassInstance**)inst, &n); ps.Shader = s; ps.InstanceCount = n; }

        fixed (nint* p = vsCbs) c->VSGetConstantBuffers(0, MaxCbs, (ID3D11Buffer**)p);
        fixed (nint* p = psCbs) c->PSGetConstantBuffers(0, MaxCbs, (ID3D11Buffer**)p);
        fixed (nint* p = psSrvs) c->PSGetShaderResources(0, MaxSrvs, (ID3D11ShaderResourceView**)p);
        fixed (nint* p = psSamplers) c->PSGetSamplers(0, MaxSamplers, (ID3D11SamplerState**)p);

        ID3D11RasterizerState* rs; c->RSGetState(&rs); rasterizer = rs;
        uint nv = MaxViewports;
        fixed (D3D11_VIEWPORT* v = viewports) c->RSGetViewports(&nv, v);
        viewportCount = nv;
        uint ns = MaxViewports;
        fixed (RECT* r = scissors) c->RSGetScissorRects(&ns, r);
        scissorCount = ns;

        ID3D11DepthStencilView* dsv;
        fixed (nint* rtv = renderTargets) c->OMGetRenderTargets(MaxRenderTargets, (ID3D11RenderTargetView**)rtv, &dsv);
        depthStencilView = dsv;
        ID3D11BlendState* bs; uint mask;
        fixed (float* f = blendFactor) c->OMGetBlendState(&bs, f, &mask);
        blendState = bs; sampleMask = mask;
        ID3D11DepthStencilState* dss; uint sref;
        c->OMGetDepthStencilState(&dss, &sref); depthStencilState = dss; stencilRef = sref;

        captured = true;
    }

    public void Restore(ID3D11DeviceContext* c)
    {
        if (!captured) return;
        captured = false;

        c->IASetInputLayout(inputLayout);
        c->IASetPrimitiveTopology(topology);
        var vb = vertexBuffer0; var stride = vbStride; var off = vbOffset;
        c->IASetVertexBuffers(0, 1, &vb, &stride, &off);
        c->IASetIndexBuffer(indexBuffer, ibFormat, ibOffset);

        fixed (nint* inst = vs.Instances) c->VSSetShader((ID3D11VertexShader*)vs.Shader, (ID3D11ClassInstance**)inst, vs.InstanceCount);
        fixed (nint* inst = hs.Instances) c->HSSetShader((ID3D11HullShader*)hs.Shader, (ID3D11ClassInstance**)inst, hs.InstanceCount);
        fixed (nint* inst = ds.Instances) c->DSSetShader((ID3D11DomainShader*)ds.Shader, (ID3D11ClassInstance**)inst, ds.InstanceCount);
        fixed (nint* inst = gs.Instances) c->GSSetShader((ID3D11GeometryShader*)gs.Shader, (ID3D11ClassInstance**)inst, gs.InstanceCount);
        fixed (nint* inst = ps.Instances) c->PSSetShader((ID3D11PixelShader*)ps.Shader, (ID3D11ClassInstance**)inst, ps.InstanceCount);

        c->RSSetState(rasterizer);
        fixed (D3D11_VIEWPORT* v = viewports) c->RSSetViewports(viewportCount, v);
        fixed (RECT* r = scissors) c->RSSetScissorRects(scissorCount, r);

        fixed (nint* rtv = renderTargets) c->OMSetRenderTargets(MaxRenderTargets, (ID3D11RenderTargetView**)rtv, depthStencilView);
        fixed (float* f = blendFactor) c->OMSetBlendState(blendState, f, sampleMask);
        c->OMSetDepthStencilState(depthStencilState, stencilRef);

        // Inputs after outputs: re-binding the game's render targets first means none of our
        // textures are still bound as outputs when the game's input textures go back in.
        fixed (nint* p = vsCbs) c->VSSetConstantBuffers(0, MaxCbs, (ID3D11Buffer**)p);
        fixed (nint* p = psCbs) c->PSSetConstantBuffers(0, MaxCbs, (ID3D11Buffer**)p);
        fixed (nint* p = psSrvs) c->PSSetShaderResources(0, MaxSrvs, (ID3D11ShaderResourceView**)p);
        fixed (nint* p = psSamplers) c->PSSetSamplers(0, MaxSamplers, (ID3D11SamplerState**)p);

        ReleaseAll();
    }

    /// <summary>The Get* calls above each added a COM reference; drop them now that state is re-bound.</summary>
    private void ReleaseAll()
    {
        Release(ref inputLayout);
        Release(ref vertexBuffer0);
        Release(ref indexBuffer);
        foreach (var s in new[] { vs, hs, ds, gs, ps })
        {
            if (s.Shader != null) { ((IUnknown*)s.Shader)->Release(); s.Shader = null; }
            for (var i = 0; i < s.InstanceCount; i++)
                if (s.Instances[i] != 0) { ((IUnknown*)s.Instances[i])->Release(); s.Instances[i] = 0; }
            s.InstanceCount = 0;
        }
        ReleaseArray(vsCbs);
        ReleaseArray(psCbs);
        ReleaseArray(psSrvs);
        ReleaseArray(psSamplers);
        Release(ref rasterizer);
        ReleaseArray(renderTargets);
        Release(ref depthStencilView);
        Release(ref blendState);
        Release(ref depthStencilState);
    }

    private static void ReleaseArray(nint[] items)
    {
        for (var i = 0; i < items.Length; i++)
            if (items[i] != 0) { ((IUnknown*)items[i])->Release(); items[i] = 0; }
    }

    private static void Release<T>(ref T* p) where T : unmanaged
    {
        if (p != null) ((IUnknown*)p)->Release();
        p = null;
    }
}
