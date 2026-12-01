using PopTranslate.Core.Models;
using PopTranslate.Win32.Screenshot;

namespace PopTranslate.App.Services;

public interface IScreenshotOverlayHost
{
    event EventHandler? OverlayDismissed;

    nint WindowHandle { get; }

    bool IsOverlayVisible { get; }

    bool IsPointerInsideOrInteracting { get; }

    void ApplyTheme(AppThemeMode mode);

    void ShowLoading(CapturedScreenshot screenshot, bool isUpdatingExisting = false);

    void ShowTranslated(CapturedScreenshot screenshot, ProcessedOverlayBackdrop backdrop);

    void HideOverlay();
}
