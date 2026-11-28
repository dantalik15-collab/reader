using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Reader;

public sealed class PageTextSelection : Control
{
    private static readonly IBrush HighlightBrush = new SolidColorBrush(Color.FromArgb(112, 85, 157, 230));
    private readonly Cursor textCursor = new(StandardCursorType.Ibeam);
    private readonly MenuItem copyItem;
    private PdfPageText? pageText;
    private IPointer? selectingPointer;
    private StreamGeometry? highlight;
    private int anchor = -1;
    private int caret = -1;

    public PageTextSelection()
    {
        copyItem = new MenuItem { Header = "Копировать текст", InputGesture = new(Key.C, KeyModifiers.Control), IsEnabled = false };
        copyItem.Click += async (_, _) => await CopyAsync();
        ContextMenu = new ContextMenu { Items = { copyItem } };
        ContextMenu.Opening += (_, e) => e.Cancel = !copyItem.IsEnabled;
    }

    internal void SetText(PdfPageText? text)
    {
        selectingPointer?.Capture(null);
        pageText = text is { HasText: true } ? text : null;
        Cursor = pageText == null ? null : textCursor;
        anchor = caret = -1;
        UpdateHighlight();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (pageText == null || e.Pointer.Type == PointerType.Touch ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        Focus();
        anchor = caret = pageText.FindCaret(e.GetPosition(this), Bounds.Size, requireNearby: true);
        UpdateHighlight();
        if (anchor < 0) return;

        selectingPointer = e.Pointer;
        selectingPointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer == selectingPointer) DragTo(e.GetPosition(this));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer != selectingPointer) return;
        DragTo(e.GetPosition(this));
        e.Pointer.Capture(null);
        selectingPointer = null;
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer == selectingPointer) selectingPointer = null;
    }

    internal bool HasSelection => copyItem.IsEnabled;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (highlight == null) return;

        using (context.PushTransform(Matrix.CreateScale(Bounds.Width, Bounds.Height)))
            context.DrawGeometry(HighlightBrush, null, highlight);
    }

    private void DragTo(Point position)
    {
        int next = pageText!.FindCaret(position, Bounds.Size, requireNearby: false);
        if (next < 0 || next == caret) return;
        caret = next;
        UpdateHighlight();
    }

    private void UpdateHighlight()
    {
        highlight = null;
        copyItem.IsEnabled = pageText != null && anchor >= 0 && caret >= 0 && anchor != caret;
        if (copyItem.IsEnabled)
        {
            highlight = new StreamGeometry();
            using var geometry = highlight.Open();
            geometry.SetFillRule(FillRule.NonZero);
            foreach (var glyph in pageText!.GetGlyphs(Math.Min(anchor, caret), Math.Max(anchor, caret)))
            {
                var rect = glyph.Bounds;
                if (rect.Width <= 0) continue;
                geometry.BeginFigure(rect.TopLeft, true);
                geometry.LineTo(rect.TopRight);
                geometry.LineTo(rect.BottomRight);
                geometry.LineTo(rect.BottomLeft);
                geometry.EndFigure(true);
            }
        }
        InvalidateVisual();
    }

    internal async Task CopyAsync()
    {
        if (!copyItem.IsEnabled || pageText == null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        string text = pageText.GetText(Math.Min(anchor, caret), Math.Max(anchor, caret));
        if (text.Length == 0) return;
        try { await clipboard.SetTextAsync(text); }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
    }
}
