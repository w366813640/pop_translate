using System.Reflection;
using System.Runtime.CompilerServices;
using PopTranslate.App.ViewModels;
using PopTranslate.App.Windows;
using PopTranslate.Core.Configuration;
using PopTranslate.Core.Contracts;
using PopTranslate.Core.Diff;
using PopTranslate.Core.Language;
using PopTranslate.Core.Models;
using PopTranslate.Core.Translation;
using PopTranslate.Win32.Windowing;
using Xunit;

namespace PopTranslate.Tests.Integration;

public sealed class ScreenshotOverlaySettingsAndPopupSyncTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsPath;

    public ScreenshotOverlaySettingsAndPopupSyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PopTranslate_OverlaySync_{Guid.NewGuid():N}");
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
    public async Task OcrConfig_EnableScreenshotOverlay_DefaultsTrueClonesAndRoundtripsJson()
    {
        var defaultConfig = new OcrConfig();
        Assert.True(defaultConfig.EnableScreenshotOverlay);

        var modified = new OcrConfig { EnableScreenshotOverlay = false };
        var cloned = modified.Clone();
        Assert.False(cloned.EnableScreenshotOverlay);

        var settings = AppSettings.CreateDefault();
        Assert.True(settings.Ocr.EnableScreenshotOverlay);

        settings.Ocr.EnableScreenshotOverlay = false;
        var clonedSettings = settings.Clone();
        Assert.False(clonedSettings.Ocr.EnableScreenshotOverlay);

        var store = new JsonSettingsStore(new DpapiSecretProtector(), _settingsPath);
        await store.SaveAsync(settings);

        var reloadedStore = new JsonSettingsStore(new DpapiSecretProtector(), _settingsPath);
        var reloaded = await reloadedStore.LoadAsync();
        Assert.False(reloaded.Ocr.EnableScreenshotOverlay);

        reloaded.Ocr.EnableScreenshotOverlay = true;
        await reloadedStore.SaveAsync(reloaded);

        var reloadedAgain = await new JsonSettingsStore(new DpapiSecretProtector(), _settingsPath).LoadAsync();
        Assert.True(reloadedAgain.Ocr.EnableScreenshotOverlay);
    }

    [Fact]
    public async Task OcrSettingsViewModelAndPage_EnableScreenshotOverlay_LoadsAutoSavesAndBindsInXaml()
    {
        var protector = new DpapiSecretProtector();
        var store = new JsonSettingsStore(protector, _settingsPath);
        var initial = AppSettings.CreateDefault();
        initial.Ocr.EnableScreenshotOverlay = false;
        initial.Ocr.AutoMergeOcrLineBreaks = false;
        await store.SaveAsync(initial);

        var saveEvents = 0;
        store.SettingsChanged += (_, _) => Interlocked.Increment(ref saveEvents);

        var vm = new OcrSettingsViewModel(
            store,
            protector,
            new StubOcrOrchestrator(),
            new StubModelDiscoveryService());

        Assert.True(vm.EnableScreenshotOverlay);

        await vm.LoadFromAsync(store.Current);
        Assert.False(vm.EnableScreenshotOverlay);
        Assert.Equal(0, Volatile.Read(ref saveEvents));

        var savedWhenEnabled = WaitForNextSettingsSaveAsync(store);
        vm.EnableScreenshotOverlay = true;
        await savedWhenEnabled;

        var reloadedAfterEnable = await store.LoadAsync();
        Assert.True(reloadedAfterEnable.Ocr.EnableScreenshotOverlay);
        Assert.False(reloadedAfterEnable.Ocr.AutoMergeOcrLineBreaks);

        var savedWhenDisabled = WaitForNextSettingsSaveAsync(store);
        vm.EnableScreenshotOverlay = false;
        await savedWhenDisabled;

        var reloadedAfterDisable = await store.LoadAsync();
        Assert.False(reloadedAfterDisable.Ocr.EnableScreenshotOverlay);

        var repoRoot = FindRepoRoot();
        var ocrXaml = await File.ReadAllTextAsync(
            Path.Combine(repoRoot, "src", "PopTranslate.App", "Pages", "OcrSettingsPage.xaml"));

        var mergeIndex = ocrXaml.IndexOf("自动合并 OCR 识别结果换行", StringComparison.Ordinal);
        var overlayTitleIndex = ocrXaml.IndexOf("截图翻译时在原位覆盖译文", StringComparison.Ordinal);
        var windowsNativeHeaderIndex = ocrXaml.IndexOf("Text=\"Windows 11 原生离线 OCR\"", StringComparison.Ordinal);

        Assert.True(mergeIndex > 0);
        Assert.True(overlayTitleIndex > mergeIndex, "Overlay toggle row should appear right below AutoMergeOcrLineBreaks in the top card.");
        Assert.True(overlayTitleIndex < windowsNativeHeaderIndex, "Overlay toggle row should remain inside the top OCR card.");
        Assert.Contains(
            "框选截图翻译后，在屏幕原选区悬浮贴图并直接将原文覆盖为译文，同时在侧边弹出翻译窗口",
            ocrXaml,
            StringComparison.Ordinal);
        Assert.Contains("ViewModel.EnableScreenshotOverlay, Mode=TwoWay", ocrXaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TranslationPopupViewModel_OcrLanguageSelectionChanged_FiresOnLanguageChangeAndSwapOnlyDuringOcrSession()
    {
        var settings = CreatePopupTestSettings();
        var vm = CreatePopupViewModel(settings);

        var languageEvents = new List<(LanguageCode SourceLanguage, LanguageCode TargetLanguage)>();
        vm.OcrLanguageSelectionChanged += (_, pair) => languageEvents.Add(pair);

        // 1. Non-OCR session: changing languages or swapping does NOT raise OcrLanguageSelectionChanged.
        await vm.TranslateTextAsync("Hello regular text", isFromOcr: false, resetLanguageSelection: true);
        vm.SelectedTargetLanguage = vm.TargetLanguageOptions.First(x => x.Code == LanguageCode.Japanese);
        vm.SelectedSourceLanguage = vm.SourceLanguageOptions.First(x => x.Code == LanguageCode.English);
        await vm.SwapLanguagesCommand.ExecuteAsync(null);
        Assert.Empty(languageEvents);

        // 2. Start OCR session: initial resetLanguageSelection and ApplySettings do NOT raise OcrLanguageSelectionChanged.
        var screenshot = CreateSampleScreenshot();
        vm.BeginOcrCapture(screenshot);
        await vm.TranslateTextAsync("Hello screenshot world", isFromOcr: true, resetLanguageSelection: true);
        vm.ApplySettings(settings);
        Assert.True(vm.HasOcrContext);
        Assert.Empty(languageEvents);

        // 3. Swapping from Auto -> Auto (detected English -> ChineseSimplified) emits single swapped pair (zh-Hans, en).
        await vm.SwapLanguagesCommand.ExecuteAsync(null);
        var autoSwapPair = Assert.Single(languageEvents);
        Assert.Equal((LanguageCode.ChineseSimplified, LanguageCode.English), autoSwapPair);
        languageEvents.Clear();

        // 4. Changing target language emits single updated pair.
        vm.SelectedTargetLanguage = vm.TargetLanguageOptions.First(x => x.Code == LanguageCode.Japanese);
        var targetChangePair = Assert.Single(languageEvents);
        Assert.Equal((LanguageCode.ChineseSimplified, LanguageCode.Japanese), targetChangePair);
        languageEvents.Clear();

        // 5. Changing source language emits single updated pair.
        vm.SelectedSourceLanguage = vm.SourceLanguageOptions.First(x => x.Code == LanguageCode.English);
        var sourceChangePair = Assert.Single(languageEvents);
        Assert.Equal((LanguageCode.English, LanguageCode.Japanese), sourceChangePair);
        languageEvents.Clear();

        // 6. Explicit swap emits single swapped pair (ja, en).
        await vm.SwapLanguagesCommand.ExecuteAsync(null);
        var explicitSwapPair = Assert.Single(languageEvents);
        Assert.Equal((LanguageCode.Japanese, LanguageCode.English), explicitSwapPair);
    }

    [Fact]
    public async Task TranslationPopupViewModel_OcrContextCleared_FiresOnceAcrossAllSessionExitPaths()
    {
        var settings = CreatePopupTestSettings();
        var vm = CreatePopupViewModel(settings);

        var clearedCount = 0;
        vm.OcrContextCleared += (_, _) => Interlocked.Increment(ref clearedCount);

        // No-op when OCR context is not active.
        vm.PrepareForInput();
        vm.ReleaseIdleMemory();
        Assert.Equal(0, clearedCount);

        var screenshot = CreateSampleScreenshot();

        // 1. OCR translation keeps context active; PrepareForInput clears it once.
        vm.BeginOcrCapture(screenshot);
        await vm.TranslateTextAsync("OCR text 1", isFromOcr: true);
        Assert.True(vm.HasOcrContext);
        Assert.Equal(0, clearedCount);

        vm.PrepareForInput();
        Assert.False(vm.HasOcrContext);
        Assert.Equal(1, clearedCount);

        // Redundant clear does not double-fire.
        vm.PrepareForInput();
        Assert.Equal(1, clearedCount);

        // 2. Non-OCR TranslateTextAsync(..., isFromOcr: false) clears active OCR context.
        vm.BeginOcrCapture(screenshot);
        Assert.True(vm.HasOcrContext);
        await vm.TranslateTextAsync("Selection text", isFromOcr: false);
        Assert.False(vm.HasOcrContext);
        Assert.Equal(2, clearedCount);
        Assert.NotEmpty(vm.HistoryEntries);

        // 3. RestoreHistoryEntry clears active OCR context.
        var historyId = vm.HistoryEntries[0].Id;
        vm.BeginOcrCapture(screenshot);
        Assert.True(vm.HasOcrContext);
        vm.RestoreHistoryEntry(historyId);
        Assert.False(vm.HasOcrContext);
        Assert.Equal(3, clearedCount);

        // 4. Explicit ClearSourceCommand clears active OCR context.
        vm.BeginOcrCapture(screenshot);
        await vm.TranslateTextAsync("OCR text 2", isFromOcr: true);
        Assert.True(vm.HasOcrContext);
        vm.ClearSourceCommand.Execute(null);
        Assert.False(vm.HasOcrContext);
        Assert.Equal(4, clearedCount);

        // 5. ReleaseIdleMemory clears active OCR context.
        vm.BeginOcrCapture(screenshot);
        Assert.True(vm.HasOcrContext);
        vm.ReleaseIdleMemory();
        Assert.False(vm.HasOcrContext);
        Assert.Equal(5, clearedCount);
    }

    [Fact]
    public void ResolvePopupPositionAvoidingBounds_HandlesRightLeftBottomTopFullscreenSecondaryMonitorAndFixedModes()
    {
        var primaryWorkArea = new ScreenRect(0, 0, 1920, 1040);
        var secondaryWorkArea = new ScreenRect(-1920, 40, 1920, 1040);
        var helper = new MultiMonitorStubWindowHelperService(primaryWorkArea, secondaryWorkArea);
        var followConfig = new WindowBehaviorConfig { PositionMode = WindowPositionMode.FollowCursor };

        const int popupW = 460;
        const int popupH = 300;
        const int gap = 14;

        // 1. Right fits cleanly
        var rightAvoid = new ScreenRect(200, 150, 400, 220);
        var rightPos = TranslationPopupWindow.ResolvePopupPositionAvoidingBounds(
            helper, followConfig, rightAvoid, popupW, popupH, gap);
        Assert.Equal(new ScreenPoint(614, 150), rightPos);
        Assert.False(RectsOverlap(rightAvoid, new ScreenRect(rightPos.X, rightPos.Y, popupW, popupH)));

        // 2. Right overflows, Left fits cleanly (also clamps Y inside workArea when avoidBounds.Y is near bottom)
        var leftAvoid = new ScreenRect(1300, 850, 450, 150);
        var leftPos = TranslationPopupWindow.ResolvePopupPositionAvoidingBounds(
            helper, followConfig, leftAvoid, popupW, popupH, gap);
        Assert.Equal(new ScreenPoint(826, 740), leftPos);
        Assert.False(RectsOverlap(leftAvoid, new ScreenRect(leftPos.X, leftPos.Y, popupW, popupH)));

        // 3. Right & Left overflow, Below fits cleanly
        var belowAvoid = new ScreenRect(180, 100, 1560, 260);
        var belowPos = TranslationPopupWindow.ResolvePopupPositionAvoidingBounds(
            helper, followConfig, belowAvoid, popupW, popupH, gap);
        Assert.Equal(new ScreenPoint(180, 374), belowPos);
        Assert.False(RectsOverlap(belowAvoid, new ScreenRect(belowPos.X, belowPos.Y, popupW, popupH)));

        // 4. Right, Left & Below overflow, Above fits cleanly
        var aboveAvoid = new ScreenRect(180, 620, 1560, 320);
        var abovePos = TranslationPopupWindow.ResolvePopupPositionAvoidingBounds(
            helper, followConfig, aboveAvoid, popupW, popupH, gap);
        Assert.Equal(new ScreenPoint(180, 306), abovePos);
        Assert.False(RectsOverlap(aboveAvoid, new ScreenRect(abovePos.X, abovePos.Y, popupW, popupH)));

        // 5. Near-fullscreen selection: none of the 4 sides fits -> docks cleanly at bottom-right of workArea
        var fullscreenAvoid = new ScreenRect(20, 20, 1880, 1000);
        var fallbackPos = TranslationPopupWindow.ResolvePopupPositionAvoidingBounds(
            helper, followConfig, fullscreenAvoid, popupW, popupH, gap);
        Assert.Equal(new ScreenPoint(1920 - popupW - gap, 1040 - popupH - gap), fallbackPos);

        // 6. Secondary monitor with negative X coordinates resolves on that monitor's workArea
        var secondaryAvoid = new ScreenRect(-1600, 200, 350, 180);
        var secondaryPos = TranslationPopupWindow.ResolvePopupPositionAvoidingBounds(
            helper, followConfig, secondaryAvoid, popupW, popupH, gap);
        Assert.Equal(new ScreenPoint(-1236, 200), secondaryPos);
        Assert.False(RectsOverlap(secondaryAvoid, new ScreenRect(secondaryPos.X, secondaryPos.Y, popupW, popupH)));

        // 7. RememberFixedPosition respects FixedX/FixedY clamped to workArea
        var fixedConfig = new WindowBehaviorConfig
        {
            PositionMode = WindowPositionMode.RememberFixedPosition,
            FixedX = 120,
            FixedY = 180,
        };
        var fixedPos = TranslationPopupWindow.ResolvePopupPositionAvoidingBounds(
            helper, fixedConfig, rightAvoid, popupW, popupH, gap);
        Assert.Equal(new ScreenPoint(120, 180), fixedPos);
    }

    [Fact]
    public async Task TranslationPopupWindow_ExposesCompanionOverlayHooksAndAvoidanceApi()
    {
        var popupType = typeof(TranslationPopupWindow);

        var interactiveProp = popupType.GetProperty(
            nameof(TranslationPopupWindow.IsCompanionOverlayInteractiveOrFocused),
            BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(interactiveProp);
        Assert.Equal(typeof(Func<bool>), interactiveProp!.PropertyType);

        var handlePredicateProp = popupType.GetProperty(
            nameof(TranslationPopupWindow.IsCompanionWindowHandle),
            BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(handlePredicateProp);
        Assert.Equal(typeof(Func<nint, bool>), handlePredicateProp!.PropertyType);

        var handlesCollectionProp = popupType.GetProperty(
            nameof(TranslationPopupWindow.CompanionWindowHandles),
            BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(handlesCollectionProp);
        Assert.Equal(typeof(IReadOnlyCollection<nint>), handlesCollectionProp!.PropertyType);

        var showAvoidingMethod = popupType.GetMethod(
            nameof(TranslationPopupWindow.ShowPopupAvoidingBounds),
            BindingFlags.Public | BindingFlags.Instance,
            [typeof(ScreenRect), typeof(bool)]);
        Assert.NotNull(showAvoidingMethod);

        const nint popupHwnd = 0x1001;
        const nint overlayHwnd = 0x2002;
        const nint externalHwnd = 0x3003;

        // Own HWND keeps popup open
        Assert.True(TranslationPopupWindow.IsCompanionForegroundOrInteractive(
            popupHwnd, popupHwnd, isCompanionInteractiveOrFocused: null));

        // Companion HWND via predicate keeps popup open
        Assert.True(TranslationPopupWindow.IsCompanionForegroundOrInteractive(
            overlayHwnd, popupHwnd, isCompanionInteractiveOrFocused: null, isCompanionWindowHandle: h => h == overlayHwnd));

        // Companion HWND via collection keeps popup open
        Assert.True(TranslationPopupWindow.IsCompanionForegroundOrInteractive(
            overlayHwnd, popupHwnd, isCompanionInteractiveOrFocused: null, companionWindowHandles: [overlayHwnd]));

        // Interactive/context-menu flag keeps popup open even if foreground handle temporarily differs
        Assert.True(TranslationPopupWindow.IsCompanionForegroundOrInteractive(
            externalHwnd, popupHwnd, isCompanionInteractiveOrFocused: () => true));

        // Unrelated external foreground window with inactive companion allows auto-hide
        Assert.False(TranslationPopupWindow.IsCompanionForegroundOrInteractive(
            externalHwnd,
            popupHwnd,
            isCompanionInteractiveOrFocused: () => false,
            isCompanionWindowHandle: h => h == overlayHwnd,
            companionWindowHandles: [overlayHwnd]));

        // Zero foreground handle without active companion allows auto-hide
        Assert.False(TranslationPopupWindow.IsCompanionForegroundOrInteractive(
            nint.Zero, popupHwnd, isCompanionInteractiveOrFocused: null));

        // Verify Activated handler wires IsCompanionForegroundOrInteractive before HidePopup
        var repoRoot = FindRepoRoot();
        var popupWindowSrc = await File.ReadAllTextAsync(
            Path.Combine(repoRoot, "src", "PopTranslate.App", "Windows", "TranslationPopupWindow.xaml.cs"));
        Assert.Contains("IsCompanionForegroundOrInteractive(", popupWindowSrc, StringComparison.Ordinal);
    }

    private static bool RectsOverlap(ScreenRect a, ScreenRect b) =>
        a.X < b.Right && a.Right > b.X && a.Y < b.Bottom && a.Bottom > b.Y;

    private static AppSettings CreatePopupTestSettings()
    {
        var settings = AppSettings.CreateDefault();
        settings.Window.AutoCopyFirstResult = false;
        settings.AutoBackTranslate = false;
        settings.EnableLongTextGuard = false;
        settings.EnableSmartInputGuard = false;
        settings.Providers =
        [
            new ProviderInstanceConfig
            {
                Id = "test-translate",
                DisplayName = "Test Translate",
                Kind = ProviderKind.OpenAiCompatible,
                Role = ProviderRole.Translate,
                Enabled = true,
                SortOrder = 0,
            },
        ];
        return settings;
    }

    private static TranslationPopupViewModel CreatePopupViewModel(AppSettings settings)
    {
        var detector = new LocalLanguageDetector();
        var vm = new TranslationPopupViewModel(
            new InMemorySettingsStore(settings),
            new TextPreprocessor(),
            detector,
            new DualTargetLanguageRouter(detector),
            new StubTranslationOrchestrator(),
            new NoOpBackTranslationService(),
            new StubPolishOrchestrator(),
            new LocalTextDiffService(),
            new StubOcrOrchestrator(),
            new NoOpTextWriteBackService(),
            new NoOpTtsService());
        vm.ApplySettings(settings, applySessionDefaults: true);
        return vm;
    }

    private static CapturedScreenshot CreateSampleScreenshot()
    {
        var pngBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");
        return new CapturedScreenshot(
            PngBytes: pngBytes,
            CaptureBounds: new ScreenRect(100, 120, 320, 180),
            DpiScale: 1.0,
            PixelWidth: 320,
            PixelHeight: 180,
            RawBgraBytes: new byte[64]);
    }

    private static Task WaitForNextSettingsSaveAsync(ISettingsStore store)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<AppSettings>? handler = null;
        handler = (_, _) =>
        {
            store.SettingsChanged -= handler;
            tcs.TrySetResult();
        };
        store.SettingsChanged += handler;
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir) && !File.Exists(Path.Combine(dir, "PopTranslate.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        return dir!;
    }

    private sealed class StubOcrOrchestrator : IOcrOrchestrator
    {
        public Task<OcrResult> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OcrResult(
                IsSuccess: true,
                Text: "Sample OCR text",
                DetectedLanguage: LanguageCode.English,
                ProviderKind: OcrProviderKind.WindowsNative,
                ErrorMessage: null,
                Elapsed: TimeSpan.FromMilliseconds(5)));

        public Task<IReadOnlyList<OcrLanguagePackInfo>> GetInstalledWindowsOcrLanguagesAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OcrLanguagePackInfo>>([]);

        public Task<ProviderHealthCheckResult> TestActiveProviderAsync(
            OcrConfig config,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderHealthCheckResult(true, "ok", TimeSpan.Zero));
    }

    private sealed class StubModelDiscoveryService : IModelDiscoveryService
    {
        public Task<IReadOnlyList<string>> FetchModelsAsync(
            string baseUrl,
            string? plaintextApiKey,
            ProxyConfig? proxyOverride = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class InMemorySettingsStore(AppSettings initial) : ISettingsStore
    {
        public string SettingsFilePath => string.Empty;

        public AppSettings Current { get; private set; } = initial;

        public event EventHandler<AppSettings>? SettingsChanged;

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Current);

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Current = settings;
            SettingsChanged?.Invoke(this, settings);
            return Task.CompletedTask;
        }
    }

    private sealed class StubTranslationOrchestrator : ITranslationOrchestrator
    {
        public async IAsyncEnumerable<ProviderStreamUpdate> TranslateParallelAsync(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var id = request.ProviderInstanceIds?.FirstOrDefault() ?? "test-translate";
            yield return new ProviderStreamUpdate(
                ProviderInstanceId: id,
                ProviderDisplayName: "Test Translate",
                ProviderKind: ProviderKind.OpenAiCompatible,
                State: ProviderStreamState.Completed,
                DeltaText: string.Empty,
                AccumulatedText: $"Translated({request.TargetLanguage.Value}): {request.Text}",
                DetectedSourceLanguage: request.SourceLanguage.IsAuto ? LanguageCode.English : request.SourceLanguage,
                TargetLanguage: request.TargetLanguage,
                ErrorMessage: null,
                Elapsed: TimeSpan.FromMilliseconds(10));
        }

        public Task<TranslationBatchResult> TranslateAllAsync(
            TranslationRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TranslationBatchResult(
                request.Text, LanguageCode.English, request.TargetLanguage, []));

        public Task<TranslationResult> TranslateFirstAvailableAsync(
            TranslationRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TranslationResult(
                "test-translate", "Test Translate", ProviderKind.OpenAiCompatible,
                $"Translated: {request.Text}", LanguageCode.English, request.TargetLanguage,
                true, null, TimeSpan.FromMilliseconds(10)));

        public Task<ProviderHealthCheckResult> TestProviderAsync(
            ProviderInstanceConfig config,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderHealthCheckResult(true, "ok", TimeSpan.Zero));
    }

    private sealed class StubPolishOrchestrator : IPolishOrchestrator
    {
        public async IAsyncEnumerable<ProviderStreamUpdate> PolishParallelAsync(
            PolishRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<IReadOnlyList<TranslationResult>> PolishAllAsync(
            PolishRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TranslationResult>>([]);

        public IReadOnlyList<ProviderInstanceConfig> GetEligibleProviders() => [];
    }

    private sealed class NoOpBackTranslationService : IBackTranslationService
    {
        public async IAsyncEnumerable<ProviderStreamUpdate> BackTranslateStreamAsync(
            BackTranslationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<TranslationResult> BackTranslateAsync(
            BackTranslationRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TranslationResult(
                request.ProviderInstanceId, "stub", ProviderKind.OpenAiCompatible, string.Empty,
                null, request.BackTargetLanguage, false, "stub", TimeSpan.Zero));
    }

    private sealed class NoOpTextWriteBackService : ITextWriteBackService
    {
        public Task<bool> ReplaceTextInWindowAsync(
            nint targetWindowHandle,
            string replacementText,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private sealed class NoOpTtsService : ITtsService
    {
        public bool IsSpeaking => false;

        public Task SpeakAsync(
            string text,
            LanguageCode? language = null,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void Stop() { }

        public void Dispose() { }
    }

    private sealed class MultiMonitorStubWindowHelperService : IWindowHelperService
    {
        private readonly MonitorInfo _primary;
        private readonly MonitorInfo _secondary;

        public MultiMonitorStubWindowHelperService(ScreenRect primaryWorkArea, ScreenRect secondaryWorkArea)
        {
            _primary = new MonitorInfo(1, @"\\.\DISPLAY1", primaryWorkArea, primaryWorkArea, 96, 96, IsPrimary: true);
            _secondary = new MonitorInfo(2, @"\\.\DISPLAY2", secondaryWorkArea, secondaryWorkArea, 96, 96, IsPrimary: false);
        }

        public IReadOnlyList<MonitorInfo> GetMonitors() => [_primary, _secondary];

        public MonitorInfo GetMonitorAtPoint(ScreenPoint point) =>
            _secondary.WorkArea.Contains(point) ? _secondary : _primary;

        public ScreenPoint GetCursorPosition() => new(400, 300);

        public nint GetForegroundWindowHandle() => nint.Zero;

        public ScreenPoint CalculateClampedWindowPosition(
            ScreenPoint anchorPoint,
            int windowWidthPx,
            int windowHeightPx,
            int cursorOffsetPx = 12) =>
            WindowHelperService.ClampPositionToWorkArea(
                anchorPoint,
                windowWidthPx,
                windowHeightPx,
                GetMonitorAtPoint(anchorPoint).WorkArea,
                cursorOffsetPx);

        public ScreenPoint CalculateCenteredWindowPosition(
            ScreenPoint referencePoint,
            int windowWidthPx,
            int windowHeightPx) =>
            WindowHelperService.CenterPositionInWorkArea(
                windowWidthPx,
                windowHeightPx,
                GetMonitorAtPoint(referencePoint).WorkArea);

        public double GetDpiScaleForWindow(nint windowHandle) => 1.0;
        public void ConfigureNoActivateOverlayWindow(nint windowHandle) { }
        public void ConfigurePopupToolWindow(nint windowHandle, bool hideFromTaskbar = true) { }
        public void SetWindowTopMost(nint windowHandle, bool topMost) { }
        public void MoveAndResizeWindow(nint windowHandle, int x, int y, int width, int height, bool activate = false) { }
        public void ShowWindowNoActivate(nint windowHandle) { }
        public void ForceForegroundWindow(nint windowHandle) { }
    }
}
