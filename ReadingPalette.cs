using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Reader;

internal enum ReadingPalette { Graphite, Paper, Original }

internal static class PaletteRenderer
{
    internal static int Luminance(byte[] pixels, int offset) =>
        (29 * pixels[offset] + 150 * pixels[offset + 1] + 77 * pixels[offset + 2]) >> 8;

    public static unsafe Bitmap CreateBitmap(PageRaster page, ReadingPalette palette, int density, CancellationToken token)
    {
        byte[] pixels = page.Pixels;
        if (palette != ReadingPalette.Original)
        {
            // Each neutral level maps smoothly from ink to paper, preserving antialiasing.
            (int R, int G, int B) ink = palette == ReadingPalette.Graphite ? (211, 215, 220) : (46, 42, 37);
            (int R, int G, int B) paper = palette == ReadingPalette.Graphite ? (48, 52, 58) : (222, 214, 194);
            Span<byte> blue = stackalloc byte[256], green = stackalloc byte[256], red = stackalloc byte[256];
            for (int i = 0; i < 256; i++)
            {
                blue[i] = (byte)(ink.B + (paper.B - ink.B) * i / 255);
                green[i] = (byte)(ink.G + (paper.G - ink.G) * i / 255);
                red[i] = (byte)(ink.R + (paper.R - ink.R) * i / 255);
            }
            var adjustments = palette == ReadingPalette.Graphite && density > 0 ? page.TextAdjustments : null;
            Span<int> gain = stackalloc int[129];
            if (adjustments is { Length: > 0 })
                for (int step = -64; step <= 64; step++)
                    gain[step + 64] = (int)Math.Round(step * density / 100.0);

            pixels = GC.AllocateUninitializedArray<byte>(page.Pixels.Length);
            for (int y = 0; y < page.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                int start = y * page.Width * 4;
                for (int p = start; p < start + page.Width * 4; p += 4)
                {
                    int b = page.Pixels[p], g = page.Pixels[p + 1], r = page.Pixels[p + 2];
                    int luma = Luminance(page.Pixels, p);
                    int tone = luma;
                    if (adjustments is { Length: > 0 })
                        tone += gain[adjustments[p / 4] + 64];
                    pixels[p] = (byte)Math.Clamp(blue[tone] + b - luma, 0, 255);
                    pixels[p + 1] = (byte)Math.Clamp(green[tone] + g - luma, 0, 255);
                    pixels[p + 2] = (byte)Math.Clamp(red[tone] + r - luma, 0, 255);
                    pixels[p + 3] = 255;
                }
            }
        }
        token.ThrowIfCancellationRequested();
        fixed (byte* ptr = pixels)
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, (nint)ptr,
                new PixelSize(page.Width, page.Height), new Vector(96, 96), page.Width * 4);
    }
}
