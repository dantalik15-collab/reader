using System.Runtime.InteropServices;

namespace Reader;

internal readonly record struct TextPixelAdjustment(sbyte DensityGain, byte Contrast);

internal sealed partial class PdfDocument
{
    public TextPixelAdjustment[] GetTextAdjustments(int index, PageRaster raster, CancellationToken token)
    {
        byte[] backdrop;
        lock (NativeGate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(handle == 0, this);
            var page = FPDF_LoadPage(handle, index);
            if (page == 0) throw new InvalidDataException("Не удалось загрузить страницу.");
            var hiddenText = new List<nint>();
            try
            {
                HidePaintedText(page, hiddenText, token);
                if (hiddenText.Count == 0) return [];
                backdrop = RenderPixels(page, raster.Width, raster.Height, raster.Background);
            }
            finally
            {
                foreach (var text in hiddenText) FPDFPageObj_SetIsActive(text, 1);
                FPDF_ClosePage(page);
            }
        }

        // The difference already accounts for clipping, transparency and overlapping artwork.
        // Keep the text contribution separate from the density curve so solid strokes can change brightness too.
        var adjustments = new TextPixelAdjustment[raster.Width * raster.Height];
        for (int y = 0; y < raster.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int end = (y + 1) * raster.Width;
            for (int i = y * raster.Width; i < end; i++)
            {
                int offset = i * 4;
                int blueDifference = raster.Pixels[offset] - backdrop[offset];
                int greenDifference = raster.Pixels[offset + 1] - backdrop[offset + 1];
                int redDifference = raster.Pixels[offset + 2] - backdrop[offset + 2];
                if ((blueDifference | greenDifference | redDifference) == 0) continue;

                int original = PaletteRenderer.Luminance(raster.Pixels, offset);
                int background = PaletteRenderer.Luminance(backdrop, offset);
                int difference = Math.Abs(background - original);
                int gain = 0;
                if (difference > 0)
                {
                    int span = background > original ? background : 255 - background;
                    double coverage = (double)difference / span;
                    // A smooth curve that peaks at half coverage and tapers at paper and solid ink.
                    double middle = coverage * (1 - coverage);
                    gain = (int)Math.Round(4 * span * middle * middle);
                }

                // Colored glyphs can have the same luminance as their backdrop.
                int colorContrast = Math.Max(Math.Abs(redDifference),
                    Math.Max(Math.Abs(greenDifference), Math.Abs(blueDifference))) / 2;
                int contrast = Math.Max(difference, colorContrast);
                adjustments[i] = new((sbyte)(background > original ? -gain : gain), (byte)contrast);
            }
        }
        return adjustments;
    }

    private static void HidePaintedText(nint page, List<nint> hiddenText, CancellationToken token)
    {
        var forms = new Stack<nint>();
        var visited = new HashSet<nint>();
        nint form = 0;
        do
        {
            int count = form == 0 ? FPDFPage_CountObjects(page) : FPDFFormObj_CountObjects(form);
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                nint obj = form == 0 ? FPDFPage_GetObject(page, i) : FPDFFormObj_GetObject(form, i);
                switch (FPDFPageObj_GetType(obj))
                {
                    case 1: // Text used as a clipping path must remain active in the backdrop.
                        if (FPDFTextObj_GetTextRenderMode(obj) is >= 0 and <= 2
                            && FPDFPageObj_GetIsActive(obj, out int active) != 0 && active != 0
                            && FPDFPageObj_SetIsActive(obj, 0) != 0)
                            hiddenText.Add(obj);
                        break;
                    case 5: // Form XObject, possibly reused or nested.
                        if (visited.Add(obj)) forms.Push(obj);
                        break;
                }
            }
        } while (forms.TryPop(out form));
    }

    [DllImport(Library)] private static extern int FPDFPage_CountObjects(nint page);
    [DllImport(Library)] private static extern nint FPDFPage_GetObject(nint page, int index);
    [DllImport(Library)] private static extern int FPDFPageObj_GetType(nint obj);
    [DllImport(Library)] private static extern int FPDFTextObj_GetTextRenderMode(nint obj);
    [DllImport(Library)] private static extern int FPDFPageObj_GetIsActive(nint obj, out int active);
    [DllImport(Library)] private static extern int FPDFPageObj_SetIsActive(nint obj, int active);
    [DllImport(Library)] private static extern int FPDFFormObj_CountObjects(nint form);
    [DllImport(Library)] private static extern nint FPDFFormObj_GetObject(nint form, int index);
}
