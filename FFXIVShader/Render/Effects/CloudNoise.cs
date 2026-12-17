using System;
using System.Threading.Tasks;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FFXIVShader.Render;

/// <summary>
/// The noise volumes the volumetric clouds are carved from (the approach of Schneider's "Nubis" clouds,
/// Horizon Zero Dawn), all tiling in every direction, 16 bits per
/// channel (with 8, thin cloud enlarged over kilometres shows every step as a contour line):
///   Shape (128^3): R = Perlin-Worley (billowy gradient noise pushed into cellular blobs) = base shapes;
///                  G, B, A = Worley (cellular) fBm at increasing frequencies = shape breakup.
///   Detail (32^3): R, G, B = Worley fBm at increasing frequencies = crisp "cauliflower" edge erosion.
/// Generated once on a worker thread (about a second), then uploaded on the render thread.
/// </summary>
public sealed unsafe class CloudNoise : IDisposable
{
    public const int ShapeSize = 128, DetailSize = 32;
    private ushort[]? shapeData, detailData;
    private readonly Task generator;
    private ID3D11Texture3D* shapeTex, detailTex;
    private ID3D11ShaderResourceView* shapeSrv, detailSrv;

    public CloudNoise() => generator = Task.Run(() =>
    {
        shapeData = Generate(ShapeSize, Shape);
        detailData = Generate(DetailSize, Detail);
    });

    /// <summary>Render thread: true once both volumes are generated and uploaded.</summary>
    public bool TryGet(ID3D11Device* device, out nint shape, out nint detail)
    {
        shape = detail = 0;
        if (shapeSrv == null)
        {
            if (!generator.IsCompleted || shapeData == null || detailData == null) return false;
            if (!Upload(device, ShapeSize, shapeData, out shapeTex, out shapeSrv) ||
                !Upload(device, DetailSize, detailData, out detailTex, out detailSrv)) { Dispose(); return false; }
            shapeData = detailData = null;
        }
        shape = (nint)shapeSrv;
        detail = (nint)detailSrv;
        return true;
    }

    private static bool Upload(ID3D11Device* device, int size, ushort[] data, out ID3D11Texture3D* tex, out ID3D11ShaderResourceView* srv)
    {
        tex = null; srv = null;
        var desc = new D3D11_TEXTURE3D_DESC
        {
            Width = (uint)size, Height = (uint)size, Depth = (uint)size, MipLevels = 1,
            Format = DXGI_FORMAT_R16G16B16A16_UNORM, Usage = D3D11_USAGE_IMMUTABLE, BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
        };
        fixed (ushort* p = data)
        {
            var init = new D3D11_SUBRESOURCE_DATA { pSysMem = p, SysMemPitch = (uint)size * 8, SysMemSlicePitch = (uint)(size * size * 8) };
            ID3D11Texture3D* t;
            if (device->CreateTexture3D(&desc, &init, &t).FAILED) return false;
            tex = t;
        }
        ID3D11ShaderResourceView* view;
        if (device->CreateShaderResourceView((ID3D11Resource*)tex, null, &view).FAILED) return false;
        srv = view;
        return true;
    }

    // ---------------------------------------------------------------- generation (all tiling over [0,1)^3)

    private static uint Hash(int x, int y, int z, int seed)
    {
        var h = (uint)(x * 73856093 ^ y * 19349663 ^ z * 83492791) ^ (uint)seed * 2654435761u;
        h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15; h *= 0x27d4eb2d; h ^= h >> 16;
        return h;
    }

    private static float Rand(int x, int y, int z, int seed) => (Hash(x, y, z, seed) & 0xFFFFFF) / 16777216f;
    private static int Wrap(int v, int period) => ((v % period) + period) % period;

    private static readonly (float X, float Y, float Z)[] Gradients =
    {
        (1, 1, 0), (-1, 1, 0), (1, -1, 0), (-1, -1, 0), (1, 0, 1), (-1, 0, 1),
        (1, 0, -1), (-1, 0, -1), (0, 1, 1), (0, -1, 1), (0, 1, -1), (0, -1, -1),
    };

    /// <summary>Perlin gradient noise, <paramref name="cells"/> lattice cells per tile; about -1..1.</summary>
    private static float Perlin(float x, float y, float z, int cells, int seed)
    {
        x *= cells; y *= cells; z *= cells;
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y), z0 = (int)MathF.Floor(z);
        float fx = x - x0, fy = y - y0, fz = z - z0;
        float Fade(float t) => t * t * t * (t * (t * 6 - 15) + 10);
        float G(int dx, int dy, int dz)
        {
            var g = Gradients[Hash(Wrap(x0 + dx, cells), Wrap(y0 + dy, cells), Wrap(z0 + dz, cells), seed) % 12];
            return g.X * (fx - dx) + g.Y * (fy - dy) + g.Z * (fz - dz);
        }
        float L(float a, float b, float t) => a + (b - a) * t;
        float u = Fade(fx), v = Fade(fy), w = Fade(fz);
        return L(L(L(G(0, 0, 0), G(1, 0, 0), u), L(G(0, 1, 0), G(1, 1, 0), u), v),
                 L(L(G(0, 0, 1), G(1, 0, 1), u), L(G(0, 1, 1), G(1, 1, 1), u), v), w);
    }

    /// <summary>Inverted Worley noise: 1 at feature points, falling towards 0 between them.</summary>
    private static float Worley(float x, float y, float z, int cells, int seed)
    {
        x *= cells; y *= cells; z *= cells;
        int cx = (int)MathF.Floor(x), cy = (int)MathF.Floor(y), cz = (int)MathF.Floor(z);
        var best = 9f;
        for (var dz = -1; dz <= 1; dz++)
        for (var dy = -1; dy <= 1; dy++)
        for (var dx = -1; dx <= 1; dx++)
        {
            int gx = cx + dx, gy = cy + dy, gz = cz + dz;
            int wx = Wrap(gx, cells), wy = Wrap(gy, cells), wz = Wrap(gz, cells);
            float px = gx + Rand(wx, wy, wz, seed) - x, py = gy + Rand(wx, wy, wz, seed + 101) - y, pz = gz + Rand(wx, wy, wz, seed + 202) - z;
            best = MathF.Min(best, px * px + py * py + pz * pz);
        }
        return 1 - Math.Clamp(MathF.Sqrt(best), 0, 1);
    }

    private static float WorleyFbm(float x, float y, float z, int cells, int seed) =>
        Worley(x, y, z, cells, seed) * 0.625f + Worley(x, y, z, cells * 2, seed + 1) * 0.25f + Worley(x, y, z, cells * 4, seed + 2) * 0.125f;

    private static float Remap(float v, float lo, float hi, float newLo, float newHi) =>
        newLo + (v - lo) / MathF.Max(hi - lo, 1e-5f) * (newHi - newLo);

    private static (float, float, float, float) Shape(float u, float v, float w)
    {
        // Perlin fBm (4 octaves) remapped by Worley fBm: soft billows inside cellular blobs.
        float perlin = 0, amp = 1, norm = 0;
        for (var o = 0; o < 4; o++)
        {
            perlin += Perlin(u, v, w, 4 << o, 10 + o) * amp;
            norm += amp;
            amp *= 0.5f;
        }
        perlin = Math.Clamp(perlin / norm * 0.7f + 0.5f, 0, 1);
        var worley = WorleyFbm(u, v, w, 4, 20);
        var perlinWorley = Math.Clamp(Remap(perlin, 0, 1, worley, 1), 0, 1);
        return (perlinWorley, WorleyFbm(u, v, w, 8, 30), WorleyFbm(u, v, w, 16, 40), WorleyFbm(u, v, w, 32, 50));
    }

    private static (float, float, float, float) Detail(float u, float v, float w) =>
        (WorleyFbm(u, v, w, 2, 60), WorleyFbm(u, v, w, 4, 70), WorleyFbm(u, v, w, 8, 80), 1f);

    /// <summary>
    /// Evaluate a volume, then stretch each channel so its 1st..99th percentile spans 0..1. The raw noise
    /// sits in a narrow band (Perlin-Worley mostly 0.6..0.9), which made coverage unable to carve gaps.
    /// </summary>
    private static ushort[] Generate(int size, Func<float, float, float, (float, float, float, float)> fn)
    {
        var n = size * size * size;
        var values = new float[n * 4];
        Parallel.For(0, size, z =>
        {
            for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var (r, g, b, a) = fn((x + 0.5f) / size, (y + 0.5f) / size, (z + 0.5f) / size);
                var o = ((z * size + y) * size + x) * 4;
                values[o] = r; values[o + 1] = g; values[o + 2] = b; values[o + 3] = a;
            }
        });
        var result = new ushort[n * 4];
        var sampleStep = Math.Max(1, n / 65536);
        for (var c = 0; c < 4; c++)
        {
            var sample = new float[(n + sampleStep - 1) / sampleStep];
            for (int i = 0, k = 0; i < n; i += sampleStep, k++) sample[k] = values[i * 4 + c];
            Array.Sort(sample);
            float lo = sample[(int)(sample.Length * 0.01)], hi = sample[(int)(sample.Length * 0.99)];
            var scale = hi - lo > 1e-4f ? 1 / (hi - lo) : 0;
            for (var i = 0; i < n; i++)
                result[i * 4 + c] = (ushort)(Math.Clamp((values[i * 4 + c] - lo) * scale, 0, 1) * 65535 + 0.5f);
        }
        return result;
    }

    public void Dispose()
    {
        D3DUtil.Release(ref shapeSrv);
        D3DUtil.Release(ref detailSrv);
        D3DUtil.Release(ref shapeTex);
        D3DUtil.Release(ref detailTex);
    }
}
