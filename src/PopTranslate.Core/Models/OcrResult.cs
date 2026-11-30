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

public sealed record OcrLanguagePackInfo(
    string LanguageTag,
    string DisplayName,
    LanguageCode MappedLanguage);
