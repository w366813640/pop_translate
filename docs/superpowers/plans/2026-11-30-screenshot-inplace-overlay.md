# Screenshot In-Place Translation Overlay Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans.

**Goal:** Deliver an end-to-end Screenshot In-Place Translation Overlay for PopTranslate that pins a borderless, non-activating translated screenshot over the captured screen region while synchronizing language switches, positioning, and lifecycle with the companion translation popup.

**Architecture:** The pipeline splits cleanly across four decoupled layers: (1) `PopTranslate.Core` + `PopTranslate.Win32.Ocr` extract pixel-space OCR line boxes, resolve hybrid Vision LLM + local Windows OCR regions, group lines into semantic prose blocks, and translate all blocks in a single delimited batch request; (2) `ScreenshotOverlayBackdropProcessor` performs pure-memory BGRA32 perimeter color sampling, WCAG contrast selection, adaptive font/overflow solving, and separable box-blur + tint glyph erasure alongside 4-way non-overlapping popup placement; (3) `OcrConfig`, `OcrSettingsPage`, `TranslationPopupViewModel`, and `TranslationPopupWindow` expose user settings and bidirectional popup-overlay lifecycle/language synchronization; (4) `ScreenshotTranslationOverlayWindow` and `AppCoordinator` render the non-activating WinUI/Win32 overlay with progressive loading, peek-original, copy-image, and synchronized dismissal.

**Tech Stack:** .NET 10 (`net10.0-windows10.0.26100.0`), WinUI 3 (Windows App SDK), Win32 / CsWin32 (`WS_EX_NOACTIVATE`, Per-Monitor V2 DPI), `Windows.Media.Ocr`, `Microsoft.Extensions.DependencyInjection`, CommunityToolkit.Mvvm, xUnit 2.9.

---

## 1. File Structure Map

| Track | File Path | Action | Responsibility |
|-------|-----------|--------|----------------|
| Track 1 (OCR Core) | `docs/superpowers/plans/2026-11-30-screenshot-inplace-overlay.md` | Create | Full architecture & vertical-slice TDD implementation plan |
| Track 1 (OCR Core) | `src/PopTranslate.Core/Models/OcrResult.cs` | Modify | Add `OcrTextRegion`, `TranslatedOverlayBlock`, and optional trailing `Regions` on `OcrResult` |
| Track 1 (OCR Core) | `src/PopTranslate.Core/Ocr/OcrBlockGrouper.cs` | Create | Deterministic reading-order sort and prose paragraph block merger (CJK/Latin aware) |
| Track 1 (OCR Core) | `src/PopTranslate.Core/Contracts/IScreenshotOverlayTranslationService.cs` | Create | `OverlayTranslationResult` record and `IScreenshotOverlayTranslationService` contract |
| Track 1 (OCR Core) | `src/PopTranslate.Core/Ocr/ScreenshotOverlayTranslationService.cs` | Create | Block grouping, inset full-image fallback, single-block & single-RPC delimited batch translation with resilient marker/paragraph unpacking |
| Track 1 (OCR Core) | `src/PopTranslate.Core/DependencyInjection/CoreServiceCollectionExtensions.cs` | Modify | Register `IScreenshotOverlayTranslationService` singleton |
| Track 1 (OCR Core) | `src/PopTranslate.Core/Contracts/IOcrOrchestrator.cs` | Modify | Add `ResolveOverlayRegionsAsync` with safe default interface implementation |
| Track 1 (OCR Core) | `src/PopTranslate.Core/Ocr/OcrOrchestrator.cs` | Modify | Hybrid region resolution (reuse `primaryResult.Regions` or run local `WindowsNative` geometry pass when Vision LLM is active) |
| Track 1 (OCR Core) | `src/PopTranslate.Win32/Ocr/WindowsOcrProvider.cs` | Modify | Union word `BoundingRect` per line, compensate `SoftwareBitmap` downscaling, clamp to image bounds, populate `OcrResult.Regions` |
| Track 1 Tests | `tests/PopTranslate.Tests/Core/OcrBlockGrouperTests.cs` | Create | Unit tests for prose merging, CJK/Latin joining, column/table/button/heading separation |
| Track 1 Tests | `tests/PopTranslate.Tests/Core/ScreenshotOverlayTranslationServiceTests.cs` | Create | Unit tests for single-RPC delimited batching, mutated/stripped marker recovery, Vision LLM inset fallback |
| Track 1 Tests | `tests/PopTranslate.Tests/Core/OcrOrchestratorTests.cs` | Modify | Tests for `ResolveOverlayRegionsAsync` direct reuse, Vision LLM -> Windows OCR hybrid fallback, and graceful failure |
| Track 1 Tests | `tests/PopTranslate.Tests/Win32/WindowsOcrProviderTests.cs` | Modify | End-to-end GDI bitmap OCR region extraction, bounds clamping, and downscale coordinate compensation tests |
| Track 2 (Backdrop & Win32) | `src/PopTranslate.Win32/Screenshot/ScreenshotOverlayBackdropProcessor.cs` | Create | Pure-memory BGRA32 perimeter sampling, WCAG ink contrast, font-size/margin overflow solver, separable box blur + rounded alpha-tint erasure |
| Track 2 (Backdrop & Win32) | `src/PopTranslate.Core/Contracts/IWindowHelperService.cs` | Modify | Add `CalculatePopupPositionAvoidingBounds` with non-breaking default implementation |
| Track 2 (Backdrop & Win32) | `src/PopTranslate.Win32/Windowing/WindowHelperService.cs` | Modify | Deterministic 4-way (`Right -> Left -> Below -> Above -> BottomRight`) monitor work-area avoidance |
| Track 2 Tests | `tests/PopTranslate.Tests/Win32/ScreenshotOverlayBackdropProcessorTests.cs` | Create | Headless pixel tests for light/dark contrast, overflow shrinking/truncation, and glyph blur erasure |
| Track 2 Tests | `tests/PopTranslate.Tests/Win32/PopupAvoidancePositioningTests.cs` | Create | Unit tests for all 4 placement directions and near-fullscreen bottom-right fallback |
| Track 3 (Settings & Popup Sync) | `src/PopTranslate.Core/Models/OcrConfig.cs` | Modify | Persist `EnableScreenshotOverlay` (`true` by default) and copy in `Clone()` |
| Track 3 (Settings & Popup Sync) | `src/PopTranslate.App/ViewModels/OcrSettingsViewModel.cs` | Modify | Bindable `EnableScreenshotOverlay` with dirty tracking and debounced auto-save |
| Track 3 (Settings & Popup Sync) | `src/PopTranslate.App/Pages/OcrSettingsPage.xaml` | Modify | Fluent `ToggleSwitch` card row (`截图翻译时在原位覆盖译文`) |
| Track 3 (Settings & Popup Sync) | `src/PopTranslate.App/ViewModels/TranslationPopupViewModel.cs` | Modify | Raise `OcrLanguageSelectionChanged` and `OcrContextCleared` lifecycle events |
| Track 3 (Settings & Popup Sync) | `src/PopTranslate.App/Windows/TranslationPopupWindow.xaml.cs` | Modify | Companion window focus guard (`IsCompanionWindowHandle` / `IsCompanionOverlayInteractiveOrFocused`) and `ShowPopupAvoidingBounds` |
| Track 3 Tests | `tests/PopTranslate.Tests/Integration/ScreenshotOverlaySettingsAndPopupSyncTests.cs` | Create | Integration tests for config serialization, ViewModel auto-save, OCR events, and popup avoidance |
| Track 4 (Overlay UI & Coordinator) | `src/PopTranslate.App/Windows/ScreenshotTranslationOverlayWindow.xaml` | Create | Borderless overlay canvas, original/composited `Image` layers, translated text blocks + tooltips, hover mini-toolbar |
| Track 4 (Overlay UI & Coordinator) | `src/PopTranslate.App/Windows/ScreenshotTranslationOverlayWindow.xaml.cs` | Create | `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW` subclass, physical-pixel `MoveAndResize`, peek-original, copy composited PNG, drag & Esc/Close |
| Track 4 (Overlay UI & Coordinator) | `src/PopTranslate.App/Services/AppCoordinator.cs` | Modify | Coordinate simultaneous overlay + side-by-side popup on screenshot capture, language re-translation, and synchronized teardown |

---

## 2. End-to-End Architecture Flow

```mermaid
sequenceDiagram
    participant User
    participant Capture as ScreenshotCaptureWindow
    participant Coord as AppCoordinator
    participant Overlay as ScreenshotTranslationOverlayWindow
    participant Popup as TranslationPopupWindow
    participant Ocr as IOcrOrchestrator
    participant Batch as IScreenshotOverlayTranslationService
    participant Backdrop as ScreenshotOverlayBackdropProcessor

    User->>Capture: Select screen region (Ctrl+Alt+S)
    Capture-->>Coord: CapturedScreenshot (PngBytes + RawBgraBytes + CaptureBounds)
    Coord->>Overlay: ShowImmediateCapture(screenshot, shimmer=true) at CaptureBounds
    Coord->>Popup: ShowPopupAvoidingBounds(CaptureBounds)
    Coord->>Ocr: RecognizeAsync(ocrImage)
    Ocr-->>Coord: OcrResult (Text + optional Regions)
    par Companion Popup Stream
        Coord->>Popup: TranslateTextAsync(ocrResult.Text, isFromOcr: true)
    and In-Place Overlay Pipeline
        Coord->>Ocr: ResolveOverlayRegionsAsync(ocrImage, ocrResult)
        Ocr-->>Coord: IReadOnlyList<OcrTextRegion>
        Coord->>Batch: TranslateBlocksAsync(regions, ocrResult.Text, imageBounds, srcLang, tgtLang)
        Batch-->>Coord: OverlayTranslationResult (TranslatedOverlayBlock[])
        Coord->>Backdrop: Process(bgraBytes, width, height, dpiScale, blockInputs)
        Backdrop-->>Coord: ProcessedOverlayBackdrop (CompositedBgraBytes + BlockVisualLayouts)
        Coord->>Overlay: RenderTranslatedBackdrop(processedBackdrop)
    end
```

---

## 3. Bite-Sized Vertical-Slice TDD Tasks

### Task 1: OCR Region Models & Backward-Compatible `OcrResult`
- **Files:** `src/PopTranslate.Core/Models/OcrResult.cs`, `tests/PopTranslate.Tests/Core/OcrOrchestratorTests.cs`
- **Step 1 (RED):** Write a test constructing `OcrTextRegion`, `TranslatedOverlayBlock`, and `OcrResult` both with 6 positional arguments (legacy callers) and 7 arguments (`Regions`). Run `dotnet test --filter OcrOrchestratorTests` and confirm compile failure.
- **Step 2 (GREEN):** Update `src/PopTranslate.Core/Models/OcrResult.cs`:
  ```csharp
  namespace PopTranslate.Core.Models;

  public sealed record OcrTextRegion(
      string Text,
      ScreenRect Bounds);

  public sealed record TranslatedOverlayBlock(
      string SourceText,
      string TranslatedText,
      ScreenRect Bounds);

  public sealed record OcrResult(
      bool IsSuccess,
      string Text,
      LanguageCode? DetectedLanguage,
      OcrProviderKind ProviderKind,
      string? ErrorMessage,
      TimeSpan Elapsed,
      IReadOnlyList<OcrTextRegion>? Regions = null);
  ```
- **Step 3 (Verify GREEN):** Run `dotnet test --filter OcrOrchestratorTests` -> 0 errors, all tests pass.

### Task 2: Pixel-Accurate Line Region Extraction in `WindowsOcrProvider`
- **Files:** `src/PopTranslate.Win32/Ocr/WindowsOcrProvider.cs`, `tests/PopTranslate.Tests/Win32/WindowsOcrProviderTests.cs`
- **Step 1 (RED):** Add tests in `WindowsOcrProviderTests` rendering two distinct text lines onto a BGRA32 bitmap and onto an oversized bitmap (`> OcrEngine.MaxImageDimension`), asserting `result.Regions` contains non-empty `OcrTextRegion` items whose `Bounds` match the rendered line coordinates in original image pixels and are clamped within `[0, PixelWidth] x [0, PixelHeight]`. Run `dotnet test --filter WindowsOcrProviderTests` -> fails (`result.Regions` is null).
- **Step 2 (GREEN):** In `WindowsOcrProvider`:
  - Track `(SoftwareBitmap Bitmap, int SourceWidth, int SourceHeight)` during decode (supporting downscaling when either PNG or raw BGRA32 exceeds `OcrEngine.MaxImageDimension`).
  - Compute `scaleX = (double)targetWidth / softwareBitmap.PixelWidth` and `scaleY = (double)targetHeight / softwareBitmap.PixelHeight`.
  - Union `word.BoundingRect` across `line.Words` for each non-empty cleaned line, scale back to original pixel space (`Floor` top-left, `Ceiling` bottom-right), clamp within `[0, targetWidth] x [0, targetHeight]`, and populate `Regions` on `CoreOcrResult`.
- **Step 3 (Verify GREEN):** Run `dotnet test --filter WindowsOcrProviderTests` -> all tests pass.

### Task 3: Hybrid Region Resolution in `OcrOrchestrator`
- **Files:** `src/PopTranslate.Core/Contracts/IOcrOrchestrator.cs`, `src/PopTranslate.Core/Ocr/OcrOrchestrator.cs`, `tests/PopTranslate.Tests/Core/OcrOrchestratorTests.cs`
- **Step 1 (RED):** Add tests in `OcrOrchestratorTests` verifying:
  1. `ResolveOverlayRegionsAsync` returns `primaryResult.Regions` immediately without invoking `WindowsNative` when `primaryResult.Regions` is non-empty.
  2. When `primaryResult` comes from `VisionLlm` (`Regions: null`), `ResolveOverlayRegionsAsync` invokes `WindowsNative` to extract pixel regions.
  3. When `WindowsNative` is unregistered, fails, or throws a non-cancellation exception, `ResolveOverlayRegionsAsync` returns `[]` without throwing.
- **Step 2 (GREEN):** Add default interface method on `IOcrOrchestrator` and implement `ResolveOverlayRegionsAsync` in `OcrOrchestrator`:
  ```csharp
  public async Task<IReadOnlyList<OcrTextRegion>> ResolveOverlayRegionsAsync(
      OcrImage image,
      OcrResult primaryResult,
      CancellationToken cancellationToken = default)
  {
      ArgumentNullException.ThrowIfNull(image);
      ArgumentNullException.ThrowIfNull(primaryResult);
      cancellationToken.ThrowIfCancellationRequested();

      if (primaryResult.Regions is { Count: > 0 })
      {
          return primaryResult.Regions;
      }

      if (!_providers.TryGetValue(OcrProviderKind.WindowsNative, out var windowsProvider))
      {
          return Array.Empty<OcrTextRegion>();
      }

      var ocrConfig = _settingsStore.Current.Ocr ?? new OcrConfig();
      try
      {
          var fallbackResult = await windowsProvider
              .RecognizeAsync(image, ocrConfig, cancellationToken)
              .ConfigureAwait(false);
          return fallbackResult is { IsSuccess: true, Regions.Count: > 0 }
              ? fallbackResult.Regions
              : Array.Empty<OcrTextRegion>();
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
          throw;
      }
      catch
      {
          return Array.Empty<OcrTextRegion>();
      }
  }
  ```
- **Step 3 (Verify GREEN):** Run `dotnet test --filter OcrOrchestratorTests` -> all tests pass.

### Task 4: Semantic Paragraph Grouping in `OcrBlockGrouper`
- **Files:** `src/PopTranslate.Core/Ocr/OcrBlockGrouper.cs`, `tests/PopTranslate.Tests/Core/OcrBlockGrouperTests.cs`
- **Step 1 (RED -> GREEN per slice):** Build `OcrBlockGrouper.GroupRegions(IReadOnlyList<OcrTextRegion> lineRegions)` iteratively with vertical-slice tests:
  1. Empty/whitespace/zero-area filtering and top-to-bottom, left-to-right reading order sort.
  2. Multi-line English prose paragraph merging (space-joined, de-hyphenated across line wraps, union `ScreenRect`) and CJK prose paragraph merging (joined without spurious spaces).
  3. Non-merging boundaries: multi-column side-by-side paragraphs, wide vertical paragraph gaps (`> 0.75x` line height), taller headings (`> 35%` height difference), horizontally separated table cells, and stacked short UI buttons/menu labels.
- **Step 2 (Verify GREEN):** Run `dotnet test --filter OcrBlockGrouperTests` -> all tests pass.

### Task 5: Delimited Single-Batch Overlay Translation Service
- **Files:** `src/PopTranslate.Core/Contracts/IScreenshotOverlayTranslationService.cs`, `src/PopTranslate.Core/Ocr/ScreenshotOverlayTranslationService.cs`, `src/PopTranslate.Core/DependencyInjection/CoreServiceCollectionExtensions.cs`, `tests/PopTranslate.Tests/Core/ScreenshotOverlayTranslationServiceTests.cs`
- **Step 1 (RED -> GREEN per slice):**
  1. Inset full-image fallback block (`6px` margin clamped to `>= 1x1`) when `rawRegions` is empty and `fallbackFullText` is non-whitespace; clean failure without RPC when both are empty.
  2. Single grouped block sent directly via `ITranslationOrchestrator.TranslateFirstAvailableAsync` with `ApplyTextPreprocessing: false, IsFromOcr: true`.
  3. Multiple grouped blocks packed into ONE `TranslateFirstAvailableAsync` request using `[[#0]]`, `[[#1]]`, ... markers, unpacked via resilient regex (`\[\s*\[\s*[#＃]?\s*([0-9０-９]+)\s*\]\s*\]`, fullwidth brackets, `[#0]`, leading-block recovery) plus blank-line/line/proportional fallback so 100% of blocks map 1-to-1 back to `TranslatedOverlayBlock`.
  4. DI registration in `AddPopTranslateCore()`.
- **Step 2 (Verify GREEN):** Run `dotnet test --filter ScreenshotOverlayTranslationServiceTests` -> all tests pass.

### Task 6: Adaptive BGRA32 Backdrop Processor & 4-Way Popup Avoidance (Track 2)
- **Files:** `src/PopTranslate.Win32/Screenshot/ScreenshotOverlayBackdropProcessor.cs`, `src/PopTranslate.Core/Contracts/IWindowHelperService.cs`, `src/PopTranslate.Win32/Windowing/WindowHelperService.cs`
- **Verification:** `dotnet test --filter "ScreenshotOverlayBackdropProcessorTests|PopupAvoidancePositioningTests"` verifies median perimeter background color sampling, WCAG luminance dark/light ink (`0.45` threshold), CJK/ASCII overflow font scaling down to `10.5` DIPs + non-colliding margin expansion, 2-pass separable box blur + `232` alpha rounded tint erasure, and `Right -> Left -> Below -> Above -> BottomRight` popup placement.

### Task 7: Settings Persistence, Companion Popup Sync & Overlay Window (Tracks 3 & 4)
- **Files:** `OcrConfig.cs`, `OcrSettingsViewModel.cs`, `OcrSettingsPage.xaml`, `TranslationPopupViewModel.cs`, `TranslationPopupWindow.xaml.cs`, `ScreenshotTranslationOverlayWindow.xaml(.cs)`, `AppCoordinator.cs`
- **Verification:** `dotnet test` across the entire `PopTranslate.sln` passes with 0 errors.
