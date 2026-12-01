using System.Text;
using System.Text.RegularExpressions;
using PopTranslate.Core.Contracts;
using PopTranslate.Core.Models;
using PopTranslate.Core.Translation;

namespace PopTranslate.Core.Ocr;

public sealed partial class ScreenshotOverlayTranslationService : IScreenshotOverlayTranslationService
{
    private const int FallbackInsetPixels = 6;

    private readonly ITranslationOrchestrator _translationOrchestrator;

    public ScreenshotOverlayTranslationService(ITranslationOrchestrator translationOrchestrator)
    {
        _translationOrchestrator = translationOrchestrator ?? throw new ArgumentNullException(nameof(translationOrchestrator));
    }

    public async Task<OverlayTranslationResult> TranslateBlocksAsync(
        IReadOnlyList<OcrTextRegion> rawRegions,
        string? fallbackFullText,
        ScreenRect imagePixelBounds,
        LanguageCode sourceLanguage,
        LanguageCode targetLanguage,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var groupedBlocks = OcrBlockGrouper.GroupRegions(rawRegions ?? Array.Empty<OcrTextRegion>());
        if (groupedBlocks.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(fallbackFullText))
            {
                return new OverlayTranslationResult(
                    IsSuccess: false,
                    Blocks: Array.Empty<TranslatedOverlayBlock>(),
                    ProviderDisplayName: null,
                    DetectedSourceLanguage: null,
                    TargetLanguage: targetLanguage,
                    ErrorMessage: "未在截图区域中识别到可翻译的文本块。");
            }

            groupedBlocks =
            [
                new OcrTextRegion(
                    fallbackFullText.Trim(),
                    CreateInsetFallbackBounds(imagePixelBounds)),
            ];
        }

        if (groupedBlocks.Count == 1)
        {
            var single = groupedBlocks[0];
            var prevOverlayMode = OpenAiStreamHelper.OverlayTranslationMode.Value;
            OpenAiStreamHelper.OverlayTranslationMode.Value = OverlayTranslationPromptMode.SingleBlock;
            TranslationResult singleResult;
            try
            {
                singleResult = await _translationOrchestrator.TranslateFirstAvailableAsync(
                    new TranslationRequest(
                        Text: single.Text,
                        SourceLanguage: sourceLanguage,
                        TargetLanguage: targetLanguage,
                        ApplyTextPreprocessing: false,
                        IsFromOcr: true),
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                OpenAiStreamHelper.OverlayTranslationMode.Value = prevOverlayMode;
            }

            if (!singleResult.IsSuccess || string.IsNullOrWhiteSpace(singleResult.TranslatedText))
            {
                return new OverlayTranslationResult(
                    IsSuccess: false,
                    Blocks: Array.Empty<TranslatedOverlayBlock>(),
                    ProviderDisplayName: singleResult.ProviderDisplayName,
                    DetectedSourceLanguage: singleResult.DetectedSourceLanguage,
                    TargetLanguage: singleResult.TargetLanguage,
                    ErrorMessage: singleResult.ErrorMessage ?? "翻译服务未返回有效译文。");
            }

            return new OverlayTranslationResult(
                IsSuccess: true,
                Blocks:
                [
                    new TranslatedOverlayBlock(
                        SourceText: single.Text,
                        TranslatedText: singleResult.TranslatedText.Trim(),
                        Bounds: single.Bounds),
                ],
                ProviderDisplayName: singleResult.ProviderDisplayName,
                DetectedSourceLanguage: singleResult.DetectedSourceLanguage,
                TargetLanguage: singleResult.TargetLanguage);
        }

        var packedPayload = PackBatchBlocks(groupedBlocks);
        var prevBatchOverlayMode = OpenAiStreamHelper.OverlayTranslationMode.Value;
        OpenAiStreamHelper.OverlayTranslationMode.Value = OverlayTranslationPromptMode.MultiBlockMarkers;
        TranslationResult batchResult;
        try
        {
            batchResult = await _translationOrchestrator.TranslateFirstAvailableAsync(
                new TranslationRequest(
                    Text: packedPayload,
                    SourceLanguage: sourceLanguage,
                    TargetLanguage: targetLanguage,
                    ApplyTextPreprocessing: false,
                    IsFromOcr: true),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            OpenAiStreamHelper.OverlayTranslationMode.Value = prevBatchOverlayMode;
        }

        if (!batchResult.IsSuccess || string.IsNullOrWhiteSpace(batchResult.TranslatedText))
        {
            return new OverlayTranslationResult(
                IsSuccess: false,
                Blocks: Array.Empty<TranslatedOverlayBlock>(),
                ProviderDisplayName: batchResult.ProviderDisplayName,
                DetectedSourceLanguage: batchResult.DetectedSourceLanguage,
                TargetLanguage: batchResult.TargetLanguage,
                ErrorMessage: batchResult.ErrorMessage ?? "翻译服务未返回有效批量译文。");
        }

        var unpackedTexts = UnpackBatchBlocks(batchResult.TranslatedText, groupedBlocks);
        var translatedBlocks = new List<TranslatedOverlayBlock>(groupedBlocks.Count);
        for (var i = 0; i < groupedBlocks.Count; i++)
        {
            translatedBlocks.Add(new TranslatedOverlayBlock(
                SourceText: groupedBlocks[i].Text,
                TranslatedText: unpackedTexts[i],
                Bounds: groupedBlocks[i].Bounds));
        }

        return new OverlayTranslationResult(
            IsSuccess: true,
            Blocks: translatedBlocks,
            ProviderDisplayName: batchResult.ProviderDisplayName,
            DetectedSourceLanguage: batchResult.DetectedSourceLanguage,
            TargetLanguage: batchResult.TargetLanguage);
    }

    public OverlayTranslationResult MapTranslatedTextToBlocks(
        IReadOnlyList<OcrTextRegion> rawRegions,
        string? fallbackFullText,
        ScreenRect imagePixelBounds,
        string translatedText,
        string? providerDisplayName,
        LanguageCode? detectedSourceLanguage,
        LanguageCode targetLanguage) =>
        MapTranslatedTextToBlocksCore(
            rawRegions,
            fallbackFullText,
            imagePixelBounds,
            translatedText,
            providerDisplayName,
            detectedSourceLanguage,
            targetLanguage);

    internal static OverlayTranslationResult MapTranslatedTextToBlocksCore(
        IReadOnlyList<OcrTextRegion> rawRegions,
        string? fallbackFullText,
        ScreenRect imagePixelBounds,
        string translatedText,
        string? providerDisplayName,
        LanguageCode? detectedSourceLanguage,
        LanguageCode targetLanguage)
    {
        var groupedBlocks = OcrBlockGrouper.GroupRegions(rawRegions ?? Array.Empty<OcrTextRegion>());
        if (groupedBlocks.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(fallbackFullText))
            {
                return new OverlayTranslationResult(
                    IsSuccess: false,
                    Blocks: Array.Empty<TranslatedOverlayBlock>(),
                    ProviderDisplayName: providerDisplayName,
                    DetectedSourceLanguage: detectedSourceLanguage,
                    TargetLanguage: targetLanguage,
                    ErrorMessage: "未在截图区域中识别到可翻译的文本块。");
            }

            groupedBlocks =
            [
                new OcrTextRegion(
                    fallbackFullText.Trim(),
                    CreateInsetFallbackBounds(imagePixelBounds)),
            ];
        }

        if (string.IsNullOrWhiteSpace(translatedText))
        {
            return new OverlayTranslationResult(
                IsSuccess: false,
                Blocks: Array.Empty<TranslatedOverlayBlock>(),
                ProviderDisplayName: providerDisplayName,
                DetectedSourceLanguage: detectedSourceLanguage,
                TargetLanguage: targetLanguage,
                ErrorMessage: "翻译服务未返回有效译文。");
        }

        if (groupedBlocks.Count == 1)
        {
            var single = groupedBlocks[0];
            var mappedSingleText = WordLookupClassifier.IsDictionaryLookupCandidate(single.Text)
                ? ExtractConciseDictionaryGlossOrTrim(translatedText)
                : translatedText.Trim();

            return new OverlayTranslationResult(
                IsSuccess: true,
                Blocks:
                [
                    new TranslatedOverlayBlock(
                        SourceText: single.Text,
                        TranslatedText: mappedSingleText,
                        Bounds: single.Bounds),
                ],
                ProviderDisplayName: providerDisplayName,
                DetectedSourceLanguage: detectedSourceLanguage,
                TargetLanguage: targetLanguage);
        }

        var unpackedTexts = UnpackBatchBlocks(translatedText, groupedBlocks);
        var mappedBlocks = new List<TranslatedOverlayBlock>(groupedBlocks.Count);
        for (var i = 0; i < groupedBlocks.Count; i++)
        {
            mappedBlocks.Add(new TranslatedOverlayBlock(
                SourceText: groupedBlocks[i].Text,
                TranslatedText: unpackedTexts[i],
                Bounds: groupedBlocks[i].Bounds));
        }

        return new OverlayTranslationResult(
            IsSuccess: true,
            Blocks: mappedBlocks,
            ProviderDisplayName: providerDisplayName,
            DetectedSourceLanguage: detectedSourceLanguage,
            TargetLanguage: targetLanguage);
    }

    internal static string ExtractConciseDictionaryGlossOrTrim(string translatedText)
    {
        var trimmed = translatedText.Trim();
        if (!trimmed.Contains('\n', StringComparison.Ordinal) &&
            !trimmed.Contains('\r', StringComparison.Ordinal))
        {
            return trimmed;
        }

        var normalized = trimmed
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var rawLines = normalized
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        if (rawLines.Count <= 1 || !IsLikelyDictionaryEntry(normalized, rawLines))
        {
            return trimmed;
        }

        // 1. Prefer explicit POS & Meanings / 释义 section.
        for (var i = 0; i < rawLines.Count; i++)
        {
            var headerMatch = DictionaryMeaningsHeaderRegex().Match(rawLines[i]);
            if (!headerMatch.Success)
            {
                continue;
            }

            var inlineBody = headerMatch.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(inlineBody))
            {
                var cleanedInline = CleanDictionaryGlossLine(inlineBody);
                if (!string.IsNullOrWhiteSpace(cleanedInline))
                {
                    return cleanedInline;
                }
            }

            for (var j = i + 1; j < rawLines.Count; j++)
            {
                if (DictionaryOtherSectionHeaderRegex().IsMatch(rawLines[j]))
                {
                    break;
                }

                var cleanedNext = CleanDictionaryGlossLine(rawLines[j]);
                if (!string.IsNullOrWhiteSpace(cleanedNext))
                {
                    return cleanedNext;
                }
            }
        }

        // 2. Fallback: find first POS-prefixed line (e.g., "n. 设置；环境").
        foreach (var line in rawLines)
        {
            if (DictionaryOtherSectionHeaderRegex().IsMatch(line) || IsPurePhoneticsLine(line))
            {
                continue;
            }

            var strippedBullet = StripLeadingBulletAndMarkdown(line);
            if (LeadingPosTagRegex().IsMatch(strippedBullet))
            {
                var cleanedPosLine = CleanDictionaryGlossLine(line);
                if (!string.IsNullOrWhiteSpace(cleanedPosLine))
                {
                    return cleanedPosLine;
                }
            }
        }

        // 3. Final fallback: first non-header, non-phonetics line.
        foreach (var line in rawLines)
        {
            if (DictionaryOtherSectionHeaderRegex().IsMatch(line) || IsPurePhoneticsLine(line))
            {
                continue;
            }

            var cleaned = CleanDictionaryGlossLine(line);
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                return cleaned;
            }
        }

        return CleanDictionaryGlossLine(rawLines[0]);
    }

    private static bool IsLikelyDictionaryEntry(string normalizedText, List<string> lines)
    {
        if (DictionaryKeywordIndicatorRegex().IsMatch(normalizedText))
        {
            return true;
        }

        foreach (var line in lines)
        {
            if (IsPurePhoneticsLine(line))
            {
                return true;
            }

            var stripped = StripLeadingBulletAndMarkdown(line);
            if (LeadingPosTagRegex().IsMatch(stripped))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPurePhoneticsLine(string line) =>
        IpaSlashRegex().IsMatch(line) &&
        (line.Contains("UK", StringComparison.OrdinalIgnoreCase) ||
         line.Contains("US", StringComparison.OrdinalIgnoreCase) ||
         line.TrimEnd().EndsWith('/'));

    private static string StripLeadingBulletAndMarkdown(string line)
    {
        var stripped = LeadingListMarkerRegex().Replace(line.Trim(), string.Empty);
        return MarkdownInlineDecoratorsRegex().Replace(stripped, string.Empty).Trim();
    }

    private static string CleanDictionaryGlossLine(string rawLine)
    {
        var withoutBullet = StripLeadingBulletAndMarkdown(rawLine);
        if (string.IsNullOrWhiteSpace(withoutBullet))
        {
            return string.Empty;
        }

        var withoutPos = LeadingPosTagRegex().Replace(withoutBullet, string.Empty).Trim();
        return string.IsNullOrWhiteSpace(withoutPos) ? withoutBullet : withoutPos;
    }

    internal static ScreenRect CreateInsetFallbackBounds(ScreenRect imagePixelBounds)
    {
        var safeWidth = Math.Max(1, imagePixelBounds.Width);
        var safeHeight = Math.Max(1, imagePixelBounds.Height);

        var insetX = safeWidth > FallbackInsetPixels * 2
            ? FallbackInsetPixels
            : Math.Max(0, (safeWidth - 1) / 2);
        var insetY = safeHeight > FallbackInsetPixels * 2
            ? FallbackInsetPixels
            : Math.Max(0, (safeHeight - 1) / 2);

        var innerWidth = Math.Max(1, safeWidth - (insetX * 2));
        var innerHeight = Math.Max(1, safeHeight - (insetY * 2));

        return new ScreenRect(
            imagePixelBounds.X + insetX,
            imagePixelBounds.Y + insetY,
            innerWidth,
            innerHeight);
    }

    internal static string PackBatchBlocks(IReadOnlyList<OcrTextRegion> blocks)
    {
        var sb = new StringBuilder(blocks.Count * 48);
        for (var i = 0; i < blocks.Count; i++)
        {
            if (i > 0)
            {
                sb.Append("\n\n");
            }

            sb.Append("[[#");
            sb.Append(i);
            sb.Append("]]\n");
            sb.Append(blocks[i].Text);
        }

        return sb.ToString();
    }

    internal static IReadOnlyList<string> UnpackBatchBlocks(
        string rawTranslatedText,
        IReadOnlyList<OcrTextRegion> blocks)
    {
        var normalized = rawTranslatedText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        string?[]? partialMapped = null;
        var matches = BatchMarkerRegex().Matches(normalized);
        if (matches.Count > 0)
        {
            var mapped = new string?[blocks.Count];
            var leadingSegment = matches[0].Index > 0
                ? normalized[..matches[0].Index].Trim()
                : string.Empty;

            for (var m = 0; m < matches.Count; m++)
            {
                var match = matches[m];
                if (!TryParseMarkerIndex(match, out var blockIndex) ||
                    blockIndex < 0 ||
                    blockIndex >= blocks.Count)
                {
                    continue;
                }

                var start = match.Index + match.Length;
                var end = m + 1 < matches.Count ? matches[m + 1].Index : normalized.Length;
                var segment = normalized[start..end].Trim();
                if (string.IsNullOrWhiteSpace(segment))
                {
                    continue;
                }

                mapped[blockIndex] = string.IsNullOrEmpty(mapped[blockIndex])
                    ? segment
                    : $"{mapped[blockIndex]}\n{segment}";
            }

            if (string.IsNullOrWhiteSpace(mapped[0]) && !string.IsNullOrWhiteSpace(leadingSegment))
            {
                mapped[0] = leadingSegment;
            }

            var allPresent = true;
            for (var i = 0; i < mapped.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(mapped[i]))
                {
                    allPresent = false;
                    break;
                }
            }

            if (allPresent)
            {
                return mapped!;
            }

            partialMapped = mapped;
        }

        var cleaned = BatchMarkerRegex().Replace(normalized, string.Empty).Trim();

        // Fallback 1: double-newline paragraph split
        var paragraphs = BlankLineSplitRegex()
            .Split(cleaned)
            .Select(static s => s.Trim())
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        if (paragraphs.Count == blocks.Count)
        {
            return paragraphs;
        }

        // Fallback 2: single-newline split
        var lines = cleaned
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        if (lines.Count == blocks.Count)
        {
            return lines;
        }

        // Fallback 3: merge partial marker hits with proportional segment distribution so 1-to-1 length is guaranteed.
        var output = new string[blocks.Count];
        if (partialMapped is not null)
        {
            for (var i = 0; i < blocks.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(partialMapped[i]))
                {
                    output[i] = partialMapped[i]!;
                }
            }
        }

        var fallbackSegments = paragraphs.Count > 1 ? paragraphs : lines;
        DistributeRemainingSegments(output, fallbackSegments, cleaned, blocks);
        return output;
    }

    private static void DistributeRemainingSegments(
        string[] output,
        List<string> candidateSegments,
        string fullCleanedText,
        IReadOnlyList<OcrTextRegion> blocks)
    {
        var missingIndices = new List<int>(blocks.Count);
        for (var i = 0; i < output.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(output[i]))
            {
                missingIndices.Add(i);
            }
        }

        if (missingIndices.Count == 0)
        {
            return;
        }

        if (candidateSegments.Count >= missingIndices.Count && missingIndices.Count == blocks.Count)
        {
            // Group surplus segments proportionally across blocks.Count buckets.
            var totalSegs = candidateSegments.Count;
            for (var b = 0; b < blocks.Count; b++)
            {
                var startIdx = (b * totalSegs) / blocks.Count;
                var endIdx = ((b + 1) * totalSegs) / blocks.Count;
                if (endIdx <= startIdx)
                {
                    endIdx = Math.Min(totalSegs, startIdx + 1);
                }

                output[b] = string.Join('\n', candidateSegments.GetRange(startIdx, endIdx - startIdx));
            }

            return;
        }

        // Proportional character-slice distribution across missing blocks.
        var pool = string.IsNullOrWhiteSpace(fullCleanedText) ? string.Empty : fullCleanedText;
        var totalWeight = 0;
        foreach (var idx in missingIndices)
        {
            totalWeight += Math.Max(1, blocks[idx].Text.Length);
        }

        var cursor = 0;
        var consumedWeight = 0;
        for (var k = 0; k < missingIndices.Count; k++)
        {
            var blockIdx = missingIndices[k];
            consumedWeight += Math.Max(1, blocks[blockIdx].Text.Length);
            var targetEnd = k == missingIndices.Count - 1
                ? pool.Length
                : Math.Clamp((int)Math.Round((double)pool.Length * consumedWeight / totalWeight), cursor, pool.Length);

            var slice = cursor < targetEnd ? pool[cursor..targetEnd].Trim() : string.Empty;
            output[blockIdx] = !string.IsNullOrWhiteSpace(slice) ? slice : blocks[blockIdx].Text;
            cursor = targetEnd;
        }
    }

    private static bool TryParseMarkerIndex(Match match, out int index)
    {
        index = -1;
        var rawDigits = match.Groups[1].Success
            ? match.Groups[1].Value
            : match.Groups[2].Success
                ? match.Groups[2].Value
                : match.Groups[3].Value;

        if (string.IsNullOrEmpty(rawDigits))
        {
            return false;
        }

        var value = 0;
        foreach (var ch in rawDigits)
        {
            var digit = ch switch
            {
                >= '0' and <= '9' => ch - '0',
                >= '\uFF10' and <= '\uFF19' => ch - '\uFF10',
                _ => -1,
            };

            if (digit < 0 || value > (int.MaxValue - digit) / 10)
            {
                return false;
            }

            value = (value * 10) + digit;
        }

        index = value;
        return true;
    }

    [GeneratedRegex(
        @"(?:\[\s*\[\s*[#＃]?\s*([0-9０-９]+)\s*\]\s*\]|[【［]\s*[【［]?\s*[#＃]?\s*([0-9０-９]+)\s*[】］]?\s*[】］]|\[\s*[#＃]\s*([0-9０-９]+)\s*\])",
        RegexOptions.CultureInvariant)]
    private static partial Regex BatchMarkerRegex();

    [GeneratedRegex(@"\n\s*\n+", RegexOptions.CultureInvariant)]
    private static partial Regex BlankLineSplitRegex();

    [GeneratedRegex(
        @"(?:Phonetics|POS\s*(?:&|and)\s*Meanings?|Inflections|Examples|音标|词性|释义|词义|变形|例句)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DictionaryKeywordIndicatorRegex();

    [GeneratedRegex(
        @"^(?:\d+[\.\)]\s*)?(?:[-*•]\s*)?[\*_`~]{0,3}(?:POS\s*(?:&|and)\s*Meanings?|Meanings?|Definitions?|词性(?:与|及)?释义|释义|词义)[\*_`~]{0,3}\s*[:：]\s*(.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DictionaryMeaningsHeaderRegex();

    [GeneratedRegex(
        @"^(?:(?:\d+[\.\)]\s*)?(?:[-*•]\s*)?[\*_`~]{0,3}(?:Phonetics?|Pronunciation|Inflections?|Word\s*Forms?|Examples?|音标|读音|发音|词形变化|变形|例句)[\*_`~]{0,3}\s*[:：]?|\d+[\.\)]\s+\*\*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DictionaryOtherSectionHeaderRegex();

    [GeneratedRegex(@"^(?:\d+[\.\)]\s+|[-*•▪]\s+)+", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingListMarkerRegex();

    [GeneratedRegex(@"(\*\*|__|`|~~)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownInlineDecoratorsRegex();

    [GeneratedRegex(
        @"^(?:(?:n|v|vt|vi|v\.t|v\.i|adj|adv|prep|conj|pron|interj|int|art|num|det|aux|phr|idiom|pl)\.(?:\s*(?:/|&|,)\s*(?:n|v|vt|vi|adj|adv|prep|conj|pron|phr|idiom)\.)*|(?:idiom|noun|verb|adjective|adverb)(?=\s|[:：]))\s*[:：]?\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingPosTagRegex();

    [GeneratedRegex(@"/[^/\r\n]{1,40}/", RegexOptions.CultureInvariant)]
    private static partial Regex IpaSlashRegex();
}
