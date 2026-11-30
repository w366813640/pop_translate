using PopTranslate.Core.Models;

namespace PopTranslate.App.Services;

public interface ITranslationPopupHost
{
    event EventHandler<string?>? SettingsRequested;

    event EventHandler? ScreenshotRequested;

    event EventHandler<ScreenPoint>? FixedPositionMoved;

    event EventHandler<double>? PopupWidthChanged;

    event EventHandler? PopupShown;

    event EventHandler? PopupHidden;

    bool AllowClose { get; set; }

    nint WindowHandle { get; }

    bool IsPopupVisible { get; }

    Func<bool>? IsCompanionOverlayInteractiveOrFocused { get; set; }

    Func<nint, bool>? IsCompanionWindowHandle { get; set; }

    void PreWarm(AppSettings settings);

    void ApplySettings(AppSettings settings, bool applySessionDefaults = false);

    void ShowPopup(ScreenPoint? anchorPoint, bool focusSourceInput, bool centerOnScreen = false);

    void ShowPopupAvoidingBounds(ScreenRect avoidBounds, bool focusSourceInput = false);

    void HidePopup(bool cancelTranslations = true);

    void Close();
}
