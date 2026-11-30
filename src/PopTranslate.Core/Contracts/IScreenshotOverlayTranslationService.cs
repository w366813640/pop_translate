using PopTranslate.Core.Models;

namespace PopTranslate.Core.Contracts;

public sealed record OverlayTranslationResult(
    bool IsSuccess,
    IReadOnlyList<TranslatedOverlayBlock> Blocks,
    string? ProviderDisplayName,
    LanguageCode? DetectedSourceLanguage,
    LanguageCode TargetLanguage,
    string? ErrorMessage = null);

public interface IScreenshotOverlayTranslationService
{
    Task<OverlayTranslationResult> TranslateBlocksAsync(
        IReadOnlyList<OcrTextRegion> rawRegions,
        string? fallbackFullText,
        ScreenRect imagePixelBounds,
        LanguageCode sourceLanguage,
        LanguageCode targetLanguage,
        CancellationToken cancellationToken = default);
}
