using System.Drawing;
using System.Drawing.Imaging;

namespace CuePlayer;

/// <summary>
/// A still picture as a "ring" with one picture (number 0) that is handed out for any play position. The picture is drawn once at
/// exactly the output size (<see cref="Still.Prepared"/>: fit, black bars, EXIF orientation) and converted to UYVY (BT.709, limited).
/// The deck's own clock times it (display time = <see cref="Deck.StillMs"/>).
/// </summary>
internal sealed unsafe class StillVideo : RingVideo
{
    private readonly string _path;

    public StillVideo(string path, OutputFormat output) : base(output)
    {
        _path = path;
        Start("still picture", Load);
    }

    private void Load()
    {
        try
        {
            string? file = Still.Prepared(_path, _out.Width, _out.Height);
            if (file == null) { Error = "picture could not be read"; return; }
            using var bmp = new Bitmap(file);
            if (bmp.Width != _out.Width || bmp.Height != _out.Height) { Error = "prepared picture has the wrong size"; return; }
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                lock (_sync) { _slotFrame[0] = -1; }
                byte* dst = (byte*)_slot[0], src = (byte*)data.Scan0;
                int w = _out.Width, h = _out.Height, stride = data.Stride;
                Parallel.For(0, h, PictureScaler.Rows, row =>
                {
                    byte* p = src + (long)row * stride;   // B G R
                    byte* d = dst + (long)row * w * 2;
                    for (int x = 0; x + 1 < w; x += 2, p += 6, d += 4)
                    {
                        float b0 = p[0], g0 = p[1], r0 = p[2], b1 = p[3], g1 = p[4], r1 = p[5];
                        float r = (r0 + r1) * 0.5f, g = (g0 + g1) * 0.5f, b = (b0 + b1) * 0.5f;
                        // BT.709 limited range, 8 bit
                        d[0] = Clamp(128f - 0.1006f * r - 0.3386f * g + 0.4392f * b);
                        d[1] = Clamp(16f + 0.1826f * r0 + 0.6142f * g0 + 0.0620f * b0);
                        d[2] = Clamp(128f + 0.4392f * r - 0.3989f * g - 0.0403f * b);
                        d[3] = Clamp(16f + 0.1826f * r1 + 0.6142f * g1 + 0.0620f * b1);
                    }
                });
            }
            finally { bmp.UnlockBits(data); }
            lock (_sync) { _slotFrame[0] = 0; _next = 1; }
            RaiseFirstPicture();
        }
        catch (Exception e) { Error = "still picture failed: " + e.Message; Log.Write($"still {_path}: {e.Message}"); }
    }

    public override bool HasPictureAt(long ms) => HasPicture;

    private static byte Clamp(float v) => (byte)Math.Clamp((int)(v + 0.5f), 0, 255);
}
