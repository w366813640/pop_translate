using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PopTranslate.App.Services;
using PopTranslate.Core.Contracts;
using PopTranslate.Core.Models;
using Windows.System;
using WinRT.Interop;

namespace PopTranslate.App.Windows;

public sealed partial class ScreenshotOverlayBannerWindow : Window, IDisposable
{
    private readonly IWindowHelperService _windowHelperService;
    private readonly nint _hwnd;

    private bool _isVisible;
    private bool _isPointerInside;
    private bool _isPeekPointerDown;
    private ScreenRect _currentBoundsPx;
    private DateTimeOffset _lastInteractionUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public ScreenshotOverlayBannerWindow(IWindowHelperService windowHelperService)
    {
        _windowHelperService = windowHelperService ?? throw new ArgumentNullException(nameof(windowHelperService));
        InitializeComponent();

        TryApplyNativeIcon();
        _hwnd = WindowNative.GetWindowHandle(this);
        ConfigureWindowChrome();

        // WinUI Button marks PointerPressed/PointerReleased as Handled=true internally;
        // attach with handledEventsToo=true so momentary press-and-hold works reliably.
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
                HideBanner();
                CloseRequested?.Invoke(this, EventArgs.Empty);
            }
        };

        AppWindow.Hide();
    }

    public event EventHandler? PeekPressed;
    public event EventHandler? PeekReleased;
    public event EventHandler? CloseRequested;
    public event EventHandler? PointerActivity;

    public bool AllowClose { get; set; }

    public nint WindowHandle => _hwnd;

    public bool IsPointerInsideOrInteracting =>
        !_disposed &&
        (_isPointerInside ||
         _isPeekPointerDown ||
         (DateTimeOffset.UtcNow - _lastInteractionUtc).TotalMilliseconds < 450);

    public void ApplyTheme(AppThemeMode mode)
    {
        if (_disposed)
        {
            return;
        }

        AppAssetHelper.ApplyTheme(this, mode);
    }

    public void ShowLoading(string statusText, ScreenRect boundsPx)
    {
        if (_disposed)
        {
            return;
        }

        ActionToolbarPanel.Visibility = Visibility.Collapsed;
        LoadingStatusTextBlock.Text = statusText;
        LoadingProgressRing.IsActive = true;
        LoadingPanel.Visibility = Visibility.Visible;
        UpdatePeekHighlight(false);

        PresentAt(boundsPx);
    }

    public void ShowActions(ScreenRect boundsPx, bool isPeekActive)
    {
        if (_disposed)
        {
            return;
        }

        LoadingProgressRing.IsActive = false;
        LoadingPanel.Visibility = Visibility.Collapsed;
        ActionToolbarPanel.Visibility = Visibility.Visible;
        UpdatePeekHighlight(isPeekActive);

        PresentAt(boundsPx);
    }

    public void MoveTo(ScreenRect boundsPx)
    {
        if (_disposed || (!_isVisible && !AppWindow.IsVisible))
        {
            return;
        }

        PresentAt(boundsPx);
    }

    public void UpdatePeekHighlight(bool isActive)
    {
        if (_disposed || Content is not FrameworkElement root)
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

    public void HideBanner()
    {
        if (_disposed)
        {
            return;
        }

        _isPointerInside = false;
        _isPeekPointerDown = false;
        LoadingProgressRing.IsActive = false;
        LoadingPanel.Visibility = Visibility.Collapsed;
        ActionToolbarPanel.Visibility = Visibility.Collapsed;
        UpdatePeekHighlight(false);
        _currentBoundsPx = default;

        if (_isVisible || AppWindow.IsVisible)
        {
            _isVisible = false;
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
        try { Close(); } catch { }
    }

    private void PresentAt(ScreenRect boundsPx)
    {
        var safeBounds = new ScreenRect(
            boundsPx.X,
            boundsPx.Y,
            Math.Max(1, boundsPx.Width),
            Math.Max(1, boundsPx.Height));

        _windowHelperService.ConfigureNoActivateOverlayWindow(_hwnd);
        _windowHelperService.SetWindowTopMost(_hwnd, true);

        if (!_isVisible || _currentBoundsPx != safeBounds)
        {
            _windowHelperService.MoveAndResizeWindow(
                _hwnd,
                safeBounds.X,
                safeBounds.Y,
                safeBounds.Width,
                safeBounds.Height,
                activate: false);
            _currentBoundsPx = safeBounds;
        }

        _windowHelperService.ShowWindowNoActivate(_hwnd);
        _isVisible = true;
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
            // Never fail banner window creation if icon loading is unavailable.
        }
    }

    private void TouchInteraction()
    {
        _lastInteractionUtc = DateTimeOffset.UtcNow;
        PointerActivity?.Invoke(this, EventArgs.Empty);
    }

    private void BannerRootBorder_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = true;
        TouchInteraction();
    }

    private void BannerRootBorder_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = false;
        TouchInteraction();
    }

    private void BannerRootBorder_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            TouchInteraction();
            e.Handled = true;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void PeekOriginalButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        TouchInteraction();
        var props = e.GetCurrentPoint(PeekOriginalButton).Properties;
        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        _isPeekPointerDown = true;
        PeekOriginalButton.CapturePointer(e.Pointer);
        PeekPressed?.Invoke(this, EventArgs.Empty);
    }

    private void PeekOriginalButton_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        TouchInteraction();
        if (!_isPeekPointerDown)
        {
            return;
        }

        _isPeekPointerDown = false;
        PeekOriginalButton.ReleasePointerCapture(e.Pointer);
        PeekReleased?.Invoke(this, EventArgs.Empty);
    }

    private void PeekOriginalButton_PointerCanceledOrLost(object sender, PointerRoutedEventArgs e)
    {
        TouchInteraction();
        if (!_isPeekPointerDown)
        {
            return;
        }

        _isPeekPointerDown = false;
        PeekReleased?.Invoke(this, EventArgs.Empty);
    }

    private void CloseOverlayButton_Click(object sender, RoutedEventArgs e)
    {
        TouchInteraction();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
