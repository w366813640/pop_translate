using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PopTranslate.App.Services;
using PopTranslate.App.ViewModels;
using PopTranslate.App.Windows;
using PopTranslate.Core.Configuration;
using PopTranslate.Core.Contracts;
using PopTranslate.Core.DependencyInjection;
using PopTranslate.Core.Models;
using PopTranslate.Win32.DependencyInjection;
using PopTranslate.Win32.Screenshot;
using PopTranslate.Win32.Windowing;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace PopTranslate.Tests.Integration;

public sealed class ScreenshotInPlaceOverlayIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsPath;

    public ScreenshotInPlaceOverlayIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PopTranslate_InPlaceOverlay_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _settingsPath = Path.Combine(_tempDir, "settings.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup races.
        }
    }

    [Fact]
    public async Task TriggerScreenshotTranslationAsync_HappyPath_ShowsLoadingOpensPopupAvoidingBoundsAndRendersTranslatedBackdrop()
    {
        using var harness = await CreateHarnessAsync();
        var screenshot = await CreateSolidBgraScreenshotAsync(
            width: 360,
            height: 180,
            bgR: 250,
            bgG: 250,
            bgB: 252,
            captureBounds: new ScreenRect(220, 160, 360, 180));

        var ocrGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ocrStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.WindowsOcrProvider.Handler = async (_, _, ct) =>
        {
            ocrStarted.TrySetResult();
            await ocrGate.Task.WaitAsync(ct);
            return new OcrResult(
                IsSuccess: true,
                Text: "Hello overlay world\nConfirm action",
                DetectedLanguage: LanguageCode.English,
                ProviderKind: OcrProviderKind.WindowsNative,
                ErrorMessage: null,
                Elapsed: TimeSpan.FromMilliseconds(12),
                Regions:
                [
                    new OcrTextRegion("Hello overlay world", new ScreenRect(24, 24, 260, 32)),
                    new OcrTextRegion("Confirm action", new ScreenRect(24, 110, 180, 30)),
                ]);
        };

        harness.TranslationProvider.Handler = (req, _, _) =>
        {
            if (req.Text.Contains("[[#0]]", StringComparison.Ordinal))
            {
                return Task.FromResult(new TranslationResult(
                    ProviderInstanceId: "test-llm",
                    ProviderDisplayName: "Test LLM",
                    ProviderKind: ProviderKind.OpenAiCompatible,
                    TranslatedText: "[[#0]]\n你好贴图世界\n[[#1]]\n确认操作",
                    DetectedSourceLanguage: LanguageCode.English,
                    TargetLanguage: req.TargetLanguage,
                    IsSuccess: true,
                    ErrorMessage: null,
                    Elapsed: TimeSpan.FromMilliseconds(10)));
            }

            return Task.FromResult(new TranslationResult(
                ProviderInstanceId: "test-llm",
                ProviderDisplayName: "Test LLM",
                ProviderKind: ProviderKind.OpenAiCompatible,
                TranslatedText: "你好贴图世界\n确认操作",
                DetectedSourceLanguage: LanguageCode.English,
                TargetLanguage: req.TargetLanguage,
                IsSuccess: true,
                ErrorMessage: null,
                Elapsed: TimeSpan.FromMilliseconds(10)));
        };

        harness.CaptureService.NextScreenshot = screenshot;

        // Trigger Alt+W via global hotkey pipeline
        var triggerTask = harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);

        // Before OCR finishes, loading overlay and non-overlapping popup must ALREADY be shown!
        await ocrStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(harness.OverlayHost.IsOverlayVisible);
        var loadingCall = Assert.Single(harness.OverlayHost.ShowLoadingCalls);
        Assert.False(loadingCall.IsUpdatingExisting);
        Assert.Equal(screenshot.CaptureBounds, loadingCall.Screenshot.CaptureBounds);

        var avoidCall = Assert.Single(harness.PopupHost.ShowAvoidingBoundsCalls);
        Assert.Equal(screenshot.CaptureBounds, avoidCall.AvoidBounds);
        Assert.False(avoidCall.FocusSourceInput);
        Assert.Empty(harness.PopupHost.ShowPopupCalls);

        // Verify companion popup hooks and hover-monitor ignore registration are wired
        Assert.NotNull(harness.PopupHost.IsCompanionWindowHandle);
        Assert.True(harness.PopupHost.IsCompanionWindowHandle!(harness.OverlayHost.WindowHandle));
        Assert.False(harness.PopupHost.IsCompanionWindowHandle!(0x9999));

        Assert.NotNull(harness.PopupHost.IsCompanionOverlayInteractiveOrFocused);
        harness.OverlayHost.IsPointerInsideOrInteracting = true;
        Assert.True(harness.PopupHost.IsCompanionOverlayInteractiveOrFocused!());
        harness.OverlayHost.IsPointerInsideOrInteracting = false;
        Assert.False(harness.PopupHost.IsCompanionOverlayInteractiveOrFocused!());

        Assert.Contains(harness.OverlayHost.WindowHandle, harness.HoverMonitor.IgnoredWindows);

        // Release OCR and await full pipeline completion
        ocrGate.TrySetResult();
        await triggerTask.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.OverlayHost.WaitForTranslatedCountAsync(expectedCount: 1, TimeSpan.FromSeconds(5));

        var translatedCall = Assert.Single(harness.OverlayHost.ShowTranslatedCalls);
        Assert.Equal(360, translatedCall.Backdrop.PixelWidth);
        Assert.Equal(180, translatedCall.Backdrop.PixelHeight);
        Assert.Equal(2, translatedCall.Backdrop.Blocks.Count);
        Assert.Equal("你好贴图世界", translatedCall.Backdrop.Blocks[0].TranslatedText);
        Assert.Equal("确认操作", translatedCall.Backdrop.Blocks[1].TranslatedText);

        // Light background (250,250,252) -> dark WCAG ink (20,22,26)
        Assert.Equal((byte)20, translatedCall.Backdrop.Blocks[0].ForegroundR);
        Assert.Equal(
            "你好贴图世界\n确认操作",
            harness.PopupViewModel.ServiceCards.Single().TranslatedText);
    }

    [Fact]
    public async Task TriggerScreenshotTranslationAsync_EmptyFailedOcrAndRecapture_DismissesOverlayImmediately()
    {
        using var harness = await CreateHarnessAsync();
        var screenshot = await CreateSolidBgraScreenshotAsync(
            width: 240,
            height: 120,
            bgR: 32,
            bgG: 34,
            bgB: 38,
            captureBounds: new ScreenRect(100, 120, 240, 120));

        // 1. Empty OCR text -> loading overlay shown first, then immediately hidden when OCR returns empty
        harness.CaptureService.NextScreenshot = screenshot;
        harness.WindowsOcrProvider.Handler = (_, _, _) => Task.FromResult(new OcrResult(
            IsSuccess: true,
            Text: "   ",
            DetectedLanguage: null,
            ProviderKind: OcrProviderKind.WindowsNative,
            ErrorMessage: null,
            Elapsed: TimeSpan.FromMilliseconds(5)));

        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);

        Assert.Single(harness.OverlayHost.ShowLoadingCalls);
        Assert.False(harness.OverlayHost.IsOverlayVisible);
        Assert.True(harness.OverlayHost.HideCount >= 1);
        Assert.Empty(harness.OverlayHost.ShowTranslatedCalls);
        Assert.True(harness.PopupViewModel.IsStatusError);

        // 2. Failed OCR -> loading overlay shown first, then immediately hidden
        harness.WindowsOcrProvider.Handler = (_, _, _) => Task.FromResult(new OcrResult(
            IsSuccess: false,
            Text: string.Empty,
            DetectedLanguage: null,
            ProviderKind: OcrProviderKind.WindowsNative,
            ErrorMessage: "Engine unavailable",
            Elapsed: TimeSpan.FromMilliseconds(5)));

        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);

        Assert.Equal(2, harness.OverlayHost.ShowLoadingCalls.Count);
        Assert.False(harness.OverlayHost.IsOverlayVisible);
        Assert.Empty(harness.OverlayHost.ShowTranslatedCalls);
        Assert.Contains("Engine unavailable", harness.PopupViewModel.StatusBannerText, StringComparison.Ordinal);

        // 3. Existing visible overlay must be hidden BEFORE taking the next frozen monitor snapshot
        harness.OverlayHost.ShowLoading(screenshot, isUpdatingExisting: false);
        Assert.True(harness.OverlayHost.IsOverlayVisible);

        var overlayVisibleDuringSnapshot = true;
        harness.CaptureService.CaptureHandler = _ =>
        {
            overlayVisibleDuringSnapshot = harness.OverlayHost.IsOverlayVisible;
            throw new OperationCanceledException();
        };

        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);

        Assert.False(overlayVisibleDuringSnapshot);
        Assert.False(harness.OverlayHost.IsOverlayVisible);
    }

    [Fact]
    public async Task OcrLanguageSelectionChanged_RetranslatesCachedRegionsWithoutRerunningOcrAndUpdatesOverlay()
    {
        using var harness = await CreateHarnessAsync();
        var screenshot = await CreateSolidBgraScreenshotAsync(
            width: 320,
            height: 140,
            bgR: 24,
            bgG: 26,
            bgB: 32,
            captureBounds: new ScreenRect(300, 200, 320, 140));

        harness.CaptureService.NextScreenshot = screenshot;
        harness.WindowsOcrProvider.Handler = (_, _, _) => Task.FromResult(new OcrResult(
            IsSuccess: true,
            Text: "System Settings",
            DetectedLanguage: LanguageCode.English,
            ProviderKind: OcrProviderKind.WindowsNative,
            ErrorMessage: null,
            Elapsed: TimeSpan.FromMilliseconds(8),
            Regions:
            [
                new OcrTextRegion("System Settings", new ScreenRect(20, 30, 220, 34)),
            ]));

        harness.TranslationProvider.Handler = (req, _, _) =>
        {
            var translated = req.TargetLanguage == LanguageCode.Japanese
                ? "システム設定"
                : "系统设置";
            return Task.FromResult(new TranslationResult(
                ProviderInstanceId: "test-llm",
                ProviderDisplayName: "Test LLM",
                ProviderKind: ProviderKind.OpenAiCompatible,
                TranslatedText: translated,
                DetectedSourceLanguage: LanguageCode.English,
                TargetLanguage: req.TargetLanguage,
                IsSuccess: true,
                ErrorMessage: null,
                Elapsed: TimeSpan.FromMilliseconds(6)));
        };

        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);
        await harness.OverlayHost.WaitForTranslatedCountAsync(expectedCount: 1, TimeSpan.FromSeconds(3));

        Assert.Equal(1, harness.WindowsOcrProvider.CallCount);
        Assert.Equal("系统设置", harness.OverlayHost.ShowTranslatedCalls[0].Backdrop.Blocks.Single().TranslatedText);
        // Dark background (24,26,32) -> light WCAG ink (246,248,252)
        Assert.Equal((byte)246, harness.OverlayHost.ShowTranslatedCalls[0].Backdrop.Blocks.Single().ForegroundR);

        // User switches target language in companion popup to Japanese -> overlay shows updating loading state and re-translates cached regions
        harness.PopupViewModel.SelectedTargetLanguage =
            harness.PopupViewModel.TargetLanguageOptions.First(x => x.Code == LanguageCode.Japanese);

        await harness.OverlayHost.WaitForTranslatedCountAsync(expectedCount: 2, TimeSpan.FromSeconds(3));

        // OCR must NOT be re-invoked!
        Assert.Equal(1, harness.WindowsOcrProvider.CallCount);
        Assert.Equal(2, harness.OverlayHost.ShowLoadingCalls.Count);
        Assert.True(harness.OverlayHost.ShowLoadingCalls[1].IsUpdatingExisting);
        Assert.Equal("システム設定", harness.OverlayHost.ShowTranslatedCalls[1].Backdrop.Blocks.Single().TranslatedText);
    }

    [Fact]
    public async Task SessionExitPaths_PopupHiddenOcrContextClearedAndSettingsDisabled_DismissOverlayCancelInFlightAndSyncTheme()
    {
        using var harness = await CreateHarnessAsync();
        var screenshot = await CreateSolidBgraScreenshotAsync(
            width: 300,
            height: 150,
            bgR: 245,
            bgG: 245,
            bgB: 248,
            captureBounds: new ScreenRect(180, 140, 300, 150));

        harness.CaptureService.NextScreenshot = screenshot;
        harness.WindowsOcrProvider.Handler = (_, _, _) => Task.FromResult(new OcrResult(
            IsSuccess: true,
            Text: "Cancelable header\nCancelable body",
            DetectedLanguage: LanguageCode.English,
            ProviderKind: OcrProviderKind.WindowsNative,
            ErrorMessage: null,
            Elapsed: TimeSpan.FromMilliseconds(5),
            Regions:
            [
                new OcrTextRegion("Cancelable header", new ScreenRect(16, 20, 220, 28)),
                new OcrTextRegion("Cancelable body", new ScreenRect(16, 80, 220, 28)),
            ]));

        // 1. In-flight overlay batch translation is cancelled cleanly when PopupHidden fires (even on click-outside where popup stream finishes)
        var overlayBatchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlayBatchCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.TranslationProvider.Handler = async (req, _, ct) =>
        {
            if (req.Text.Contains("[[#0]]", StringComparison.Ordinal))
            {
                overlayBatchStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                catch (OperationCanceledException)
                {
                    overlayBatchCancelled.TrySetResult();
                    throw;
                }
            }

            return new TranslationResult(
                ProviderInstanceId: "test-llm",
                ProviderDisplayName: "Test LLM",
                ProviderKind: ProviderKind.OpenAiCompatible,
                TranslatedText: "可取消的贴图块",
                DetectedSourceLanguage: LanguageCode.English,
                TargetLanguage: req.TargetLanguage,
                IsSuccess: true,
                ErrorMessage: null,
                Elapsed: TimeSpan.FromMilliseconds(5));
        };

        var inFlightTrigger = harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);
        await overlayBatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(harness.OverlayHost.IsOverlayVisible);

        // User closes/hides popup while overlay translation is still in flight
        harness.PopupHost.RaisePopupHidden();

        await overlayBatchCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await inFlightTrigger.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(harness.OverlayHost.IsOverlayVisible);
        Assert.Empty(harness.OverlayHost.ShowTranslatedCalls);

        // 2. Normal completion followed by OcrContextCleared (PrepareForInput & non-OCR selection translation) dismisses overlay & clears session
        harness.TranslationProvider.Handler = (req, _, _) => Task.FromResult(new TranslationResult(
            ProviderInstanceId: "test-llm",
            ProviderDisplayName: "Test LLM",
            ProviderKind: ProviderKind.OpenAiCompatible,
            TranslatedText: req.Text.Contains("[[#0]]", StringComparison.Ordinal)
                ? "[[#0]]\n已完成的标题\n[[#1]]\n已完成的正文"
                : "已完成的贴图译文",
            DetectedSourceLanguage: LanguageCode.English,
            TargetLanguage: req.TargetLanguage,
            IsSuccess: true,
            ErrorMessage: null,
            Elapsed: TimeSpan.FromMilliseconds(5)));

        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);
        await harness.OverlayHost.WaitForTranslatedCountAsync(expectedCount: 1, TimeSpan.FromSeconds(3));
        Assert.True(harness.OverlayHost.IsOverlayVisible);

        await harness.PopupViewModel.TranslateTextAsync("Regular text selection", isFromOcr: false);
        Assert.False(harness.OverlayHost.IsOverlayVisible);

        // Subsequent language change must NOT resurrect dismissed overlay
        harness.PopupViewModel.SelectedTargetLanguage =
            harness.PopupViewModel.TargetLanguageOptions.First(x => x.Code == LanguageCode.Japanese);
        Assert.False(harness.OverlayHost.IsOverlayVisible);
        Assert.Single(harness.OverlayHost.ShowTranslatedCalls);

        // 3. Disabling EnableScreenshotOverlay via settings immediately hides an active overlay and syncs theme
        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);
        await harness.OverlayHost.WaitForTranslatedCountAsync(expectedCount: 2, TimeSpan.FromSeconds(3));
        Assert.True(harness.OverlayHost.IsOverlayVisible);

        var updatedSettings = harness.SettingsStore.Current.Clone();
        updatedSettings.Ocr.EnableScreenshotOverlay = false;
        updatedSettings.Window.Theme = AppThemeMode.Dark;
        await harness.SettingsStore.SaveAsync(updatedSettings);

        Assert.False(harness.OverlayHost.IsOverlayVisible);
        Assert.Equal(AppThemeMode.Dark, harness.OverlayHost.LastAppliedTheme);

        // Also verify PrepareForInput clears OCR context and dismisses an active overlay
        var reEnabledSettings = harness.SettingsStore.Current.Clone();
        reEnabledSettings.Ocr.EnableScreenshotOverlay = true;
        await harness.SettingsStore.SaveAsync(reEnabledSettings);

        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);
        await harness.OverlayHost.WaitForTranslatedCountAsync(expectedCount: 3, TimeSpan.FromSeconds(3));
        Assert.True(harness.OverlayHost.IsOverlayVisible);

        harness.PopupViewModel.PrepareForInput();
        Assert.False(harness.OverlayHost.IsOverlayVisible);
    }

    [Fact]
    public async Task TriggerScreenshotTranslationAsync_SilentOcrModes_NeverInvokesOverlayHostOrPopup()
    {
        using var harness = await CreateHarnessAsync();
        harness.WindowsOcrProvider.Handler = (_, _, _) => Task.FromResult(new OcrResult(
            IsSuccess: true,
            Text: "Silent OCR copied text",
            DetectedLanguage: LanguageCode.English,
            ProviderKind: OcrProviderKind.WindowsNative,
            ErrorMessage: null,
            Elapsed: TimeSpan.FromMilliseconds(5),
            Regions: [new OcrTextRegion("Silent OCR copied text", new ScreenRect(10, 10, 180, 28))]));

        // 1. Explicit forceSilentCopyOnly: true
        var normalScreenshot = await CreateSolidBgraScreenshotAsync(
            width: 220,
            height: 90,
            bgR: 255,
            bgG: 255,
            bgB: 255,
            captureBounds: new ScreenRect(100, 100, 220, 90),
            copyOnly: false);
        harness.CaptureService.NextScreenshot = normalScreenshot;

        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: true);

        Assert.Empty(harness.OverlayHost.ShowLoadingCalls);
        Assert.Empty(harness.OverlayHost.ShowTranslatedCalls);
        Assert.Empty(harness.PopupHost.ShowPopupCalls);
        Assert.Empty(harness.PopupHost.ShowAvoidingBoundsCalls);

        // 2. Capture toolbar CopyOnly = true during regular Alt+W
        var copyOnlyScreenshot = normalScreenshot with { CopyOnly = true };
        harness.CaptureService.NextScreenshot = copyOnlyScreenshot;

        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);

        Assert.Empty(harness.OverlayHost.ShowLoadingCalls);
        Assert.Empty(harness.OverlayHost.ShowTranslatedCalls);
        Assert.Empty(harness.PopupHost.ShowPopupCalls);
        Assert.Empty(harness.PopupHost.ShowAvoidingBoundsCalls);
    }

    [Fact]
    public async Task TriggerScreenshotTranslationAsync_WhenEnableScreenshotOverlayIsFalse_SkipsOverlayAndUsesStandardPopup()
    {
        using var harness = await CreateHarnessAsync(s => s.Ocr.EnableScreenshotOverlay = false);
        var bounds = new ScreenRect(240, 180, 300, 140);
        var screenshot = await CreateSolidBgraScreenshotAsync(
            width: 300,
            height: 140,
            bgR: 255,
            bgG: 255,
            bgB: 255,
            captureBounds: bounds);

        harness.CaptureService.NextScreenshot = screenshot;
        harness.WindowsOcrProvider.Handler = (_, _, _) => Task.FromResult(new OcrResult(
            IsSuccess: true,
            Text: "Popup only OCR text",
            DetectedLanguage: LanguageCode.English,
            ProviderKind: OcrProviderKind.WindowsNative,
            ErrorMessage: null,
            Elapsed: TimeSpan.FromMilliseconds(5),
            Regions: [new OcrTextRegion("Popup only OCR text", new ScreenRect(12, 18, 200, 28))]));

        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);

        Assert.Empty(harness.OverlayHost.ShowLoadingCalls);
        Assert.Empty(harness.OverlayHost.ShowTranslatedCalls);
        Assert.Empty(harness.PopupHost.ShowAvoidingBoundsCalls);

        var popupCall = Assert.Single(harness.PopupHost.ShowPopupCalls);
        Assert.Equal(new ScreenPoint(bounds.Right, bounds.Bottom), popupCall.Anchor);
        Assert.False(popupCall.FocusSourceInput);
        Assert.Equal("Translated: Popup only OCR text", harness.PopupViewModel.ServiceCards.Single().TranslatedText);
    }

    [Fact]
    public async Task TriggerScreenshotTranslationAsync_VisionLlmWithEmptyNativeRegionsAndPngFallback_ProducesTranslatedFullImageBlock()
    {
        using var harness = await CreateHarnessAsync(s =>
        {
            s.Ocr.ActiveProvider = OcrProviderKind.VisionLlm;
            s.Ocr.VisionBaseUrl = "https://mock-vision.local/v1";
            s.Ocr.VisionModel = "gpt-4o-mini";
            s.Ocr.EncryptedVisionApiKey = "sk-vision-key";
        });

        var fullScreenshot = await CreateSolidBgraScreenshotAsync(
            width: 280,
            height: 140,
            bgR: 252,
            bgG: 252,
            bgB: 254,
            captureBounds: new ScreenRect(150, 150, 280, 140));
        // Strip RawBgraBytes to also exercise the PNG-decode backdrop fallback path!
        var pngOnlyScreenshot = fullScreenshot with { RawBgraBytes = null };
        harness.CaptureService.NextScreenshot = pngOnlyScreenshot;

        harness.VisionOcrProvider.Handler = (_, _, _) => Task.FromResult(new OcrResult(
            IsSuccess: true,
            Text: "Vision recognized paragraph without bounding boxes.",
            DetectedLanguage: LanguageCode.English,
            ProviderKind: OcrProviderKind.VisionLlm,
            ErrorMessage: null,
            Elapsed: TimeSpan.FromMilliseconds(15),
            Regions: null));

        // Local WindowsNative fallback returns empty regions
        harness.WindowsOcrProvider.Handler = (_, _, _) => Task.FromResult(new OcrResult(
            IsSuccess: true,
            Text: string.Empty,
            DetectedLanguage: null,
            ProviderKind: OcrProviderKind.WindowsNative,
            ErrorMessage: null,
            Elapsed: TimeSpan.FromMilliseconds(5),
            Regions: []));

        harness.TranslationProvider.Handler = (req, _, _) => Task.FromResult(new TranslationResult(
            ProviderInstanceId: "test-llm",
            ProviderDisplayName: "Test LLM",
            ProviderKind: ProviderKind.OpenAiCompatible,
            TranslatedText: "视觉模型在无检测框时生成的全图回退译文。",
            DetectedSourceLanguage: LanguageCode.English,
            TargetLanguage: req.TargetLanguage,
            IsSuccess: true,
            ErrorMessage: null,
            Elapsed: TimeSpan.FromMilliseconds(8)));

        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);
        await harness.OverlayHost.WaitForTranslatedCountAsync(expectedCount: 1, TimeSpan.FromSeconds(3));

        Assert.Equal(1, harness.VisionOcrProvider.CallCount);
        Assert.Equal(1, harness.WindowsOcrProvider.CallCount);

        var translated = Assert.Single(harness.OverlayHost.ShowTranslatedCalls);
        var fallbackBlock = Assert.Single(translated.Backdrop.Blocks);
        Assert.Equal("视觉模型在无检测框时生成的全图回退译文。", fallbackBlock.TranslatedText);
        // 6px inset fallback bounds inside 280x140 image
        Assert.Equal(new ScreenRect(6, 6, 268, 128), fallbackBlock.OriginalPixelBounds);
    }

    [Fact]
    public async Task ScreenshotTranslationOverlayWindow_DiRegistrationLayoutPeekStateAndXamlChrome_MeetsAllSpecs()
    {
        // 1. DI Registration & Interface Implementation
        var services = new ServiceCollection();
        services.AddPopTranslateCore();
        services.AddPopTranslateWin32();
        services.AddPopTranslateApp();

        Assert.True(typeof(IScreenshotOverlayHost).IsAssignableFrom(typeof(ScreenshotTranslationOverlayWindow)));
        Assert.True(typeof(IDisposable).IsAssignableFrom(typeof(ScreenshotTranslationOverlayWindow)));

        var concreteDescriptor = Assert.Single(services, d => d.ServiceType == typeof(ScreenshotTranslationOverlayWindow));
        Assert.Equal(ServiceLifetime.Singleton, concreteDescriptor.Lifetime);

        var hostDescriptor = Assert.Single(services, d => d.ServiceType == typeof(IScreenshotOverlayHost));
        Assert.Equal(ServiceLifetime.Singleton, hostDescriptor.Lifetime);
        Assert.NotNull(hostDescriptor.ImplementationFactory);

        // 2. Pure DPI Layout & Loading Text Helpers
        var (surfaceWidthDip, surfaceHeightDip) = ScreenshotTranslationOverlayWindow.CalculateLogicalSurfaceDipSize(
            pixelWidth: 300,
            pixelHeight: 150,
            screenshotDpiScale: 1.5);
        Assert.Equal(200.0, surfaceWidthDip, 3);
        Assert.Equal(100.0, surfaceHeightDip, 3);

        var (leftDip, topDip, widthDip, heightDip) = ScreenshotTranslationOverlayWindow.CalculateBlockDipBounds(
            new ScreenRect(150, 90, 300, 60),
            dpiScale: 1.5);
        Assert.Equal(100.0, leftDip, 3);
        Assert.Equal(60.0, topDip, 3);
        Assert.Equal(200.0, widthDip, 3);
        Assert.Equal(40.0, heightDip, 3);

        Assert.Equal("识别翻译中...", ScreenshotTranslationOverlayWindow.ResolveLoadingStatusText(isUpdatingExisting: false));
        Assert.Equal("切换语言重译中...", ScreenshotTranslationOverlayWindow.ResolveLoadingStatusText(isUpdatingExisting: true));

        // 3. Peek-Original Hybrid Press-and-Hold + Click-Toggle State Machine
        var peek = new ScreenshotTranslationOverlayWindow.PeekOriginalController();
        Assert.False(peek.IsPeekingOriginal);

        // Press-and-hold peeks while held, then restores translated view when released after hold threshold
        peek.BeginPress();
        Assert.True(peek.IsPeekingOriginal);
        peek.EndPress(wasHoldGesture: true);
        Assert.False(peek.IsPeekingOriginal);

        // Short click toggles pinned peek ON, second short click toggles pinned peek OFF
        peek.BeginPress();
        Assert.True(peek.IsPeekingOriginal);
        peek.EndPress(wasHoldGesture: false);
        Assert.True(peek.IsPeekingOriginal);

        peek.BeginPress();
        peek.EndPress(wasHoldGesture: false);
        Assert.False(peek.IsPeekingOriginal);

        // 4. XAML Visual Layer Separation (CompositeCaptureRoot vs Outer Chrome) & Non-Activating Win32 Wiring
        var repoRoot = FindRepoRoot();
        var overlayXaml = await File.ReadAllTextAsync(
            Path.Combine(repoRoot, "src", "PopTranslate.App", "Windows", "ScreenshotTranslationOverlayWindow.xaml"));
        var overlayCs = await File.ReadAllTextAsync(
            Path.Combine(repoRoot, "src", "PopTranslate.App", "Windows", "ScreenshotTranslationOverlayWindow.xaml.cs"));

        var captureRootStart = overlayXaml.IndexOf("x:Name=\"CompositeCaptureRoot\"", StringComparison.Ordinal);
        var loadingPillIndex = overlayXaml.IndexOf("x:Name=\"LoadingPillBorder\"", StringComparison.Ordinal);
        var floatingToolbarIndex = overlayXaml.IndexOf("x:Name=\"FloatingToolbarBorder\"", StringComparison.Ordinal);

        Assert.True(captureRootStart > 0);
        Assert.True(loadingPillIndex > captureRootStart, "Loading pill must be declared outside CompositeCaptureRoot.");
        Assert.True(floatingToolbarIndex > captureRootStart, "Floating micro-toolbar must be declared outside CompositeCaptureRoot.");
        Assert.Contains("x:Name=\"BackdropImage\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"TranslatedBlocksCanvas\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("对比原图", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("复制译图", overlayXaml, StringComparison.Ordinal);

        Assert.Contains("ConfigureNoActivateOverlayWindow(", overlayCs, StringComparison.Ordinal);
        Assert.Contains("SetWindowTopMost(", overlayCs, StringComparison.Ordinal);
        Assert.Contains("MoveAndResizeWindow(", overlayCs, StringComparison.Ordinal);
        Assert.Contains("ShowWindowNoActivate(", overlayCs, StringComparison.Ordinal);
        Assert.Contains("ClipboardLoopGuard.SuppressFor(TimeSpan.FromMilliseconds(1200))", overlayCs, StringComparison.Ordinal);
        Assert.Contains("RenderTargetBitmap", overlayCs, StringComparison.Ordinal);
        Assert.Contains("BitmapEncoder.PngEncoderId", overlayCs, StringComparison.Ordinal);
        Assert.Contains("ToolTipService.SetToolTip(", overlayCs, StringComparison.Ordinal);

        // Cross-DPI Viewbox surface, drag start size capture, peek-hold guard, ArrayPool LOH hygiene & UI thread marshalling
        var viewboxIndex = overlayXaml.IndexOf("<Viewbox", StringComparison.Ordinal);
        var logicalSurfaceIndex = overlayXaml.IndexOf("x:Name=\"OverlayLogicalSurface\"", StringComparison.Ordinal);
        Assert.True(viewboxIndex > captureRootStart && viewboxIndex < loadingPillIndex);
        Assert.True(logicalSurfaceIndex > viewboxIndex && logicalSurfaceIndex < loadingPillIndex);

        Assert.Contains("_dragStartWindowSizePx", overlayCs, StringComparison.Ordinal);
        Assert.Contains("_isPeekPointerDown", overlayCs, StringComparison.Ordinal);
        Assert.Contains("ArrayPool<byte>.Shared.Rent(", overlayCs, StringComparison.Ordinal);
        Assert.DoesNotContain("_currentBackdrop", overlayCs, StringComparison.Ordinal);
        Assert.Contains("DispatcherQueue.HasThreadAccess", overlayCs, StringComparison.Ordinal);

        // 5. Release staging script stops running portable PopTranslate.App before replacing runtime/
        var publishScript = await File.ReadAllTextAsync(
            Path.Combine(repoRoot, "scripts", "publish-release.ps1"));
        Assert.Contains("Stop-Process", publishScript, StringComparison.Ordinal);
        Assert.Contains("PopTranslate.App", publishScript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UserDismissOverlay_LazyHwndStripsRawBgraKeepsPopupOpenAndDoesNotResurrectOnLanguageChange()
    {
        using var harness = await CreateHarnessAsync(
            configureOverlayHost: host =>
            {
                host.WindowHandle = 0;
                host.LazyHwndOnShowLoading = 0x7270;
            });

        var screenshot = await CreateSolidBgraScreenshotAsync(
            width: 300,
            height: 140,
            bgR: 248,
            bgG: 249,
            bgB: 251,
            captureBounds: new ScreenRect(200, 160, 300, 140),
            dpiScale: 1.5);
        Assert.NotNull(screenshot.RawBgraBytes);

        harness.CaptureService.NextScreenshot = screenshot;
        harness.WindowsOcrProvider.Handler = (_, _, _) => Task.FromResult(new OcrResult(
            IsSuccess: true,
            Text: "Dismissable overlay text",
            DetectedLanguage: LanguageCode.English,
            ProviderKind: OcrProviderKind.WindowsNative,
            ErrorMessage: null,
            Elapsed: TimeSpan.FromMilliseconds(6),
            Regions: [new OcrTextRegion("Dismissable overlay text", new ScreenRect(20, 24, 220, 34))]));

        harness.TranslationProvider.Handler = (req, _, _) => Task.FromResult(new TranslationResult(
            ProviderInstanceId: "test-llm",
            ProviderDisplayName: "Test LLM",
            ProviderKind: ProviderKind.OpenAiCompatible,
            TranslatedText: req.TargetLanguage == LanguageCode.Japanese ? "日本語訳" : "可关闭贴图译文",
            DetectedSourceLanguage: LanguageCode.English,
            TargetLanguage: req.TargetLanguage,
            IsSuccess: true,
            ErrorMessage: null,
            Elapsed: TimeSpan.FromMilliseconds(5)));

        await harness.Coordinator.TriggerScreenshotTranslationAsync(forceSilentCopyOnly: false);
        await harness.OverlayHost.WaitForTranslatedCountAsync(expectedCount: 1, TimeSpan.FromSeconds(3));

        // 1. Lazy HWND created during ShowLoading must be registered in HoverMonitor.IgnoredWindows
        Assert.Contains((nint)0x7270, harness.HoverMonitor.IgnoredWindows);

        // 2. RawBgraBytes must be stripped once initial backdrop render completes so LOH pixel buffers are freed
        var translatedCall = Assert.Single(harness.OverlayHost.ShowTranslatedCalls);
        Assert.Null(translatedCall.Screenshot.RawBgraBytes);

        // 3. User clicks '×' / presses Esc on overlay -> overlay hides, popup stays open, session is cleared so language switch does NOT resurrect overlay!
        harness.OverlayHost.SimulateUserDismiss();
        Assert.False(harness.OverlayHost.IsOverlayVisible);
        Assert.True(harness.PopupHost.IsPopupVisible);

        harness.PopupViewModel.SelectedTargetLanguage =
            harness.PopupViewModel.TargetLanguageOptions.First(x => x.Code == LanguageCode.Japanese);
        await Task.Delay(120);

        Assert.False(harness.OverlayHost.IsOverlayVisible);
        Assert.Single(harness.OverlayHost.ShowLoadingCalls);
        Assert.Single(harness.OverlayHost.ShowTranslatedCalls);
        Assert.Equal("日本語訳", harness.PopupViewModel.ServiceCards.Single().TranslatedText);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PopTranslate.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Unable to locate PopTranslate.sln.");
    }

    private async Task<OverlayTestHarness> CreateHarnessAsync(
        Action<AppSettings>? configureSettings = null,
        Action<RecordingScreenshotOverlayHost>? configureOverlayHost = null)
    {
        var protector = new DpapiSecretProtector();
        var store = new JsonSettingsStore(protector, _settingsPath);

        var settings = AppSettings.CreateDefault();
        settings.Selection.EnableHoverIcon = false;
        settings.Hotkeys.EnableDoubleTapCopy = false;
        settings.Window.AutoCopyFirstResult = false;
        settings.AutoBackTranslate = false;
        settings.EnableLongTextGuard = false;
        settings.EnableSmartInputGuard = false;
        settings.PrimaryTargetLanguage = LanguageCode.ChineseSimplified;
        settings.SecondaryTargetLanguage = LanguageCode.English;
        settings.Ocr.ActiveProvider = OcrProviderKind.WindowsNative;
        settings.Ocr.EnableScreenshotOverlay = true;
        settings.Providers =
        [
            new ProviderInstanceConfig
            {
                Id = "test-llm",
                DisplayName = "Test LLM",
                Kind = ProviderKind.OpenAiCompatible,
                Role = ProviderRole.Translate,
                Enabled = true,
                SortOrder = 0,
                BaseUrl = "https://mock.local/v1",
                Model = "gpt-4o-mini",
                EncryptedApiKey = protector.Protect("sk-test-key"),
            },
        ];
        configureSettings?.Invoke(settings);
        await store.SaveAsync(settings);

        var captureService = new StubScreenshotCaptureService();
        var hotkeyService = new FakeGlobalHotkeyService();
        var hoverMonitor = new RecordingSelectionHoverMonitor();
        var popupHost = new RecordingTranslationPopupHost();
        var overlayHost = new RecordingScreenshotOverlayHost();
        configureOverlayHost?.Invoke(overlayHost);
        var windowsOcr = new ControllableOcrProvider(OcrProviderKind.WindowsNative, "Windows Native OCR");
        var visionOcr = new ControllableOcrProvider(OcrProviderKind.VisionLlm, "Vision LLM OCR");
        var translationProvider = new ControllableTranslationProvider();

        var services = new ServiceCollection();
        services.AddPopTranslateCore();
        services.AddPopTranslateWin32();
        services.AddPopTranslateApp();

        services.Replace(ServiceDescriptor.Singleton<ISettingsStore>(store));
        services.Replace(ServiceDescriptor.Singleton<IScreenshotCaptureService>(captureService));
        services.Replace(ServiceDescriptor.Singleton<IGlobalHotkeyService>(hotkeyService));
        services.Replace(ServiceDescriptor.Singleton<ISelectionHoverMonitor>(hoverMonitor));
        services.Replace(ServiceDescriptor.Singleton<IStartupPrivilegeService>(new StubStartupPrivilegeService()));
        services.Replace(ServiceDescriptor.Singleton(new TrayIconHost(new Win32TrayIconService((_, _) => true))));
        services.Replace(ServiceDescriptor.Singleton<ITranslationPopupHost>(popupHost));
        services.Replace(ServiceDescriptor.Singleton<IScreenshotOverlayHost>(overlayHost));

        services.RemoveAll<IOcrProvider>();
        services.AddSingleton<IOcrProvider>(windowsOcr);
        services.AddSingleton<IOcrProvider>(visionOcr);

        services.RemoveAll<ITranslationProvider>();
        services.AddSingleton<ITranslationProvider>(translationProvider);

        var provider = services.BuildServiceProvider();
        await store.LoadAsync();
        var coordinator = provider.GetRequiredService<AppCoordinator>();
        await coordinator.InitializeAsync(uiDispatcher: null, args: ["--minimized"]);

        return new OverlayTestHarness(
            provider,
            store,
            coordinator,
            provider.GetRequiredService<TranslationPopupViewModel>(),
            captureService,
            hotkeyService,
            hoverMonitor,
            popupHost,
            overlayHost,
            windowsOcr,
            visionOcr,
            translationProvider);
    }

    private static async Task<CapturedScreenshot> CreateSolidBgraScreenshotAsync(
        int width,
        int height,
        byte bgR,
        byte bgG,
        byte bgB,
        ScreenRect captureBounds,
        double dpiScale = 1.0,
        bool copyOnly = false)
    {
        var bgra = new byte[width * height * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = bgB;
            bgra[i + 1] = bgG;
            bgra[i + 2] = bgR;
            bgra[i + 3] = 255;
        }

        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)width,
            (uint)height,
            96.0 * dpiScale,
            96.0 * dpiScale,
            bgra);
        await encoder.FlushAsync();

        stream.Seek(0);
        var pngBytes = new byte[stream.Size];
        await stream.ReadAsync(pngBytes.AsBuffer(), (uint)pngBytes.Length, InputStreamOptions.None);

        return new CapturedScreenshot(
            PngBytes: pngBytes,
            CaptureBounds: captureBounds,
            DpiScale: dpiScale,
            PixelWidth: width,
            PixelHeight: height,
            RawBgraBytes: bgra,
            CopyOnly: copyOnly);
    }

    private sealed record OverlayTestHarness(
        ServiceProvider ServiceProvider,
        ISettingsStore SettingsStore,
        AppCoordinator Coordinator,
        TranslationPopupViewModel PopupViewModel,
        StubScreenshotCaptureService CaptureService,
        FakeGlobalHotkeyService HotkeyService,
        RecordingSelectionHoverMonitor HoverMonitor,
        RecordingTranslationPopupHost PopupHost,
        RecordingScreenshotOverlayHost OverlayHost,
        ControllableOcrProvider WindowsOcrProvider,
        ControllableOcrProvider VisionOcrProvider,
        ControllableTranslationProvider TranslationProvider) : IDisposable
    {
        public void Dispose()
        {
            Coordinator.Dispose();
            ServiceProvider.Dispose();
        }
    }

    private sealed class RecordingScreenshotOverlayHost : IScreenshotOverlayHost
    {
        private readonly Lock _lock = new();
        private readonly List<(CapturedScreenshot Screenshot, bool IsUpdatingExisting)> _showLoadingCalls = [];
        private readonly List<(CapturedScreenshot Screenshot, ProcessedOverlayBackdrop Backdrop)> _showTranslatedCalls = [];
        private TaskCompletionSource _translatedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler? OverlayDismissed;

        public nint WindowHandle { get; set; } = 0x5150;

        public nint LazyHwndOnShowLoading { get; set; }

        public bool IsOverlayVisible { get; private set; }

        public bool IsPointerInsideOrInteracting { get; set; }

        public AppThemeMode LastAppliedTheme { get; private set; } = AppThemeMode.System;

        public int HideCount { get; private set; }

        public IReadOnlyList<(CapturedScreenshot Screenshot, bool IsUpdatingExisting)> ShowLoadingCalls
        {
            get { lock (_lock) { return [.. _showLoadingCalls]; } }
        }

        public IReadOnlyList<(CapturedScreenshot Screenshot, ProcessedOverlayBackdrop Backdrop)> ShowTranslatedCalls
        {
            get { lock (_lock) { return [.. _showTranslatedCalls]; } }
        }

        public void ApplyTheme(AppThemeMode mode) => LastAppliedTheme = mode;

        public void ShowLoading(CapturedScreenshot screenshot, bool isUpdatingExisting = false)
        {
            lock (_lock)
            {
                if (WindowHandle == 0 && LazyHwndOnShowLoading != 0)
                {
                    WindowHandle = LazyHwndOnShowLoading;
                }

                IsOverlayVisible = true;
                _showLoadingCalls.Add((screenshot, isUpdatingExisting));
            }
        }

        public void ShowTranslated(CapturedScreenshot screenshot, ProcessedOverlayBackdrop backdrop)
        {
            lock (_lock)
            {
                IsOverlayVisible = true;
                _showTranslatedCalls.Add((screenshot, backdrop));
                _translatedSignal.TrySetResult();
            }
        }

        public void HideOverlay()
        {
            lock (_lock)
            {
                IsOverlayVisible = false;
                HideCount++;
            }
        }

        public void SimulateUserDismiss()
        {
            HideOverlay();
            OverlayDismissed?.Invoke(this, EventArgs.Empty);
        }

        public async Task WaitForTranslatedCountAsync(int expectedCount, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            while (true)
            {
                Task waitTask;
                lock (_lock)
                {
                    if (_showTranslatedCalls.Count >= expectedCount)
                    {
                        return;
                    }

                    if (_translatedSignal.Task.IsCompleted)
                    {
                        _translatedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    }

                    waitTask = _translatedSignal.Task;
                }

                await waitTask.WaitAsync(cts.Token);
            }
        }
    }

    private sealed class RecordingTranslationPopupHost : ITranslationPopupHost
    {
        public event EventHandler<string?>? SettingsRequested;
        public event EventHandler? ScreenshotRequested;
        public event EventHandler<ScreenPoint>? FixedPositionMoved;
        public event EventHandler<double>? PopupWidthChanged;
        public event EventHandler? PopupShown;
        public event EventHandler? PopupHidden;

        public bool AllowClose { get; set; }

        public nint WindowHandle { get; } = 0x4140;

        public bool IsPopupVisible { get; private set; }

        public Func<bool>? IsCompanionOverlayInteractiveOrFocused { get; set; }

        public Func<nint, bool>? IsCompanionWindowHandle { get; set; }

        public List<(ScreenPoint? Anchor, bool FocusSourceInput, bool CenterOnScreen)> ShowPopupCalls { get; } = [];

        public List<(ScreenRect AvoidBounds, bool FocusSourceInput)> ShowAvoidingBoundsCalls { get; } = [];

        public int HideCount { get; private set; }

        public void PreWarm(AppSettings settings) => ApplySettings(settings, applySessionDefaults: true);

        public void ApplySettings(AppSettings settings, bool applySessionDefaults = false)
        {
            _ = settings;
            _ = applySessionDefaults;
            _ = SettingsRequested;
            _ = ScreenshotRequested;
            _ = FixedPositionMoved;
            _ = PopupWidthChanged;
        }

        public void ShowPopup(ScreenPoint? anchorPoint, bool focusSourceInput, bool centerOnScreen = false)
        {
            IsPopupVisible = true;
            ShowPopupCalls.Add((anchorPoint, focusSourceInput, centerOnScreen));
            PopupShown?.Invoke(this, EventArgs.Empty);
        }

        public void ShowPopupAvoidingBounds(ScreenRect avoidBounds, bool focusSourceInput = false)
        {
            IsPopupVisible = true;
            ShowAvoidingBoundsCalls.Add((avoidBounds, focusSourceInput));
            PopupShown?.Invoke(this, EventArgs.Empty);
        }

        public void HidePopup(bool cancelTranslations = true)
        {
            _ = cancelTranslations;
            var wasVisible = IsPopupVisible;
            IsPopupVisible = false;
            HideCount++;
            if (wasVisible)
            {
                PopupHidden?.Invoke(this, EventArgs.Empty);
            }
        }

        public void RaisePopupHidden()
        {
            IsPopupVisible = false;
            PopupHidden?.Invoke(this, EventArgs.Empty);
        }

        public void Close() => IsPopupVisible = false;
    }

    private sealed class StubScreenshotCaptureService : IScreenshotCaptureService
    {
        public bool IsCaptureActive { get; private set; }

        public CapturedScreenshot? NextScreenshot { get; set; }

        public Func<CancellationToken, Task<CapturedScreenshot?>>? CaptureHandler { get; set; }

        public async Task<CapturedScreenshot?> CaptureRegionAsync(CancellationToken cancellationToken = default)
        {
            IsCaptureActive = true;
            try
            {
                if (CaptureHandler is not null)
                {
                    return await CaptureHandler(cancellationToken);
                }

                return NextScreenshot;
            }
            finally
            {
                IsCaptureActive = false;
            }
        }

        public void CancelActiveCapture() => IsCaptureActive = false;
    }

    private sealed class FakeGlobalHotkeyService : IGlobalHotkeyService
    {
        public event EventHandler<HotkeyPressedEventArgs>? HotkeyPressed;

        public IReadOnlyDictionary<HotkeyAction, HotkeyRegistrationResult> ApplyHotkeys(HotkeyConfig config) =>
            new Dictionary<HotkeyAction, HotkeyRegistrationResult>();

        public void RaiseHotkey(HotkeyAction action) =>
            HotkeyPressed?.Invoke(this, new HotkeyPressedEventArgs(action, HotkeyGesture.Empty, new ScreenPoint(100, 100), 0));

        public void UnregisterAll() { }

        public void Dispose() { }
    }

    private sealed class RecordingSelectionHoverMonitor : ISelectionHoverMonitor
    {
        public bool IsRunning { get; private set; }

        public event EventHandler<HoverSelectionEventArgs>? SelectionDetected;
        public event EventHandler? DismissRequested;
        public event EventHandler<nint>? DoubleTapCopyDetected;

        public HashSet<nint> IgnoredWindows { get; } = [];

        public void Start(SelectionConfig config)
        {
            _ = config;
            _ = SelectionDetected;
            _ = DismissRequested;
            _ = DoubleTapCopyDetected;
            IsRunning = true;
        }

        public void UpdateConfig(SelectionConfig config) => _ = config;

        public void SetDoubleTapCopyEnabled(bool enabled) => _ = enabled;

        public void Stop() => IsRunning = false;

        public void RegisterIgnoredWindow(nint windowHandle) => IgnoredWindows.Add(windowHandle);

        public void UnregisterIgnoredWindow(nint windowHandle) => IgnoredWindows.Remove(windowHandle);

        public void Dispose() => IsRunning = false;
    }

    private sealed class StubStartupPrivilegeService : IStartupPrivilegeService
    {
        public bool IsRunningAsAdministrator() => false;
        public bool IsStandardStartupEnabled() => false;
        public void SetStandardStartup(bool enabled, string executablePath) { }
        public bool IsElevatedStartupTaskEnabled() => false;
        public Task<PrivilegeOperationResult> SetElevatedStartupTaskAsync(bool enabled, string executablePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PrivilegeOperationResult(true, "ok"));
        public bool RestartAsAdministrator(string executablePath, string? arguments = null) => false;
    }

    private sealed class ControllableOcrProvider(OcrProviderKind kind, string displayName) : IOcrProvider
    {
        public OcrProviderKind Kind { get; } = kind;

        public string DisplayName { get; } = displayName;

        public int CallCount { get; private set; }

        public Func<OcrImage, OcrConfig, CancellationToken, Task<OcrResult>>? Handler { get; set; }

        public Task<OcrResult> RecognizeAsync(OcrImage image, OcrConfig config, CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (Handler is not null)
            {
                return Handler(image, config, cancellationToken);
            }

            return Task.FromResult(new OcrResult(
                IsSuccess: false,
                Text: string.Empty,
                DetectedLanguage: null,
                ProviderKind: Kind,
                ErrorMessage: "Not configured",
                Elapsed: TimeSpan.Zero));
        }

        public Task<IReadOnlyList<OcrLanguagePackInfo>> GetAvailableLanguagesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OcrLanguagePackInfo>>([]);

        public Task<ProviderHealthCheckResult> TestAsync(OcrConfig config, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderHealthCheckResult(true, "OK", TimeSpan.Zero));
    }

    private sealed class ControllableTranslationProvider : ITranslationProvider
    {
        public ProviderKind Kind => ProviderKind.OpenAiCompatible;

        public bool SupportsStreaming => false;

        public List<TranslationRequest> Requests { get; } = [];

        public Func<TranslationRequest, ProviderInstanceConfig, CancellationToken, Task<TranslationResult>>? Handler { get; set; }

        public async IAsyncEnumerable<TranslationChunk> TranslateStreamAsync(
            TranslationRequest request,
            ProviderInstanceConfig config,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var result = await TranslateAsync(request, config, cancellationToken);
            if (result.IsSuccess)
            {
                yield return new TranslationChunk(result.TranslatedText, IsComplete: true);
            }
        }

        public Task<TranslationResult> TranslateAsync(
            TranslationRequest request,
            ProviderInstanceConfig config,
            CancellationToken cancellationToken = default)
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (Handler is not null)
            {
                return Handler(request, config, cancellationToken);
            }

            return Task.FromResult(new TranslationResult(
                ProviderInstanceId: config.Id,
                ProviderDisplayName: config.DisplayName,
                ProviderKind: Kind,
                TranslatedText: $"Translated: {request.Text}",
                DetectedSourceLanguage: LanguageCode.English,
                TargetLanguage: request.TargetLanguage,
                IsSuccess: true,
                ErrorMessage: null,
                Elapsed: TimeSpan.FromMilliseconds(5)));
        }

        public Task<ProviderHealthCheckResult> TestConnectionAsync(
            ProviderInstanceConfig config,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderHealthCheckResult(true, "OK", TimeSpan.Zero));
    }
}
