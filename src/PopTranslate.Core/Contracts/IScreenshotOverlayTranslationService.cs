using PopTranslate.Core.Models;
using PopTranslate.Core.Ocr;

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

    OverlayTranslationResult MapTranslatedTextToBlocks(
        IReadOnlyList<OcrTextRegion> rawRegions,
        string? fallbackFullText,
        ScreenRect imagePixelBounds,
        string translatedText,
        string? providerDisplayName,
        LanguageCode? detectedSourceLanguage,
        LanguageCode targetLanguage) =>
        ScreenshotOverlayTranslationService.MapTranslatedTextToBlocksCore(
            rawRegions,
            fallbackFullText,
            imagePixelBounds,
            translatedText,
            providerDisplayName,
            detectedSourceLanguage,
            targetLanguage);
}
