using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PopTranslate.App.Services;
using PopTranslate.Core.Contracts;
using PopTranslate.Core.Models;
using PopTranslate.Win32.Screenshot;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace PopTranslate.App.Windows;

public sealed partial class ScreenshotTranslationOverlayWindow : Window, IScreenshotOverlayHost, IDisposable
{
    private const long HoldThresholdMs = 220;

    private readonly IWindowHelperService _windowHelperService;
    private readonly PeekOriginalController _peekController = new();
    private readonly nint _hwnd;

    private CapturedScreenshot? _currentScreenshot;
    private ProcessedOverlayBackdrop? _currentBackdrop;
    private WriteableBitmap? _originalBitmap;
    private WriteableBitmap? _compositedBitmap;
    private InMemoryRandomAccessStream? _activeClipboardStream;
    private CancellationTokenSource? _copyFeedbackCts;
    private CancellationTokenSource? _pngDecodeCts;

    private bool _isOverlayVisible;
    private bool _isLoading;
    private bool _isPointerInside;
    private bool _isPeekPointerDown;
    private long _peekPressStartTick;
    private bool _isCopyingImage;
    private bool _isDraggingOverlay;
    private bool _hasDraggedOverlay;
    private ScreenPoint _dragStartCursorPx;
    private PointInt32 _dragStartWindowPosPx;
    private ScreenRect _currentWindowBoundsPx;
    private DateTimeOffset _lastPointerInteractionUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public ScreenshotTranslationOverlayWindow(IWindowHelperService windowHelperService)
    {
        _windowHelperService = windowHelperService ?? throw new ArgumentNullException(nameof(windowHelperService));
        InitializeComponent();

        TryApplyNativeIcon();
        _hwnd = WindowNative.GetWindowHandle(this);
        ConfigureWindowChrome();

        // WinUI Button marks PointerPressed/PointerReleased as Handled=true internally;
        // attach with handledEventsToo=true so both press-and-hold and click-toggle work reliably.
        PeekOriginalButton.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(PeekOriginalButton_PointerPressed),
            handledEventsToo: true);
        PeekOriginalButton.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(PeekOriginalButton_PointerReleased),
            handledEventsToo: true);
        PeekOriginalButton.AddHandler(
            UIElement.PointerCanceledEvent,
            new PointerEventHandler(PeekOriginalButton_PointerCanceledOrLost),
            handledEventsToo: true);
        PeekOriginalButton.AddHandler(
            UIElement.PointerCaptureLostEvent,
            new PointerEventHandler(PeekOriginalButton_PointerCanceledOrLost),
            handledEventsToo: true);

        AppWindow.Closing += (_, args) =>
        {
            if (!AllowClose)
            {
                args.Cancel = true;
                HideOverlay();
            }
        };

        AppWindow.Hide();
    }

    public bool AllowClose { get; set; }

    public nint WindowHandle => _hwnd;

    public bool IsOverlayVisible => !_disposed && _isOverlayVisible && AppWindow.IsVisible;

    public bool IsPointerInsideOrInteracting =>
        !_disposed &&
        (_isPointerInside ||
         _isDraggingOverlay ||
         _isCopyingImage ||
         (DateTimeOffset.UtcNow - _lastPointerInteractionUtc).TotalMilliseconds < 450);

    public static (double LeftDip, double TopDip, double WidthDip, double HeightDip) CalculateBlockDipBounds(
        ScreenRect maskPixelBounds,
        double dpiScale)
    {
        var safeScale = dpiScale > 0 && double.IsFinite(dpiScale) ? dpiScale : 1.0;
        return (
            LeftDip: maskPixelBounds.X / safeScale,
            TopDip: maskPixelBounds.Y / safeScale,
            WidthDip: Math.Max(1.0, maskPixelBounds.Width / safeScale),
            HeightDip: Math.Max(1.0, maskPixelBounds.Height / safeScale));
    }

    public static string ResolveLoadingStatusText(bool isUpdatingExisting) =>
        isUpdatingExisting ? "切换语言重译中..." : "识别翻译中...";

    public void ApplyTheme(AppThemeMode mode)
    {
        if (_disposed)
        {
            return;
        }

        AppAssetHelper.ApplyTheme(this, mode);
    }

    public void ShowLoading(CapturedScreenshot screenshot, bool isUpdatingExisting = false)
    {
        if (_disposed)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(screenshot);

        var sameScreenshot = ReferenceEquals(_currentScreenshot?.PngBytes, screenshot.PngBytes) &&
                             _originalBitmap is not null;
        _currentScreenshot = screenshot;
        _isLoading = true;
        _peekController.Reset();
        CancelCopyFeedback();

        LoadingStatusTextBlock.Text = ResolveLoadingStatusText(isUpdatingExisting);
        LoadingProgressRing.IsActive = true;

        if (!isUpdatingExisting || !sameScreenshot)
        {
            _currentBackdrop = null;
            _compositedBitmap = null;
            TranslatedBlocksCanvas.Children.Clear();
            EnsureOriginalBitmapLoaded(screenshot);
        }

        PresentOverlayWindowNoActivate(screenshot.CaptureBounds);
        UpdateVisualState();
    }

    public void ShowTranslated(CapturedScreenshot screenshot, ProcessedOverlayBackdrop backdrop)
    {
        if (_disposed)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(screenshot);
        ArgumentNullException.ThrowIfNull(backdrop);

        _currentScreenshot = screenshot;
        _currentBackdrop = backdrop;
        _isLoading = false;
        _peekController.Reset();
        LoadingProgressRing.IsActive = false;

        if (_originalBitmap is null ||
            _originalBitmap.PixelWidth != backdrop.PixelWidth ||
            _originalBitmap.PixelHeight != backdrop.PixelHeight)
        {
            EnsureOriginalBitmapLoaded(screenshot);
        }

        _compositedBitmap = CreateOpaqueWriteableBitmap(
            backdrop.CompositedBgraBytes,
            backdrop.PixelWidth,
            backdrop.PixelHeight);

        PresentOverlayWindowNoActivate(screenshot.CaptureBounds);

        var liveScale = _windowHelperService.GetDpiScaleForWindow(_hwnd);
        var dpiScale = liveScale > 0
            ? liveScale
            : (screenshot.DpiScale > 0 ? screenshot.DpiScale : 1.0);

        RebuildTranslatedBlocksCanvas(backdrop.Blocks, dpiScale);
        UpdateVisualState();
    }

    public void HideOverlay()
    {
        if (_disposed)
        {
            return;
        }

        CancelPendingPngDecode();
        CancelCopyFeedback();

        _isLoading = false;
        _isPointerInside = false;
        _isPeekPointerDown = false;
        _isDraggingOverlay = false;
        _hasDraggedOverlay = false;
        _peekController.Reset();

        LoadingProgressRing.IsActive = false;
        LoadingPillBorder.Visibility = Visibility.Collapsed;
        FloatingToolbarBorder.Opacity = 0;
        FloatingToolbarBorder.Visibility = Visibility.Collapsed;

        TranslatedBlocksCanvas.Visibility = Visibility.Collapsed;
        TranslatedBlocksCanvas.Children.Clear();
        BackdropImage.Source = null;

        _originalBitmap = null;
        _compositedBitmap = null;
        _currentScreenshot = null;
        _currentBackdrop = null;
        _currentWindowBoundsPx = default;

        if (_isOverlayVisible || AppWindow.IsVisible)
        {
            _isOverlayVisible = false;
            AppWindow.Hide();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AllowClose = true;
        CancelPendingPngDecode();
        CancelCopyFeedback();

        try { _activeClipboardStream?.Dispose(); } catch { }
        _activeClipboardStream = null;

        try { Close(); } catch { }
    }

    private void PresentOverlayWindowNoActivate(ScreenRect bounds)
    {
        var safeBounds = new ScreenRect(
            bounds.X,
            bounds.Y,
            Math.Max(1, bounds.Width),
            Math.Max(1, bounds.Height));

        _windowHelperService.ConfigureNoActivateOverlayWindow(_hwnd);
        _windowHelperService.SetWindowTopMost(_hwnd, true);

        if (!_isOverlayVisible || _currentWindowBoundsPx != safeBounds)
        {
            _windowHelperService.MoveAndResizeWindow(
                _hwnd,
                safeBounds.X,
                safeBounds.Y,
                safeBounds.Width,
                safeBounds.Height,
                activate: false);
            _currentWindowBoundsPx = safeBounds;
        }

        _windowHelperService.ShowWindowNoActivate(_hwnd);
        _isOverlayVisible = true;
    }

    private void RebuildTranslatedBlocksCanvas(
        IReadOnlyList<OverlayBlockVisualLayout> blocks,
        double dpiScale)
    {
        TranslatedBlocksCanvas.Children.Clear();

        foreach (var block in blocks)
        {
            if (string.IsNullOrWhiteSpace(block.TranslatedText))
            {
                continue;
            }

            var (leftDip, topDip, widthDip, heightDip) = CalculateBlockDipBounds(block.MaskPixelBounds, dpiScale);
            var fgColor = Color.FromArgb(255, block.ForegroundR, block.ForegroundG, block.ForegroundB);

            var textBlock = new TextBlock
            {
                Text = block.TranslatedText,
                FontSize = Math.Max(8.0, block.OptimalFontSizeDips),
                Foreground = new SolidColorBrush(fgColor),
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                OpticalMarginAlignment = OpticalMarginAlignment.TrimSideBearings,
                IsTextScaleFactorEnabled = false,
            };

            var container = new Border
            {
                Width = widthDip,
                Height = heightDip,
                Padding = new Thickness(2, 0, 2, 0),
                Background = new SolidColorBrush(Colors.Transparent),
                Child = textBlock,
            };

            if (block.IsTruncated)
            {
                ToolTipService.SetToolTip(container, block.TranslatedText);
            }

            Canvas.SetLeft(container, leftDip);
            Canvas.SetTop(container, topDip);
            TranslatedBlocksCanvas.Children.Add(container);
        }
    }

    private void UpdateVisualState()
    {
        var hasTranslated = !_isLoading && _compositedBitmap is not null && _currentBackdrop is not null;
        var showOriginal = _isLoading || !hasTranslated || _peekController.IsPeekingOriginal;

        BackdropImage.Source = showOriginal
            ? (_originalBitmap ?? _compositedBitmap)
            : _compositedBitmap;

        TranslatedBlocksCanvas.Visibility = hasTranslated && !_peekController.IsPeekingOriginal
            ? Visibility.Visible
            : Visibility.Collapsed;

        LoadingPillBorder.Visibility = _isLoading ? Visibility.Visible : Visibility.Collapsed;

        if (hasTranslated)
        {
            FloatingToolbarBorder.Visibility = Visibility.Visible;
            FloatingToolbarBorder.Opacity = _isPointerInside ? 1.0 : 0.0;
            FloatingToolbarBorder.IsHitTestVisible = _isPointerInside;
        }
        else
        {
            FloatingToolbarBorder.Opacity = 0.0;
            FloatingToolbarBorder.Visibility = Visibility.Collapsed;
            FloatingToolbarBorder.IsHitTestVisible = false;
        }

        UpdatePeekButtonHighlight(_peekController.IsPeekingOriginal);
    }

    private void UpdatePeekButtonHighlight(bool isActive)
    {
        if (Content is not FrameworkElement root)
        {
            return;
        }

        if (isActive &&
            root.Resources.TryGetValue("PopTranslateAccentSubtleBackgroundBrush", out var bgObj) &&
            bgObj is Brush accentBg)
        {
            PeekOriginalHighlightBorder.Background = accentBg;
        }
        else if (isActive &&
                 Application.Current.Resources.TryGetValue("PopTranslateAccentSubtleBackgroundBrush", out var appBgObj) &&
                 appBgObj is Brush appAccentBg)
        {
            PeekOriginalHighlightBorder.Background = appAccentBg;
        }
        else
        {
            PeekOriginalHighlightBorder.Background = new SolidColorBrush(Colors.Transparent);
        }
    }

    private void EnsureOriginalBitmapLoaded(CapturedScreenshot screenshot)
    {
        CancelPendingPngDecode();

        var width = Math.Max(1, screenshot.PixelWidth);
        var height = Math.Max(1, screenshot.PixelHeight);
        if (screenshot.RawBgraBytes is { Length: > 0 } rawBgra && rawBgra.Length >= width * height * 4)
        {
            _originalBitmap = CreateOpaqueWriteableBitmap(rawBgra, width, height);
            return;
        }

        if (screenshot.PngBytes is { Length: > 0 } pngBytes)
        {
            var cts = new CancellationTokenSource();
            _pngDecodeCts = cts;
            _ = DecodeOriginalPngAsync(pngBytes, cts);
        }
    }

    private async Task DecodeOriginalPngAsync(byte[] pngBytes, CancellationTokenSource cts)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(pngBytes.AsBuffer()).AsTask(cts.Token);
            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cts.Token);
            var pixelProvider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(cts.Token);
            var bgra = pixelProvider.DetachPixelData();
            var w = (int)Math.Max(1, decoder.PixelWidth);
            var h = (int)Math.Max(1, decoder.PixelHeight);

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed || !ReferenceEquals(_pngDecodeCts, cts) || cts.IsCancellationRequested)
                {
                    return;
                }

                _originalBitmap = CreateOpaqueWriteableBitmap(bgra, w, h);
                UpdateVisualState();
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded cleanly.
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ScreenshotOverlay", "Failed to decode PNG fallback for original overlay bitmap.", ex);
        }
    }

    private static WriteableBitmap CreateOpaqueWriteableBitmap(byte[] bgraBytes, int pixelWidth, int pixelHeight)
    {
        var byteCount = checked(pixelWidth * pixelHeight * 4);
        var bitmap = new WriteableBitmap(pixelWidth, pixelHeight);
        using (var dstStream = bitmap.PixelBuffer.AsStream())
        {
            dstStream.Seek(0, SeekOrigin.Begin);
            var buffer = new byte[byteCount];
            System.Buffer.BlockCopy(bgraBytes, 0, buffer, 0, Math.Min(bgraBytes.Length, byteCount));
            for (var i = 3; i < byteCount; i += 4)
            {
                buffer[i] = 255;
            }

            dstStream.Write(buffer, 0, byteCount);
        }

        bitmap.Invalidate();
        return bitmap;
    }

    private void ConfigureWindowChrome()
    {
        try
        {
            AppWindow.IsShownInSwitchers = false;
        }
        catch
        {
            // Ignore Shell_TrayWnd / ITaskbarList unavailability.
        }

        var presenter = OverlappedPresenter.CreateForContextMenu();
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);

        _windowHelperService.ConfigureNoActivateOverlayWindow(_hwnd);
    }

    private void TryApplyNativeIcon()
    {
        try
        {
            var iconPath = AppAssetHelper.IconPath;
            if (File.Exists(iconPath))
            {
                AppWindow.SetIcon(iconPath);
            }
        }
        catch
        {
            // Never fail overlay window creation if icon loading is unavailable.
        }
    }

    private void TouchPointerInteraction()
    {
        _lastPointerInteractionUtc = DateTimeOffset.UtcNow;
    }

    private void PeekOriginalButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        TouchPointerInteraction();
        var props = e.GetCurrentPoint(PeekOriginalButton).Properties;
        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        _isPeekPointerDown = true;
        _peekPressStartTick = Environment.TickCount64;
        PeekOriginalButton.CapturePointer(e.Pointer);
        _peekController.BeginPress();
        UpdateVisualState();
    }

    private void PeekOriginalButton_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        TouchPointerInteraction();
        if (!_isPeekPointerDown)
        {
            return;
        }

        _isPeekPointerDown = false;
        PeekOriginalButton.ReleasePointerCapture(e.Pointer);
        var wasHold = Environment.TickCount64 - _peekPressStartTick >= HoldThresholdMs;
        _peekController.EndPress(wasHold);
        UpdateVisualState();
    }

    private void PeekOriginalButton_PointerCanceledOrLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPeekPointerDown)
        {
            return;
        }

        _isPeekPointerDown = false;
        var wasHold = Environment.TickCount64 - _peekPressStartTick >= HoldThresholdMs;
        _peekController.EndPress(wasHold);
        UpdateVisualState();
    }

    private async void CopyTranslatedImageButton_Click(object sender, RoutedEventArgs e)
    {
        TouchPointerInteraction();
        if (_isCopyingImage || _disposed || _compositedBitmap is null)
        {
            return;
        }

        _isCopyingImage = true;
        var wasPeeking = _peekController.IsPeekingOriginal;
        try
        {
            if (wasPeeking)
            {
                BackdropImage.Source = _compositedBitmap;
                TranslatedBlocksCanvas.Visibility = Visibility.Visible;
                CompositeCaptureRoot.UpdateLayout();
            }

            var renderTarget = new RenderTargetBitmap();
            await renderTarget.RenderAsync(CompositeCaptureRoot);
            var pixelBuffer = await renderTarget.GetPixelsAsync();
            var pixels = pixelBuffer.ToArray();

            var width = (uint)Math.Max(1, renderTarget.PixelWidth);
            var height = (uint)Math.Max(1, renderTarget.PixelHeight);
            var dpiScale = _windowHelperService.GetDpiScaleForWindow(_hwnd);
            var dpi = 96.0 * (dpiScale > 0 ? dpiScale : 1.0);

            var pngStream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, pngStream);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                width,
                height,
                dpi,
                dpi,
                pixels);
            await encoder.FlushAsync();
            pngStream.Seek(0);

            ClipboardLoopGuard.SuppressFor(TimeSpan.FromMilliseconds(1200));

            var dataPackage = new DataPackage();
            dataPackage.SetBitmap(RandomAccessStreamReference.CreateFromStream(pngStream));
            Clipboard.SetContent(dataPackage);
            Clipboard.Flush();

            var previousStream = Interlocked.Exchange(ref _activeClipboardStream, pngStream);
            try { previousStream?.Dispose(); } catch { }

            ShowCopySuccessFeedback();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ScreenshotOverlay", "Failed to copy composited translated overlay image.", ex);
        }
        finally
        {
            if (wasPeeking && !_disposed)
            {
                UpdateVisualState();
            }

            _isCopyingImage = false;
            TouchPointerInteraction();
        }
    }

    private void ShowCopySuccessFeedback()
    {
        CancelCopyFeedback();
        var cts = new CancellationTokenSource();
        _copyFeedbackCts = cts;

        CopyImageIcon.Glyph = "\uE73E";
        CopyImageLabel.Text = "✓";
        ToolTipService.SetToolTip(CopyTranslatedImageButton, "✓ 已复制译图");

        _ = RestoreCopyButtonAfterDelayAsync(cts);
    }

    private async Task RestoreCopyButtonAfterDelayAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(1400, cts.Token);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed || !ReferenceEquals(_copyFeedbackCts, cts) || cts.IsCancellationRequested)
                {
                    return;
                }

                ResetCopyButtonVisual();
            });
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly.
        }
    }

    private void CancelCopyFeedback()
    {
        var previous = _copyFeedbackCts;
        _copyFeedbackCts = null;
        try { previous?.Cancel(); previous?.Dispose(); } catch { }
        ResetCopyButtonVisual();
    }

    private void ResetCopyButtonVisual()
    {
        CopyImageIcon.Glyph = "\uE8C8";
        CopyImageLabel.Text = "复制译图";
        ToolTipService.SetToolTip(CopyTranslatedImageButton, "复制译图");
    }

    private void CancelPendingPngDecode()
    {
        var previous = _pngDecodeCts;
        _pngDecodeCts = null;
        try { previous?.Cancel(); previous?.Dispose(); } catch { }
    }

    private void CloseOverlayButton_Click(object sender, RoutedEventArgs e)
    {
        TouchPointerInteraction();
        HideOverlay();
    }

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        TouchPointerInteraction();
        _isPointerInside = true;
        UpdateVisualState();
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        TouchPointerInteraction();
        _isPointerInside = false;
        if (!_isDraggingOverlay)
        {
            UpdateVisualState();
        }
    }

    private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        TouchPointerInteraction();
        var props = e.GetCurrentPoint(RootGrid).Properties;
        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && IsInteractiveChild(source))
        {
            return;
        }

        _isDraggingOverlay = true;
        _hasDraggedOverlay = false;
        _dragStartCursorPx = _windowHelperService.GetCursorPosition();
        _dragStartWindowPosPx = AppWindow.Position;
        RootGrid.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingOverlay)
        {
            return;
        }

        TouchPointerInteraction();
        var cursor = _windowHelperService.GetCursorPosition();
        var dx = cursor.X - _dragStartCursorPx.X;
        var dy = cursor.Y - _dragStartCursorPx.Y;

        if (!_hasDraggedOverlay && (Math.Abs(dx) >= 3 || Math.Abs(dy) >= 3))
        {
            _hasDraggedOverlay = true;
        }

        if (_hasDraggedOverlay)
        {
            var newX = _dragStartWindowPosPx.X + dx;
            var newY = _dragStartWindowPosPx.Y + dy;
            var size = AppWindow.Size;
            _windowHelperService.MoveAndResizeWindow(
                _hwnd,
                newX,
                newY,
                Math.Max(1, size.Width),
                Math.Max(1, size.Height),
                activate: false);
            _currentWindowBoundsPx = new ScreenRect(newX, newY, Math.Max(1, size.Width), Math.Max(1, size.Height));
        }

        e.Handled = true;
    }

    private void RootGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingOverlay)
        {
            return;
        }

        TouchPointerInteraction();
        _isDraggingOverlay = false;
        _hasDraggedOverlay = false;
        RootGrid.ReleasePointerCapture(e.Pointer);
        UpdateVisualState();
        e.Handled = true;
    }

    private void RootGrid_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isDraggingOverlay)
        {
            _isDraggingOverlay = false;
            _hasDraggedOverlay = false;
            UpdateVisualState();
        }
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            TouchPointerInteraction();
            e.Handled = true;
            HideOverlay();
        }
    }

    private static bool IsInteractiveChild(DependencyObject element)
    {
        var current = element;
        while (current is not null)
        {
            if (current is ButtonBase)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    public sealed class PeekOriginalController
    {
        private bool _isHolding;
        private bool _isPinnedPeek;

        public bool IsPeekingOriginal => _isHolding || _isPinnedPeek;

        public void BeginPress()
        {
            _isHolding = true;
        }

        public void EndPress(bool wasHoldGesture)
        {
            _isHolding = false;
            if (wasHoldGesture)
            {
                _isPinnedPeek = false;
            }
            else
            {
                _isPinnedPeek = !_isPinnedPeek;
            }
        }

        public void Reset()
        {
            _isHolding = false;
            _isPinnedPeek = false;
        }
    }
}
