using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace Reader;

internal sealed record PageRaster(byte[] Pixels, int Width, int Height, double WidthInPoints, double HeightInPoints,
    bool IsResolutionLimited, byte Background, TextPixelAdjustment[]? TextAdjustments = null);

internal sealed partial class PdfDocument : IDisposable
{
    private const string Library = "pdfium";
    // PDFium requires all calls, including closing documents, to be serialized.
    private static readonly object NativeGate = new();
    private static bool initialized;
    private MemoryMappedFile? mapping;
    private MemoryMappedViewAccessor? view;
    private nint handle;
    public int PageCount { get; private set; }

    private PdfDocument() { }

    public static PdfDocument Open(string path)
    {
        lock (NativeGate)
        {
            if (!initialized)
            {
                FPDF_InitLibrary();
                initialized = true;
            }
            var document = new PdfDocument();
            try
            {
                // The OS pages the file in on demand. Keep the view alive until FPDF_CloseDocument.
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                long length = file.Length;
                if (length == 0)
                    throw new InvalidDataException("Файл пуст.");
                document.mapping = MemoryMappedFile.CreateFromFile(file, null, 0,
                    MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
                document.view = document.mapping.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
                document.handle = FPDF_LoadMemDocument64(document.view.SafeMemoryMappedViewHandle.DangerousGetHandle(),
                    checked((nuint)length), 0);
                if (document.handle == 0)
                    throw new InvalidDataException(FPDF_GetLastError().Value switch
                    {
                        4 => "Для этой книги требуется пароль.",
                        5 => "Этот способ защиты PDF не поддерживается.",
                        _ => "Не удалось прочитать PDF. Проверьте файл."
                    });
                document.PageCount = FPDF_GetPageCount(document.handle);
                if (document.PageCount <= 0)
                    throw new InvalidDataException("В документе нет страниц.");
                return document;
            }
            catch
            {
                document.Dispose();
                throw;
            }
        }
    }

    public PageRaster Render(int index, double pixelsPerPoint, double? fitWidth, CancellationToken token, byte background = 255)
    {
        lock (NativeGate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(handle == 0, this);
            var page = FPDF_LoadPage(handle, index);
            if (page == 0)
                throw new InvalidDataException("Не удалось загрузить страницу.");
            try
            {
                double w = FPDF_GetPageWidthF(page), h = FPDF_GetPageHeightF(page);
                if (!double.IsFinite(w) || !double.IsFinite(h) || Math.Min(w, h) <= 0)
                    throw new InvalidDataException("У страницы некорректные размеры.");
                double requested = fitWidth is double target ? target / w : pixelsPerPoint;
                // Preserve zoom in the layout if an unusually large raster hits the memory limit.
                double scale = Math.Min(requested, Math.Min(Math.Sqrt(8_000_000 / (w * h)), 8192 / Math.Max(w, h)));
                int width = Math.Max(1, (int)Math.Round(w * scale));
                int height = Math.Max(1, (int)Math.Round(h * scale));
                bool limited = scale < requested || (long)width * height > 8_000_000;
                height = Math.Min(height, 8_000_000 / width);
                var pixels = RenderPixels(page, width, height, background);
                token.ThrowIfCancellationRequested();
                return new PageRaster(pixels, width, height, w, h, limited, background);
            }
            finally { FPDF_ClosePage(page); }
        }
    }

    private static unsafe byte[] RenderPixels(nint page, int width, int height, byte background)
    {
        var pixels = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        Array.Fill(pixels, background);
        fixed (byte* buffer = pixels)
        {
            var bitmap = FPDFBitmap_CreateEx(width, height, 3 /* BGRx */, (nint)buffer, width * 4);
            if (bitmap == 0)
                throw new InvalidDataException("Не удалось подготовить изображение страницы.");
            try { FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, 1 /* annotations */); }
            finally { FPDFBitmap_Destroy(bitmap); }
        }
        return pixels;
    }

    public void Dispose()
    {
        lock (NativeGate)
        {
            if (handle != 0) FPDF_CloseDocument(handle);
            handle = 0;
            view?.Dispose();
            mapping?.Dispose();
        }
    }

    [DllImport(Library)] private static extern void FPDF_InitLibrary();
    [DllImport(Library)] private static extern nint FPDF_LoadMemDocument64(nint data, nuint length, nint password);
    [DllImport(Library)] private static extern CULong FPDF_GetLastError();
    [DllImport(Library)] private static extern int FPDF_GetPageCount(nint document);
    [DllImport(Library)] private static extern nint FPDF_LoadPage(nint document, int index);
    [DllImport(Library)] private static extern float FPDF_GetPageWidthF(nint page);
    [DllImport(Library)] private static extern float FPDF_GetPageHeightF(nint page);
    [DllImport(Library)] private static extern nint FPDFBitmap_CreateEx(int w, int h, int format, nint data, int stride);
    [DllImport(Library)] private static extern void FPDF_RenderPageBitmap(nint bitmap, nint page, int x, int y,
        int width, int height, int rotation, int flags);
    [DllImport(Library)] private static extern void FPDFBitmap_Destroy(nint bitmap);
    [DllImport(Library)] private static extern void FPDF_ClosePage(nint page);
    [DllImport(Library)] private static extern void FPDF_CloseDocument(nint document);
}
