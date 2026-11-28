using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Reader;

internal enum ReadingPalette { Graphite, Paper, Original }

internal readonly record struct TextAppearance(int Density, int Brightness)
{
    public const int MinimumBrightness = 80;
    public const int StandardBrightness = 100;
    public const int MaximumBrightness = 120;

    public bool AppliesTo(ReadingPalette palette) =>
        Density > 0 || (palette != ReadingPalette.Original && Brightness != StandardBrightness);
}

internal static class PaletteRenderer
{
    internal static int Luminance(byte[] pixels, int offset) =>
        (29 * pixels[offset] + 150 * pixels[offset + 1] + 77 * pixels[offset + 2]) >> 8;

    public static unsafe Bitmap CreateBitmap(PageRaster page, ReadingPalette palette, TextAppearance appearance, CancellationToken token)
    {
        byte[] pixels = page.Pixels;
        var adjustments = appearance.AppliesTo(palette) ? page.TextAdjustments : null;
        if (palette != ReadingPalette.Original || adjustments is { Length: > 0 })
        {
            // Original uses an identity mapping, with local density adjustments at the glyphs.
            (int R, int G, int B) ink = palette switch
            {
                ReadingPalette.Graphite => (211, 215, 220),
                ReadingPalette.Paper => (46, 42, 37),
                _ => (0, 0, 0)
            };
            (int R, int G, int B) paper = palette switch
            {
                ReadingPalette.Graphite => (48, 52, 58),
                ReadingPalette.Paper => (222, 214, 194),
                _ => (255, 255, 255)
            };
            Span<byte> blue = stackalloc byte[256], green = stackalloc byte[256], red = stackalloc byte[256];
            for (int i = 0; i < 256; i++)
            {
                blue[i] = (byte)(ink.B + (paper.B - ink.B) * i / 255);
                green[i] = (byte)(ink.G + (paper.G - ink.G) * i / 255);
                red[i] = (byte)(ink.R + (paper.R - ink.R) * i / 255);
            }
            Span<int> densityGain = stackalloc int[129];
            Span<int> brightnessOffset = stackalloc int[256];
            if (adjustments is { Length: > 0 })
            {
                for (int step = -64; step <= 64; step++)
                    densityGain[step + 64] = (int)Math.Round(step * appearance.Density / 100.0);

                // A higher brightness makes the ink lighter in both light and dark palettes.
                double offset = palette == ReadingPalette.Original ? 0 :
                    (appearance.Brightness - TextAppearance.StandardBrightness) * Math.Abs(ink.G - paper.G) / 100.0;
                for (int contrast = 0; contrast < brightnessOffset.Length; contrast++)
                    brightnessOffset[contrast] = (int)Math.Round(offset * contrast / 255);
            }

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
                    int brightness = 0;
                    if (adjustments is { Length: > 0 })
                    {
                        var text = adjustments[p / 4];
                        int gain = densityGain[text.DensityGain + 64];
                        tone += gain;
                        // Apply the brightness shift in proportion to the adjusted stroke.
                        int contrast = Math.Min(255, text.Contrast + Math.Abs(gain));
                        brightness = brightnessOffset[contrast];
                    }
                    pixels[p] = (byte)Math.Clamp(blue[tone] + b - luma + brightness, 0, 255);
                    pixels[p + 1] = (byte)Math.Clamp(green[tone] + g - luma + brightness, 0, 255);
                    pixels[p + 2] = (byte)Math.Clamp(red[tone] + r - luma + brightness, 0, 255);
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
