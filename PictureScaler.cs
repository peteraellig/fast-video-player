using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace CuePlayer;

/// <summary>
/// CPU scaling of a planar YUV picture (any subsampling, 8-16 bit) into UYVY 8 bit at the output size, fitted (bars): tent filter,
/// widened by the scale when the picture gets smaller - the same filter as the GPU shaders. Used by <see cref="FfmpegVideo"/> and
/// <see cref="VmxVideo"/>. One instance per reader (keeps the filter tables of the current size).
/// </summary>
internal sealed unsafe class PictureScaler
{
    public static readonly ParallelOptions Rows = new() { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) };
    private ScaleTables? _tables;
    private (PictureFit, int, int, int, int) _key;
    /// <summary>
    /// Filter taps per output column / row: index of the first source pixel and K weights (tent, as in the shader; only the taps with
    /// weight > 0, short ones padded with 0 - the line buffers have <see cref="Pad"/> spare values). Pinned, read through pointers.
    /// </summary>
    private sealed class Taps
    {
        public int K;
        private int[] _start = [];
        private float[] _w = [];
        public int* Start;
        public float* W;

        /// <summary><paramref name="outN"/> output pixels from <paramref name="srcN"/> source pixels (scale srcN/outN).</summary>
        public static Taps Make(int srcN, int outN, double scale)
        {
            // very small targets (4K -> 160x90 thumbnail, scale 24): the radius is capped so the taps fit the line padding
            double r = Math.Min(Math.Max(scale, 1.0), Pad / 2 - 1);
            var first = new int[outN];
            var weights = new double[outN][];
            int K = 1;
            for (int o = 0; o < outN; o++)
            {
                double c = (o + 0.5) * scale - 0.5;
                int a = Math.Max((int)Math.Ceiling(c - r), 0), b = Math.Min((int)Math.Floor(c + r), srcN - 1);
                while (a <= b && 1 - Math.Abs(a - c) / r <= 0) a++;
                while (b >= a && 1 - Math.Abs(b - c) / r <= 0) b--;
                if (a > b) { first[o] = Math.Clamp((int)Math.Round(c), 0, srcN - 1); weights[o] = [1]; continue; }
                var w = new double[b - a + 1];
                double sum = 0;
                for (int i = a; i <= b; i++) sum += w[i - a] = 1 - Math.Abs(i - c) / r;
                for (int i = 0; i < w.Length; i++) w[i] /= sum;
                first[o] = a; weights[o] = w;
                K = Math.Max(K, w.Length);
            }
            if (K > Pad) throw new InvalidOperationException($"scale {scale:0.##} too large");
            var t = new Taps { K = K, _start = GC.AllocateArray<int>(outN, pinned: true), _w = GC.AllocateArray<float>(outN * K, pinned: true) };
            t.Start = (int*)Marshal.UnsafeAddrOfPinnedArrayElement(t._start, 0);
            t.W = (float*)Marshal.UnsafeAddrOfPinnedArrayElement(t._w, 0);
            for (int o = 0; o < outN; o++)
            {
                t._start[o] = first[o];
                for (int i = 0; i < weights[o].Length; i++) t._w[o * K + i] = (float)weights[o][i];
            }
            return t;
        }
    }

    private const int Pad = 32;   // spare zero values after each line buffer (taps padded with weight 0 may read past the end)

    private sealed class ScaleTables { public Taps LumaX = null!, ChromaX = null!, Y = null!, ChromaY = null!; }

    /// <summary>
    /// Planar YUV (any subsampling, 8-16 bit) -> UYVY 8 bit, fitted. Separable per output row: the source rows are combined first
    /// (vertical), then the columns.
    /// </summary>
    public void Scale(byte* p0, byte* p1, byte* p2, int l0, int l1, int l2, FfmpegVideo.SrcFormat sf, byte* dst, PictureFit fit, int ow, int oh)
    {
        int sw = fit.SrcW, sh = fit.SrcH;
        // tables made once per picture size / layout
        var key = (fit, sf.CwShift, sf.ChShift, ow, oh);
        if (_tables == null || !_key.Equals(key)) { _tables = null; _key = key; }
        int cw = (sw + (1 << sf.CwShift) - 1) >> sf.CwShift, ch = (sh + (1 << sf.ChShift) - 1) >> sf.ChShift;
        var t = _tables ??= new ScaleTables
        {
            LumaX = Taps.Make(sw, fit.FW, sw / (double)fit.FW),
            ChromaX = Taps.Make(cw, fit.FW / 2, cw / (fit.FW / 2.0)),
            Y = Taps.Make(sh, fit.FH, sh / (double)fit.FH),
            ChromaY = Taps.Make(ch, fit.FH, ch / (double)fit.FH),
        };
        int bytes = sf.Bytes;
        float mul = sf.Mul;
        // full range (0-255) -> limited (16-235 / 16-240), in 10 bit
        float yMul = sf.Full ? 219f / 255f : 1f, yAdd = sf.Full ? 64f : 0f;
        float cMul = sf.Full ? 224f / 255f : 1f, cAdd = sf.Full ? 512f * (1f - 224f / 255f) : 0f;
        Parallel.For(0, oh, Rows, Row);

        // fully optimised from the first call: tier-0 code made the first ~0.5 s too slow (pictures missed at the start)
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        void Row(int row)
        {
            uint* d = (uint*)(dst + (long)row * ow * 2);
            int fy = row - fit.Y0;
            if (fy < 0 || fy >= fit.FH) { for (int x = 0; x < ow / 2; x++) d[x] = 0x10801080; return; }   // bar above / below
            for (int x = 0; x < fit.X0 / 2; x++) d[x] = 0x10801080;
            for (int x = (fit.X0 + fit.FW) / 2; x < ow / 2; x++) d[x] = 0x10801080;
            float* ly = stackalloc float[sw + Pad];
            float* lu = stackalloc float[cw + Pad];
            float* lv = stackalloc float[cw + Pad];
            new Span<float>(ly, sw + Pad).Clear();
            new Span<float>(lu, cw + Pad).Clear();
            new Span<float>(lv, cw + Pad).Clear();
            // vertical: the source rows of this output row, weighted (and brought to 10 bit)
            for (int k = 0, K = t.Y.K; k < K; k++)
            {
                float w = t.Y.W[fy * K + k];
                if (w != 0) AddRow(ly, p0 + (long)(t.Y.Start[fy] + k) * l0, sw, w * mul, bytes);
            }
            for (int k = 0, K = t.ChromaY.K; k < K; k++)
            {
                float w = t.ChromaY.W[fy * K + k];
                if (w == 0) continue;
                long sr = t.ChromaY.Start[fy] + k;
                AddRow(lu, p1 + sr * l1, cw, w * mul, bytes);
                AddRow(lv, p2 + sr * l2, cw, w * mul, bytes);
            }
            // horizontal: one output pair = two luma, one u, one v
            uint* o = d + fit.X0 / 2;
            int* lxs = t.LumaX.Start, cxs = t.ChromaX.Start;
            float* lxw = t.LumaX.W, cxw = t.ChromaX.W;
            int lk = t.LumaX.K, ck = t.ChromaX.K;
            for (int x = 0; x < fit.FW / 2; x++)
            {
                uint y0 = To8(Sum(ly + lxs[2 * x], lxw + 2 * x * lk, lk) * yMul + yAdd);
                uint y1 = To8(Sum(ly + lxs[2 * x + 1], lxw + (2 * x + 1) * lk, lk) * yMul + yAdd);
                float* cw0 = cxw + x * ck;
                uint u = To8(Sum(lu + cxs[x], cw0, ck) * cMul + cAdd), v = To8(Sum(lv + cxs[x], cw0, ck) * cMul + cAdd);
                o[x] = u | (y0 << 8) | (v << 16) | (y1 << 24);
            }
        }
    }

    /// <summary>acc[x] += src[x] * w for one row of 8 or 16 bit samples (8 at a time with AVX2).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AddRow(float* acc, byte* src, int n, float w, int bytes)
    {
        int x = 0;
        if (Avx2.IsSupported)
        {
            var wv = Vector256.Create(w);
            if (bytes == 2)
                for (; x + 8 <= n; x += 8)
                {
                    var f = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32((ushort*)src + x));
                    Avx.Store(acc + x, Avx.Add(Avx.LoadVector256(acc + x), Avx.Multiply(f, wv)));
                }
            else
                for (; x + 8 <= n; x += 8)
                {
                    var f = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(src + x));
                    Avx.Store(acc + x, Avx.Add(Avx.LoadVector256(acc + x), Avx.Multiply(f, wv)));
                }
        }
        if (bytes == 2) for (; x < n; x++) acc[x] += ((ushort*)src)[x] * w;
        else for (; x < n; x++) acc[x] += src[x] * w;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float Sum(float* p, float* w, int k)
    {
        switch (k)
        {
            case 1: return p[0] * w[0];
            case 2: return p[0] * w[0] + p[1] * w[1];
            case 3: return p[0] * w[0] + p[1] * w[1] + p[2] * w[2];
            case 4: return p[0] * w[0] + p[1] * w[1] + p[2] * w[2] + p[3] * w[3];
            default:
                float r = 0;
                for (int i = 0; i < k; i++) r += p[i] * w[i];
                return r;
        }
    }

    private static uint To8(float v10) => v10 <= 0 ? 0u : Math.Min((uint)(v10 + 0.5f) >> 2, 255u);
}
