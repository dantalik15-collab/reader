using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Reader;

internal enum ReadingPalette { Graphite, Paper, Original }

internal static class PaletteRenderer
{
    public static unsafe Bitmap CreateBitmap(PageRaster page, ReadingPalette palette, CancellationToken token)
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
            pixels = GC.AllocateUninitializedArray<byte>(page.Pixels.Length);
            for (int y = 0; y < page.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                int start = y * page.Width * 4;
                for (int p = start; p < start + page.Width * 4; p += 4)
                {
                    int b = page.Pixels[p], g = page.Pixels[p + 1], r = page.Pixels[p + 2];
                    int luma = (29 * b + 150 * g + 77 * r) >> 8;
                    pixels[p] = (byte)Math.Clamp(blue[luma] + b - luma, 0, 255);
                    pixels[p + 1] = (byte)Math.Clamp(green[luma] + g - luma, 0, 255);
                    pixels[p + 2] = (byte)Math.Clamp(red[luma] + r - luma, 0, 255);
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
