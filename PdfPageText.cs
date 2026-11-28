using System.Runtime.InteropServices;
using System.Text;
using Avalonia;

namespace Reader;

internal readonly record struct PdfGlyph(Rune Character, Rect Bounds, Vector Advance);

internal sealed class PdfPageText(PdfGlyph[] glyphs)
{
    private const double HitTolerance = 6;

    public bool HasText => glyphs.Any(glyph => glyph.Bounds.Width > 0);

    public int FindCaret(Point position, Size size, bool requireNearby)
    {
        if (size.Width <= 0 || size.Height <= 0) return -1;
        var point = new Point(position.X / size.Width, position.Y / size.Height);
        double bestDistance = double.PositiveInfinity;
        int caret = -1;

        for (int i = 0; i < glyphs.Length; i++)
        {
            var glyph = glyphs[i];
            var rect = glyph.Bounds;
            if (rect.Width <= 0) continue;
            double dx = Math.Max(0, Math.Max(rect.Left - point.X, point.X - rect.Right)) * size.Width;
            double dy = Math.Max(0, Math.Max(rect.Top - point.Y, point.Y - rect.Bottom)) * size.Height;
            if (requireNearby && (dx > HitTolerance || dy > HitTolerance)) continue;

            // Favor the nearest line before looking along it for the nearest character.
            bool horizontal = Math.Abs(glyph.Advance.X * size.Width) >= Math.Abs(glyph.Advance.Y * size.Height);
            double across = horizontal ? dy : dx;
            double along = horizontal ? dx : dy;
            double distance = across * across * 16 + along * along;
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            var offset = point - rect.Center;
            var direction = horizontal ? glyph.Advance.X : glyph.Advance.Y;
            double offsetAlongLine = horizontal ? offset.X : offset.Y;
            caret = offsetAlongLine * direction > 0 ? i + 1 : i;
        }
        return caret;
    }

    public string GetText(int start, int end)
    {
        var text = new StringBuilder(end - start);
        foreach (var glyph in glyphs.AsSpan(start, end - start))
        {
            if (glyph.Character.Value != 0) text.Append(glyph.Character.ToString());
        }
        return text.ToString();
    }

    public ReadOnlySpan<PdfGlyph> GetGlyphs(int start, int end) => glyphs.AsSpan(start, end - start);
}

internal sealed partial class PdfDocument
{
    public PdfPageText? ReadPageText(int index, CancellationToken token)
    {
        lock (NativeGate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(handle == 0, this);
            var page = FPDF_LoadPage(handle, index);
            if (page == 0) return null;
            try
            {
                if (!TryGetPageTransform(page, out var transform)) return null;
                var textPage = FPDFText_LoadPage(page);
                if (textPage == 0) return null;
                try { return ReadGlyphs(textPage, transform, token); }
                finally { FPDFText_ClosePage(textPage); }
            }
            finally { FPDF_ClosePage(page); }
        }
    }

    private static PdfPageText? ReadGlyphs(nint textPage, Matrix transform, CancellationToken token)
    {
        int count = FPDFText_CountChars(textPage);
        if (count <= 0) return null;
        var glyphs = new PdfGlyph[count];
        var pageBounds = new Rect(0, 0, 1, 1);
        var origin = transform.Transform(default);

        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!Rune.TryCreate((int)FPDFText_GetUnicode(textPage, i), out var character)) continue;
            if (character.Value is '\r' or '\n' or '\t')
            {
                glyphs[i] = new(character, default, default);
                continue;
            }

            if (Rune.IsControl(character)) continue;
            if (FPDFText_GetLooseCharBox(textPage, i, out var box) == 0)
            {
                if (Rune.IsWhiteSpace(character)) glyphs[i] = new(character, default, default);
                continue;
            }

            var a = transform.Transform(new Point(box.Left, box.Top));
            var b = transform.Transform(new Point(box.Right, box.Bottom));
            if (!double.IsFinite(a.X) || !double.IsFinite(a.Y) ||
                !double.IsFinite(b.X) || !double.IsFinite(b.Y)) continue;
            var bounds = new Rect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
                Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y)).Intersect(pageBounds);
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                if (Rune.IsWhiteSpace(character)) glyphs[i] = new(character, default, default);
                continue;
            }
            var advance = FPDFText_GetMatrix(textPage, i, out var matrix) != 0
                ? transform.Transform(new Point(matrix.A, matrix.B)) - origin
                : new Vector(1, 0);
            glyphs[i] = new(character, bounds, advance);
        }
        return new PdfPageText(glyphs);
    }

    private static bool TryGetPageTransform(nint page, out Matrix transform)
    {
        // PDFium provides the page orientation and crop offset. Using its unit viewport
        // keeps the selection geometry independent of zoom and device scale.
        transform = default;
        if (FPDF_DeviceToPage(page, 0, 0, 1, 1, 0, 0, 0, out double x0, out double y0) == 0 ||
            FPDF_DeviceToPage(page, 0, 0, 1, 1, 0, 1, 0, out double x1, out double y1) == 0 ||
            FPDF_DeviceToPage(page, 0, 0, 1, 1, 0, 0, 1, out double x2, out double y2) == 0)
            return false;
        return new Matrix(x1 - x0, y1 - y0, x2 - x0, y2 - y0, x0, y0).TryInvert(out transform);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCharBox { public float Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeTextMatrix { public float A, B, C, D, E, F; }

    [DllImport(Library)] private static extern nint FPDFText_LoadPage(nint page);
    [DllImport(Library)] private static extern void FPDFText_ClosePage(nint textPage);
    [DllImport(Library)] private static extern int FPDFText_CountChars(nint textPage);
    [DllImport(Library)] private static extern uint FPDFText_GetUnicode(nint textPage, int index);
    [DllImport(Library)] private static extern int FPDFText_GetLooseCharBox(nint textPage, int index, out NativeCharBox box);
    [DllImport(Library)] private static extern int FPDFText_GetMatrix(nint textPage, int index, out NativeTextMatrix matrix);
    [DllImport(Library)] private static extern int FPDF_DeviceToPage(nint page, int startX, int startY, int width, int height,
        int rotation, int deviceX, int deviceY, out double pageX, out double pageY);
}
