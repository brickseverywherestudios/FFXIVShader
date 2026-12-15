using System;
using System.Runtime.InteropServices;
using System.Text;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using GameDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;

namespace FFXIVShader.Render;

/// <summary>Small helpers shared by every pass: game device access, shader compiling, COM cleanup.</summary>
public static unsafe class D3DUtil
{
    /// <summary>One triangle covering the whole target. Needs no vertex buffer; gives uv 0..1.</summary>
    public const string FullscreenVs = @"
struct VsOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VsOut VSMain(uint id : SV_VertexID)
{
    VsOut o;
    o.uv = float2((id << 1) & 2, id & 2);
    o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}
";

    /// <summary>The game's immediate context (AddRef'd) and the real device behind it (AddRef'd).</summary>
    public static void GetGameDevice(out ID3D11DeviceContext* ctx, out ID3D11Device* device)
    {
        var gameDevice = GameDevice.Instance();
        if (gameDevice == null || gameDevice->D3D11DeviceContext == null)
            throw new InvalidOperationException("Game device not available");
        ctx = (ID3D11DeviceContext*)gameDevice->D3D11DeviceContext;
        ctx->AddRef();
        ID3D11Device* dev;
        ctx->GetDevice(&dev);
        device = dev;
    }

    public static ID3D11VertexShader* CreateVs(ID3D11Device* device, string hlsl, string entry)
    {
        var blob = Compile(hlsl, entry, "vs_5_0");
        try
        {
            ID3D11VertexShader* s;
            Check(device->CreateVertexShader(blob->GetBufferPointer(), blob->GetBufferSize(), null, &s), "CreateVertexShader");
            return s;
        }
        finally { blob->Release(); }
    }

    public static ID3D11PixelShader* CreatePs(ID3D11Device* device, string hlsl, string entry)
    {
        var blob = Compile(hlsl, entry, "ps_5_0");
        try
        {
            ID3D11PixelShader* s;
            Check(device->CreatePixelShader(blob->GetBufferPointer(), blob->GetBufferSize(), null, &s), "CreatePixelShader");
            return s;
        }
        finally { blob->Release(); }
    }

    public static ID3DBlob* Compile(string hlsl, string entry, string target)
    {
        var src = Encoding.ASCII.GetBytes(hlsl);
        var entryBytes = Encoding.ASCII.GetBytes(entry + "\0");
        var targetBytes = Encoding.ASCII.GetBytes(target + "\0");
        ID3DBlob* code = null;
        ID3DBlob* errors = null;
        HRESULT hr;
        fixed (byte* pSrc = src)
        fixed (byte* pEntry = entryBytes)
        fixed (byte* pTarget = targetBytes)
        {
            hr = DirectX.D3DCompile(pSrc, (nuint)src.Length, null, null, null,
                (sbyte*)pEntry, (sbyte*)pTarget, 0, 0, &code, &errors);
        }
        var msg = errors != null ? Marshal.PtrToStringAnsi((nint)errors->GetBufferPointer()) : null;
        if (errors != null) errors->Release();
        if (hr.FAILED)
            throw new InvalidOperationException($"Shader compile failed ({entry}): {msg}");
        return code;
    }

    public static void Check(HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    public static void Release<T>(ref T* p) where T : unmanaged
    {
        if (p != null) ((IUnknown*)p)->Release();
        p = null;
    }
}
