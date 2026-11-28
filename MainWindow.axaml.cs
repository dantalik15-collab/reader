using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Controls.Primitives;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Reader;

public partial class MainWindow : Window
{
    private static readonly int[] ZoomPercentages = [0, .. Enumerable.Range(10, 51).Select(step => step * 5)];
    private static readonly FilePickerFileType PdfType = new("Документы PDF")
    {
        Patterns = ["*.pdf"], MimeTypes = ["application/pdf"], AppleUniformTypeIdentifiers = ["com.adobe.pdf"]
    };
    private static readonly string PalettePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Reader", "palette.txt");
    private readonly Dictionary<ReadingPalette, (TextAppearance Loaded, TextAppearance Current)> textAppearances = [];
    private readonly record struct RenderSize(double PixelsPerPoint, double? FitWidth, byte Background);
    private CancellationTokenSource? pendingText;
    private bool textRequested;
    private PdfDocument? document;
    private PageRaster? cachedPage;
    private (int Page, RenderSize Size) cacheKey;
    private CancellationTokenSource? pending;
    private Bitmap? displayed;
    private string? zoomSettingsFile;
    private bool zoomModified;
    private int pageIndex;
    private bool ready, opening, closed, restoringTextAppearance;
    private double FitWidth => Math.Max(100, Math.Floor(PageScroll.Bounds.Width - 66));
    private ReadingPalette SelectedPalette => (ReadingPalette)Math.Max(0, PaletteBox.SelectedIndex);

    public MainWindow()
    {
        InitializeComponent();
        PaletteBox.SelectedIndex = (int)LoadPalette();
        BrightnessSlider.Minimum = TextAppearance.MinimumBrightness;
        BrightnessSlider.Maximum = TextAppearance.MaximumBrightness;
        RestoreTextAppearance();
        ZoomBox.ItemsSource = ZoomPercentages.Select(p => p == 0 ? "По ширине" : $"{p}%").ToArray();
        ZoomBox.SelectedIndex = 0;
        ready = true;
        PageScroll.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged && ZoomBox.SelectedIndex == 0) RequestRefresh();
        };
        ScalingChanged += (_, _) => RequestRefresh();
        AddHandler(PointerWheelChangedEvent, ZoomWheel, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, Shortcuts, RoutingStrategies.Tunnel);
    }

    private static ReadingPalette LoadPalette()
    {
        try
        {
            if (File.Exists(PalettePath) && Enum.TryParse<ReadingPalette>(File.ReadAllText(PalettePath), out var value)
                && Enum.IsDefined(value)) return value;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { }
        return ReadingPalette.Graphite;
    }

    private static int LoadTextSetting(string path, int minimum, int maximum, int fallback)
    {
        try
        {
            if (File.Exists(path) && int.TryParse(File.ReadAllText(path), out int value))
                return Math.Clamp(value, minimum, maximum);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { }
        return fallback;
    }

    private static string TextSettingPath(ReadingPalette palette, string setting)
    {
        // Keep the existing filenames for Graphite so upgrades retain the user's settings.
        string prefix = palette switch
        {
            ReadingPalette.Paper => "paper-",
            ReadingPalette.Original => "original-",
            _ => ""
        };
        return Path.Combine(Path.GetDirectoryName(PalettePath)!, prefix + setting + ".txt");
    }

    private void RestoreTextAppearance()
    {
        var palette = SelectedPalette;
        BrightnessControls.IsVisible = palette != ReadingPalette.Original;
        if (!textAppearances.TryGetValue(palette, out var settings))
        {
            int density = LoadTextSetting(TextSettingPath(palette, "density"), 0, 100,
                palette == ReadingPalette.Graphite ? 60 : 0);
            int brightness = palette == ReadingPalette.Original ? TextAppearance.StandardBrightness :
                LoadTextSetting(TextSettingPath(palette, "brightness"), TextAppearance.MinimumBrightness,
                    TextAppearance.MaximumBrightness, TextAppearance.StandardBrightness);
            var loaded = new TextAppearance(density, brightness);
            textAppearances[palette] = settings = (loaded, loaded);
        }

        restoringTextAppearance = true;
        DensitySlider.Value = settings.Current.Density;
        BrightnessSlider.Value = settings.Current.Brightness;
        restoringTextAppearance = false;
        UpdateTextAppearanceLabels();
    }

    private void UpdateTextAppearanceLabels()
    {
        DensityValue.Text = $"{DensitySlider.Value:0}%";
        BrightnessValue.Text = $"{BrightnessSlider.Value:0}%";
    }

    private void TextAppearanceChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!ready || restoringTextAppearance) return;
        var palette = SelectedPalette;
        var settings = textAppearances[palette];
        textAppearances[palette] = (settings.Loaded,
            new TextAppearance((int)DensitySlider.Value, (int)BrightnessSlider.Value));
        UpdateTextAppearanceLabels();
        bool canRecolor = cachedPage?.TextAdjustments != null && cacheKey == (pageIndex, CurrentSize());
        RequestRefresh(immediate: canRecolor);
    }

    private void PaletteChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PalettePath)!);
            File.WriteAllText(PalettePath, SelectedPalette.ToString());
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { }
        RestoreTextAppearance();
        TextControls.IsVisible = document != null;
        RequestRefresh();
    }

    private async void OpenClicked(object? sender, RoutedEventArgs e) => await PickFileAsync();

    private async Task PickFileAsync()
    {
        if (opening || closed) return;
        opening = true;
        OpenButton.IsEnabled = false;
        PdfDocument? candidate = null;
        try
        {
            var selection = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Открыть PDF", AllowMultiple = false, FileTypeFilter = [PdfType]
            });
            if (selection.Count == 0 || closed) return;
            using var file = selection[0];
            var path = file.TryGetLocalPath() ?? throw new IOException("Выберите PDF на диске компьютера.");
            Status.Text = "Открываем книгу…";
            var settingsFile = BookZoom.SettingsFile(path);
            int zoomIndex = settingsFile == zoomSettingsFile ? ZoomBox.SelectedIndex :
                Array.IndexOf(ZoomPercentages, BookZoom.Read(settingsFile) ??
                    (document == null ? ZoomPercentages[ZoomBox.SelectedIndex] : 0));
            if (zoomIndex < 0) zoomIndex = 0;
            var size = SizeForZoom(zoomIndex);
            candidate = await Task.Run(() => PdfDocument.Open(path));
            if (closed) return;
            var firstPage = await Task.Run(() => candidate.Render(0, size.PixelsPerPoint, size.FitWidth, default, size.Background));
            if (closed) return;

            pending?.Cancel();
            ResetPageText();
            var previous = document;
            SaveBookZoom();
            zoomSettingsFile = null;
            ZoomBox.SelectedIndex = zoomIndex;
            zoomSettingsFile = settingsFile;
            document = candidate;
            candidate = null;
            var oldBitmap = displayed;
            PageImage.Source = null;
            displayed = null;
            oldBitmap?.Dispose();
            pageIndex = 0;
            cachedPage = firstPage;
            cacheKey = (0, size);
            PageScroll.Offset = default;
            FileLabel.Text = file.Name;
            Title = file.Name + " — Reader";
            EmptyHint.IsVisible = false;
            Navigation.IsVisible = true;
            TextControls.IsVisible = true;
            UpdateNavigation();
            RequestRefresh(immediate: true);
            if (previous != null) await Task.Run(previous.Dispose);
        }
        catch (Exception e)
        {
            if (!closed) Status.Text = "Ошибка открытия. " + e.Message;
        }
        finally
        {
            if (candidate != null) await Task.Run(candidate.Dispose);
            opening = false;
            if (!closed) OpenButton.IsEnabled = true;
        }
    }

    private RenderSize CurrentSize() => SizeForZoom(ZoomBox.SelectedIndex);

    private RenderSize SizeForZoom(int index)
    {
        double zoom = ZoomPercentages[Math.Max(0, index)] / 100.0;
        byte background = SelectedPalette == ReadingPalette.Original ? (byte)0xDE : (byte)255;
        return zoom == 0 ? new(0, Math.Round(FitWidth * RenderScaling), background) :
            new(zoom * 96 / 72 * RenderScaling, null, background);
    }

    private void UpdateImageSize(PageRaster page, bool finalSize)
    {
        if (finalSize && !page.IsResolutionLimited)
        {
            // One bitmap pixel per device pixel, including at fractional Windows DPI scales.
            PageImage.Width = page.Width / RenderScaling;
            PageImage.Height = page.Height / RenderScaling;
            RenderOptions.SetBitmapInterpolationMode(PageImage, BitmapInterpolationMode.None);
            return;
        }
        double zoom = ZoomPercentages[Math.Max(0, ZoomBox.SelectedIndex)] / 100.0;
        double width = zoom == 0 ? FitWidth : page.WidthInPoints * zoom * 96 / 72;
        PageImage.Width = Math.Round(width * RenderScaling) / RenderScaling;
        PageImage.Height = Math.Round(width * page.HeightInPoints / page.WidthInPoints * RenderScaling) / RenderScaling;
        RenderOptions.SetBitmapInterpolationMode(PageImage, BitmapInterpolationMode.MediumQuality);
    }

    private void RequestRefresh(bool immediate = false)
    {
        if (!ready || document == null || closed) return;
        pending?.Cancel();
        var job = new CancellationTokenSource();
        pending = job;
        var size = CurrentSize();
        if (cachedPage != null && cacheKey.Page == pageIndex) UpdateImageSize(cachedPage, cacheKey.Size == size);
        var appearance = new TextAppearance((int)DensitySlider.Value, (int)BrightnessSlider.Value);
        _ = RefreshAsync(document, pageIndex, size, SelectedPalette, appearance, job, immediate);
    }

    private async Task RefreshAsync(PdfDocument active, int index, RenderSize size, ReadingPalette palette,
        TextAppearance appearance, CancellationTokenSource job, bool immediate)
    {
        var token = job.Token;
        Bitmap? result = null;
        try
        {
            if (!immediate) await Task.Delay(75, token);
            Status.Text = "Отрисовка…";
            var page = cachedPage;
            if (page == null || cacheKey != (index, size))
            {
                page = await Task.Run(() => active.Render(index, size.PixelsPerPoint, size.FitWidth, token, size.Background), token);
                token.ThrowIfCancellationRequested();
                cachedPage = page;
                cacheKey = (index, size);
            }
            if (appearance.AppliesTo(palette) && page.TextAdjustments == null)
            {
                var adjustments = await Task.Run(() => active.GetTextAdjustments(index, page, token), token);
                token.ThrowIfCancellationRequested();
                cachedPage = page = page with { TextAdjustments = adjustments };
            }
            result = await Task.Run(() => PaletteRenderer.CreateBitmap(page, palette, appearance, token), token);
            token.ThrowIfCancellationRequested();
            UpdateImageSize(page, finalSize: true);
            var previous = displayed;
            PageImage.Source = displayed = result;
            result = null;
            previous?.Dispose();
            Status.Text = "";
            if (!textRequested) _ = LoadPageTextAsync(active, index);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (!token.IsCancellationRequested) Status.Text = "Ошибка отрисовки. " + e.Message;
        }
        finally
        {
            result?.Dispose();
            if (pending == job) pending = null;
            job.Dispose();
        }
    }

    private void ResetPageText()
    {
        pendingText?.Cancel();
        pendingText = null;
        textRequested = false;
        PageSelection.SetText(null);
    }

    private async Task LoadPageTextAsync(PdfDocument active, int index)
    {
        textRequested = true;
        using var job = new CancellationTokenSource();
        pendingText = job;
        try
        {
            var text = await Task.Run(() => active.ReadPageText(index, job.Token), job.Token);
            if (!job.IsCancellationRequested) PageSelection.SetText(text);
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
        }
        finally
        {
            if (pendingText == job) pendingText = null;
        }
    }

    private void UpdateNavigation()
    {
        PageNumber.Text = (pageIndex + 1).ToString();
        PageTotal.Text = "из " + document!.PageCount;
        PreviousButton.IsEnabled = pageIndex > 0;
        NextButton.IsEnabled = pageIndex + 1 < document.PageCount;
    }

    private void Navigate(int index)
    {
        if (document == null || index < 0 || index >= document.PageCount || index == pageIndex) return;
        pageIndex = index;
        ResetPageText();
        PageScroll.Offset = default;
        UpdateNavigation();
        RequestRefresh();
    }

    private void PreviousClicked(object? sender, RoutedEventArgs e) => Navigate(pageIndex - 1);
    private void NextClicked(object? sender, RoutedEventArgs e) => Navigate(pageIndex + 1);
    private void PageNumberKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || document == null) return;
        if (int.TryParse(PageNumber.Text, out int page)) Navigate(Math.Clamp(page, 1, document.PageCount) - 1);
        UpdateNavigation();
        e.Handled = true;
    }

    private void ZoomChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (zoomSettingsFile == null || ZoomBox.SelectedIndex < 0) return;
        zoomModified = true;
        RequestRefresh();
    }

    private void SaveBookZoom()
    {
        if (zoomModified && zoomSettingsFile != null)
            BookZoom.Write(zoomSettingsFile, ZoomPercentages[ZoomBox.SelectedIndex]);
        zoomModified = false;
    }

    private void ZoomWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || cachedPage == null || e.Delta.Y == 0) return;
        e.Handled = true;
        int direction = Math.Sign(e.Delta.Y);
        int index = ZoomBox.SelectedIndex + direction;
        if (ZoomBox.SelectedIndex == 0)
        {
            double percent = FitWidth * 75 / cachedPage.WidthInPoints;
            index = direction > 0 ? Array.FindIndex(ZoomPercentages, z => z > percent + .001)
                                  : Array.FindLastIndex(ZoomPercentages, z => z > 0 && z < percent - .001);
        }
        if (index < 1 || index >= ZoomPercentages.Length) return;
        var point = e.GetPosition(PageImage);
        var cursor = e.GetPosition(PageScroll);
        double x = point.X / PageImage.Width, y = point.Y / PageImage.Height;
        ZoomBox.SelectedIndex = index;
        if (x < 0 || y < 0 || x > 1 || y > 1) return;
        Dispatcher.UIThread.Post(() =>
        {
            var target = PageImage.TranslatePoint(new Point(x * PageImage.Width, y * PageImage.Height), PageScroll);
            if (target is Point p) PageScroll.Offset += p - cursor;
        }, DispatcherPriority.Loaded);
    }

    private async void Shortcuts(object? sender, KeyEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Meta)) return;
        if (e.Key == Key.O)
        {
            e.Handled = true;
            await PickFileAsync();
        }
        else if (e.Key == Key.C && FocusManager?.GetFocusedElement() is not TextBox && PageSelection.HasSelection)
        {
            e.Handled = true;
            await PageSelection.CopyAsync();
        }
    }

    private static void SaveTextSetting(string path, int value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value.ToString());
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { }
    }

    protected override void OnClosed(EventArgs e)
    {
        SaveBookZoom();
        foreach (var (palette, (loaded, current)) in textAppearances)
        {
            if (loaded.Density != current.Density)
                SaveTextSetting(TextSettingPath(palette, "density"), current.Density);
            if (loaded.Brightness != current.Brightness)
                SaveTextSetting(TextSettingPath(palette, "brightness"), current.Brightness);
        }
        closed = true;
        pending?.Cancel();
        ResetPageText();
        document?.Dispose();
        displayed?.Dispose();
        base.OnClosed(e);
    }
}
