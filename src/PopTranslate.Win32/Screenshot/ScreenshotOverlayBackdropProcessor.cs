using System.Buffers;
using PopTranslate.Core.Models;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace PopTranslate.Win32.Screenshot;

public sealed record OverlayBlockInput(ScreenRect PixelBounds, string SourceText, string TranslatedText);

public sealed record OverlayBlockVisualLayout(
    ScreenRect OriginalPixelBounds,
    ScreenRect MaskPixelBounds,
    string TranslatedText,
    byte BackgroundR,
    byte BackgroundG,
    byte BackgroundB,
    byte BackgroundAlpha,
    byte ForegroundR,
    byte ForegroundG,
    byte ForegroundB,
    double OptimalFontSizeDips,
    bool IsTruncated);

public sealed record ProcessedOverlayBackdrop(
    byte[] CompositedBgraBytes,
    int PixelWidth,
    int PixelHeight,
    IReadOnlyList<OverlayBlockVisualLayout> Blocks);

public static class ScreenshotOverlayBackdropProcessor
{
    private const byte DefaultBackgroundAlpha = 232;
    private const double LightBackgroundLuminanceThreshold = 0.45;
    private const double MinReadableFontSizeDips = 10.5;
    private const double MaxFontSizeDips = 96.0;
    private const double SingleLineFontHeightRatio = 0.78;
    private const double MultiLineHeightFactor = 1.28;
    private const double FirstLineHeightFactor = 1.22;
    private const double HorizontalBoxPaddingDips = 4.0;
    private const int NeighborMaskSafetyGapPx = 2;
    private const int BlurPaddingPx = 3;
    private const int BoxBlurRadius = 4;
    private const int BoxBlurPasses = 2;
    private const double RoundedCornerRadiusPx = 4.0;
    private const double CornerFalloffWidthPx = 3.5;

    private static readonly (byte R, byte G, byte B) DarkInk = (20, 22, 26);
    private static readonly (byte R, byte G, byte B) LightInk = (246, 248, 252);

    public static ProcessedOverlayBackdrop Process(
        byte[] pngBytes,
        double dpiScale,
        IReadOnlyList<OverlayBlockInput> blocks)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        if (pngBytes.Length == 0)
        {
            throw new ArgumentException("PNG byte buffer must not be empty.", nameof(pngBytes));
        }

        ArgumentNullException.ThrowIfNull(blocks);

        var (bgraBytes, pixelWidth, pixelHeight) = Task.Run(
                () => DecodePngToBgra32Async(pngBytes, CancellationToken.None))
            .GetAwaiter()
            .GetResult();

        return Process(bgraBytes, pixelWidth, pixelHeight, dpiScale, blocks);
    }

    public static async Task<ProcessedOverlayBackdrop> ProcessAsync(
        byte[] pngBytes,
        double dpiScale,
        IReadOnlyList<OverlayBlockInput> blocks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        if (pngBytes.Length == 0)
        {
            throw new ArgumentException("PNG byte buffer must not be empty.", nameof(pngBytes));
        }

        ArgumentNullException.ThrowIfNull(blocks);

        var (bgraBytes, pixelWidth, pixelHeight) = await DecodePngToBgra32Async(pngBytes, cancellationToken)
            .ConfigureAwait(false);

        return Process(bgraBytes, pixelWidth, pixelHeight, dpiScale, blocks);
    }

    public static ProcessedOverlayBackdrop Process(
        ReadOnlySpan<byte> sourceBgraBytes,
        int pixelWidth,
        int pixelHeight,
        double dpiScale,
        IReadOnlyList<OverlayBlockInput> blocks)
    {
        if (pixelWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pixelWidth), "Pixel width must be positive.");
        }

        if (pixelHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pixelHeight), "Pixel height must be positive.");
        }

        ArgumentNullException.ThrowIfNull(blocks);

        var expectedByteCount = checked(pixelWidth * pixelHeight * 4);
        if (sourceBgraBytes.Length < expectedByteCount)
        {
            throw new ArgumentException("Source BGRA32 buffer is smaller than pixelWidth * pixelHeight * 4.", nameof(sourceBgraBytes));
        }

        var safeDpiScale = dpiScale > 0 && double.IsFinite(dpiScale) ? dpiScale : 1.0;

        var composited = new byte[expectedByteCount];
        sourceBgraBytes[..expectedByteCount].CopyTo(composited);

        if (blocks.Count == 0)
        {
            return new ProcessedOverlayBackdrop(composited, pixelWidth, pixelHeight, []);
        }

        var clampedOriginals = new ScreenRect[blocks.Count];
        for (var i = 0; i < blocks.Count; i++)
        {
            clampedOriginals[i] = ClampRectToImage(blocks[i].PixelBounds, pixelWidth, pixelHeight);
        }

        var maxExpandedBounds = ComputeMaxNonCollidingExpansions(
            clampedOriginals,
            pixelWidth,
            pixelHeight,
            safeDpiScale);

        var layouts = new List<OverlayBlockVisualLayout>(blocks.Count);
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var origRect = clampedOriginals[i];
            if (origRect.IsEmpty)
            {
                continue;
            }

            var (bgR, bgG, bgB) = SamplePerimeterBackgroundRgb(
                sourceBgraBytes,
                pixelWidth,
                pixelHeight,
                origRect,
                clampedOriginals,
                i);

            var luminance = ComputeRelativeLuminance(bgR, bgG, bgB);
            var (fgR, fgG, fgB) = luminance > LightBackgroundLuminanceThreshold ? DarkInk : LightInk;

            var translatedText = block.TranslatedText ?? string.Empty;
            var sourceText = block.SourceText ?? string.Empty;

            var (maskRect, optimalFontSizeDips, isTruncated) = SolveBlockLayout(
                origRect,
                maxExpandedBounds[i],
                sourceText,
                translatedText,
                safeDpiScale);

            var layout = new OverlayBlockVisualLayout(
                OriginalPixelBounds: origRect,
                MaskPixelBounds: maskRect,
                TranslatedText: translatedText,
                BackgroundR: bgR,
                BackgroundG: bgG,
                BackgroundB: bgB,
                BackgroundAlpha: DefaultBackgroundAlpha,
                ForegroundR: fgR,
                ForegroundG: fgG,
                ForegroundB: fgB,
                OptimalFontSizeDips: optimalFontSizeDips,
                IsTruncated: isTruncated);

            layouts.Add(layout);

            ApplyBlurAndTintErasure(
                sourceBgraBytes,
                composited,
                pixelWidth,
                pixelHeight,
                layout.MaskPixelBounds,
                layout.BackgroundR,
                layout.BackgroundG,
                layout.BackgroundB,
                layout.BackgroundAlpha);
        }

        return new ProcessedOverlayBackdrop(composited, pixelWidth, pixelHeight, layouts);
    }

    private static ScreenRect[] ComputeMaxNonCollidingExpansions(
        ScreenRect[] originals,
        int pixelWidth,
        int pixelHeight,
        double dpiScale)
    {
        var n = originals.Length;
        var maxLeft = new int[n];
        var maxRight = new int[n];
        var maxTop = new int[n];
        var maxBottom = new int[n];

        for (var i = 0; i < n; i++)
        {
            var r = originals[i];
            if (r.IsEmpty)
            {
                continue;
            }

            var horizCap = Math.Clamp(
                Math.Max((int)Math.Round(44.0 * dpiScale), r.Width / 2),
                (int)Math.Round(16.0 * dpiScale),
                (int)Math.Round(120.0 * dpiScale));

            var vertCap = Math.Clamp(
                Math.Max((int)Math.Round(14.0 * dpiScale), r.Height / 2),
                (int)Math.Round(8.0 * dpiScale),
                (int)Math.Round(48.0 * dpiScale));

            maxLeft[i] = Math.Min(horizCap, r.X);
            maxRight[i] = Math.Min(horizCap, pixelWidth - r.Right);
            maxTop[i] = Math.Min(vertCap, r.Y);
            maxBottom[i] = Math.Min(vertCap, pixelHeight - r.Bottom);
        }

        // 1. Constrain horizontal expansion against horizontally neighboring blocks (vertical ranges overlap).
        for (var i = 0; i < n; i++)
        {
            var a = originals[i];
            if (a.IsEmpty)
            {
                continue;
            }

            for (var j = 0; j < n; j++)
            {
                if (i == j || originals[j].IsEmpty)
                {
                    continue;
                }

                var b = originals[j];
                if (!SpansOverlap(a.Y, a.Bottom, b.Y, b.Bottom))
                {
                    continue;
                }

                if (b.X >= a.Right)
                {
                    var gap = b.X - a.Right;
                    maxRight[i] = Math.Min(maxRight[i], Math.Max(0, (gap - NeighborMaskSafetyGapPx) / 2));
                }
                else if (b.Right <= a.X)
                {
                    var gap = a.X - b.Right;
                    maxLeft[i] = Math.Min(maxLeft[i], Math.Max(0, (gap - NeighborMaskSafetyGapPx) / 2));
                }
                else
                {
                    maxLeft[i] = 0;
                    maxRight[i] = 0;
                }
            }
        }

        // 2. Constrain vertical expansion against blocks whose expanded horizontal spans overlap.
        for (var i = 0; i < n; i++)
        {
            var a = originals[i];
            if (a.IsEmpty)
            {
                continue;
            }

            var aExpLeft = a.X - maxLeft[i];
            var aExpRight = a.Right + maxRight[i];

            for (var j = 0; j < n; j++)
            {
                if (i == j || originals[j].IsEmpty)
                {
                    continue;
                }

                var b = originals[j];
                if (SpansOverlap(a.Y, a.Bottom, b.Y, b.Bottom))
                {
                    continue;
                }

                var bExpLeft = b.X - maxLeft[j];
                var bExpRight = b.Right + maxRight[j];
                if (!SpansOverlap(aExpLeft, aExpRight, bExpLeft, bExpRight))
                {
                    continue;
                }

                if (b.Y >= a.Bottom)
                {
                    var gap = b.Y - a.Bottom;
                    maxBottom[i] = Math.Min(maxBottom[i], Math.Max(0, (gap - NeighborMaskSafetyGapPx) / 2));
                }
                else if (b.Bottom <= a.Y)
                {
                    var gap = a.Y - b.Bottom;
                    maxTop[i] = Math.Min(maxTop[i], Math.Max(0, (gap - NeighborMaskSafetyGapPx) / 2));
                }
            }
        }

        var result = new ScreenRect[n];
        for (var i = 0; i < n; i++)
        {
            var r = originals[i];
            if (r.IsEmpty)
            {
                result[i] = r;
                continue;
            }

            var left = r.X - maxLeft[i];
            var top = r.Y - maxTop[i];
            var right = r.Right + maxRight[i];
            var bottom = r.Bottom + maxBottom[i];
            result[i] = new ScreenRect(left, top, right - left, bottom - top);
        }

        return result;
    }

    private static (ScreenRect MaskBounds, double OptimalFontSizeDips, bool IsTruncated) SolveBlockLayout(
        ScreenRect origRect,
        ScreenRect maxExpandedRect,
        string sourceText,
        string translatedText,
        double dpiScale)
    {
        var origWidthDips = Math.Max(1.0, origRect.Width / dpiScale);
        var origHeightDips = Math.Max(1.0, origRect.Height / dpiScale);
        var initialFontSizeDips = EstimateInitialFontSizeDips(sourceText, origWidthDips, origHeightDips);

        if (string.IsNullOrWhiteSpace(translatedText) ||
            DoesTextFitInBox(translatedText, origWidthDips, origHeightDips, initialFontSizeDips))
        {
            return (origRect, initialFontSizeDips, false);
        }

        // First shrink OptimalFontSizeDips down toward the 10.5 DIP readable floor inside OriginalPixelBounds.
        if (DoesTextFitInBox(translatedText, origWidthDips, origHeightDips, MinReadableFontSizeDips))
        {
            var lo = MinReadableFontSizeDips;
            var hi = initialFontSizeDips;
            for (var iter = 0; iter < 16; iter++)
            {
                var mid = (lo + hi) * 0.5;
                if (DoesTextFitInBox(translatedText, origWidthDips, origHeightDips, mid))
                {
                    lo = mid;
                }
                else
                {
                    hi = mid;
                }
            }

            return (origRect, lo, false);
        }

        // Even at 10.5 DIPs, text overflows OriginalPixelBounds -> expand modestly into available non-colliding margin.
        var maxWidthDips = Math.Max(1.0, maxExpandedRect.Width / dpiScale);
        var maxHeightDips = Math.Max(1.0, maxExpandedRect.Height / dpiScale);

        if (!DoesTextFitInBox(translatedText, maxWidthDips, maxHeightDips, MinReadableFontSizeDips))
        {
            return (maxExpandedRect, MinReadableFontSizeDips, true);
        }

        // Find the smallest modest outward expansion fraction in [0, 1] where the text fits at 10.5 DIPs.
        var tLo = 0.0;
        var tHi = 1.0;
        var chosenRect = maxExpandedRect;
        for (var iter = 0; iter < 14; iter++)
        {
            var tMid = (tLo + tHi) * 0.5;
            var candidate = InterpolateRect(origRect, maxExpandedRect, tMid);
            if (DoesTextFitInBox(
                    translatedText,
                    Math.Max(1.0, candidate.Width / dpiScale),
                    Math.Max(1.0, candidate.Height / dpiScale),
                    MinReadableFontSizeDips))
            {
                chosenRect = candidate;
                tHi = tMid;
            }
            else
            {
                tLo = tMid;
            }
        }

        return (chosenRect, MinReadableFontSizeDips, false);
    }

    private static double EstimateInitialFontSizeDips(
        string sourceText,
        double boxWidthDips,
        double boxHeightDips)
    {
        var explicitLines = CountExplicitLines(sourceText);
        var sourceEm = MeasureStringEmWidth(sourceText);
        var lineCount = Math.Max(1, explicitLines);

        while (lineCount < 24)
        {
            var candidateFont = ComputeFontSizeForLineCount(lineCount, boxHeightDips);
            if (candidateFont <= MinReadableFontSizeDips)
            {
                break;
            }

            var usableWidth = Math.Max(1.0, boxWidthDips - 2.0);
            var maxEmPerLine = usableWidth / candidateFont;
            if (sourceEm <= lineCount * maxEmPerLine * 1.25)
            {
                break;
            }

            lineCount++;
        }

        var estimated = ComputeFontSizeForLineCount(lineCount, boxHeightDips);
        return Math.Clamp(estimated, MinReadableFontSizeDips, MaxFontSizeDips);
    }

    private static double ComputeFontSizeForLineCount(int lineCount, double boxHeightDips) =>
        lineCount <= 1
            ? boxHeightDips * SingleLineFontHeightRatio
            : boxHeightDips / (lineCount * MultiLineHeightFactor);

    private static bool DoesTextFitInBox(
        string text,
        double boxWidthDips,
        double boxHeightDips,
        double fontSizeDips)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var usableWidthDips = Math.Max(boxWidthDips * 0.85, boxWidthDips - HorizontalBoxPaddingDips);
        if (usableWidthDips <= 0.0 || fontSizeDips <= 0.0)
        {
            return false;
        }

        var maxLineEm = usableWidthDips / fontSizeDips;
        if (maxLineEm < 0.6)
        {
            return false;
        }

        var wrappedLines = EstimateWrappedLineCount(text, maxLineEm);
        var requiredHeightDips = wrappedLines <= 1
            ? fontSizeDips * 1.05
            : fontSizeDips * (FirstLineHeightFactor + (wrappedLines - 1) * MultiLineHeightFactor);
        return requiredHeightDips <= boxHeightDips + 0.25;
    }

    private static int EstimateWrappedLineCount(string text, double maxLineEm)
    {
        var totalLines = 0;
        var span = text.AsSpan();
        var lineStart = 0;

        while (lineStart <= span.Length)
        {
            var newlineRel = span[lineStart..].IndexOf('\n');
            ReadOnlySpan<char> paragraph;
            if (newlineRel < 0)
            {
                paragraph = span[lineStart..];
                lineStart = span.Length + 1;
            }
            else
            {
                paragraph = span.Slice(lineStart, newlineRel);
                lineStart += newlineRel + 1;
            }

            if (paragraph.Length > 0 && paragraph[^1] == '\r')
            {
                paragraph = paragraph[..^1];
            }

            totalLines += WrapSingleParagraph(paragraph, maxLineEm);
        }

        return Math.Max(1, totalLines);
    }

    private static int WrapSingleParagraph(ReadOnlySpan<char> paragraph, double maxLineEm)
    {
        if (paragraph.IsEmpty)
        {
            return 1;
        }

        var lines = 1;
        var currentEm = 0.0;
        var i = 0;

        while (i < paragraph.Length)
        {
            var c = paragraph[i];
            if (c == '\r')
            {
                i++;
                continue;
            }

            if (c == ' ' || c == '\t')
            {
                var spaceEm = GetCharEmWidth(c);
                if (currentEm > 0.0)
                {
                    if (currentEm + spaceEm <= maxLineEm)
                    {
                        currentEm += spaceEm;
                    }
                    else
                    {
                        lines++;
                        currentEm = 0.0;
                    }
                }

                i++;
                continue;
            }

            if (IsCjkOrFullwidthChar(c))
            {
                var cjkEm = GetCharEmWidth(c);
                if (currentEm > 0.0 && currentEm + cjkEm > maxLineEm)
                {
                    lines++;
                    currentEm = cjkEm;
                }
                else
                {
                    currentEm += cjkEm;
                }

                i++;
                continue;
            }

            // Contiguous non-space non-CJK word token (e.g. Latin/ASCII word).
            var wordEm = 0.0;
            var wordEnd = i;
            while (wordEnd < paragraph.Length)
            {
                var wc = paragraph[wordEnd];
                if (wc == ' ' || wc == '\t' || wc == '\r' || IsCjkOrFullwidthChar(wc))
                {
                    break;
                }

                wordEm += GetCharEmWidth(wc);
                wordEnd++;
            }

            if (currentEm > 0.0 && currentEm + wordEm > maxLineEm)
            {
                lines++;
                currentEm = 0.0;
            }

            if (wordEm <= maxLineEm)
            {
                currentEm += wordEm;
            }
            else
            {
                // Character-wrap single word wider than the entire box width.
                for (var k = i; k < wordEnd; k++)
                {
                    var chEm = GetCharEmWidth(paragraph[k]);
                    if (currentEm > 0.0 && currentEm + chEm > maxLineEm)
                    {
                        lines++;
                        currentEm = chEm;
                    }
                    else
                    {
                        currentEm += chEm;
                    }
                }
            }

            i = wordEnd;
        }

        return lines;
    }

    private static int CountExplicitLines(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 1;
        }

        var count = 0;
        var span = text.AsSpan().Trim();
        var idx = 0;
        while (idx <= span.Length)
        {
            var nl = span[idx..].IndexOf('\n');
            ReadOnlySpan<char> part;
            if (nl < 0)
            {
                part = span[idx..];
                idx = span.Length + 1;
            }
            else
            {
                part = span.Slice(idx, nl);
                idx += nl + 1;
            }

            if (!part.IsWhiteSpace())
            {
                count++;
            }
        }

        return Math.Max(1, count);
    }

    private static double MeasureStringEmWidth(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0.0;
        }

        var total = 0.0;
        foreach (var c in text)
        {
            if (c != '\r' && c != '\n')
            {
                total += GetCharEmWidth(c);
            }
        }

        return total;
    }

    private static double GetCharEmWidth(char c)
    {
        if (c == ' ')
        {
            return 0.36;
        }

        if (c == '\t')
        {
            return 1.12;
        }

        if (IsCjkOrFullwidthChar(c))
        {
            return 1.0;
        }

        if (c <= '\u024F')
        {
            return 0.56;
        }

        return 0.65;
    }

    private static bool IsCjkOrFullwidthChar(char c) =>
        (c >= '\u2E80' && c <= '\u9FFF') ||   // CJK Radicals, Symbols, Kana, Unified Ideographs
        (c >= '\uAC00' && c <= '\uD7AF') ||   // Hangul Syllables
        (c >= '\uF900' && c <= '\uFAFF') ||   // CJK Compatibility Ideographs
        (c >= '\uFE30' && c <= '\uFE4F') ||   // CJK Compatibility Forms
        (c >= '\uFF00' && c <= '\uFF60') ||   // Fullwidth ASCII & Punctuation
        (c >= '\uFFE0' && c <= '\uFFE6');     // Fullwidth Symbol Variants

    private static ScreenRect InterpolateRect(ScreenRect from, ScreenRect to, double t)
    {
        var left = (int)Math.Round(from.X + (to.X - from.X) * t);
        var top = (int)Math.Round(from.Y + (to.Y - from.Y) * t);
        var right = (int)Math.Round(from.Right + (to.Right - from.Right) * t);
        var bottom = (int)Math.Round(from.Bottom + (to.Bottom - from.Bottom) * t);
        return new ScreenRect(left, top, Math.Max(from.Width, right - left), Math.Max(from.Height, bottom - top));
    }

    private static bool SpansOverlap(int aStart, int aEnd, int bStart, int bEnd) =>
        aStart < bEnd && aEnd > bStart;

    private static void ApplyBlurAndTintErasure(
        ReadOnlySpan<byte> sourceBgraBytes,
        Span<byte> compositedBgraBytes,
        int pixelWidth,
        int pixelHeight,
        ScreenRect maskBounds,
        byte bgR,
        byte bgG,
        byte bgB,
        byte bgAlpha)
    {
        if (maskBounds.IsEmpty)
        {
            return;
        }

        var virtualPadded = ExpandRect(maskBounds, BlurPaddingPx);
        var effectRect = ClampRectToImage(virtualPadded, pixelWidth, pixelHeight);
        if (effectRect.IsEmpty)
        {
            return;
        }

        var w = effectRect.Width;
        var h = effectRect.Height;
        var channelCount = checked(w * h * 3);

        var bufA = ArrayPool<byte>.Shared.Rent(channelCount);
        var bufB = ArrayPool<byte>.Shared.Rent(channelCount);
        try
        {
            for (var ly = 0; ly < h; ly++)
            {
                var srcRowOffset = (effectRect.Y + ly) * pixelWidth * 4 + effectRect.X * 4;
                var dstRowOffset = ly * w * 3;
                for (var lx = 0; lx < w; lx++)
                {
                    var sIdx = srcRowOffset + lx * 4;
                    var dIdx = dstRowOffset + lx * 3;
                    bufA[dIdx] = sourceBgraBytes[sIdx];
                    bufA[dIdx + 1] = sourceBgraBytes[sIdx + 1];
                    bufA[dIdx + 2] = sourceBgraBytes[sIdx + 2];
                }
            }

            for (var pass = 0; pass < BoxBlurPasses; pass++)
            {
                BoxBlurHorizontal(bufA, bufB, w, h, BoxBlurRadius);
                BoxBlurVertical(bufB, bufA, w, h, BoxBlurRadius);
            }

            var cx = virtualPadded.X + virtualPadded.Width * 0.5;
            var cy = virtualPadded.Y + virtualPadded.Height * 0.5;
            var hx = virtualPadded.Width * 0.5;
            var hy = virtualPadded.Height * 0.5;
            var radius = Math.Min(RoundedCornerRadiusPx, Math.Min(hx, hy));
            var baseAlpha = bgAlpha / 255.0;

            for (var ly = 0; ly < h; ly++)
            {
                var gy = effectRect.Y + ly;
                var py = gy + 0.5;
                var qy = Math.Abs(py - cy) - (hy - radius);
                var qyPos = Math.Max(qy, 0.0);

                for (var lx = 0; lx < w; lx++)
                {
                    var gx = effectRect.X + lx;
                    var px = gx + 0.5;
                    var qx = Math.Abs(px - cx) - (hx - radius);
                    var qxPos = Math.Max(qx, 0.0);

                    var outsideDist = Math.Sqrt(qxPos * qxPos + qyPos * qyPos);
                    var insideDist = Math.Min(Math.Max(qx, qy), 0.0);
                    var distInside = radius - (outsideDist + insideDist);

                    if (distInside <= 0.0)
                    {
                        continue;
                    }

                    var t = Math.Clamp(distInside / CornerFalloffWidthPx, 0.0, 1.0);
                    var coverage = t * t * (3.0 - 2.0 * t);

                    var bIdx = (ly * w + lx) * 3;
                    var blurB = bufA[bIdx];
                    var blurG = bufA[bIdx + 1];
                    var blurR = bufA[bIdx + 2];

                    var cIdx = (gy * pixelWidth + gx) * 4;
                    var curB = compositedBgraBytes[cIdx];
                    var curG = compositedBgraBytes[cIdx + 1];
                    var curR = compositedBgraBytes[cIdx + 2];
                    var curA = compositedBgraBytes[cIdx + 3];

                    var mixedB = curB + (blurB - curB) * coverage;
                    var mixedG = curG + (blurG - curG) * coverage;
                    var mixedR = curR + (blurR - curR) * coverage;

                    var tintAlpha = baseAlpha * coverage;
                    var invTintAlpha = 1.0 - tintAlpha;

                    compositedBgraBytes[cIdx] = (byte)Math.Clamp((int)Math.Round(mixedB * invTintAlpha + bgB * tintAlpha), 0, 255);
                    compositedBgraBytes[cIdx + 1] = (byte)Math.Clamp((int)Math.Round(mixedG * invTintAlpha + bgG * tintAlpha), 0, 255);
                    compositedBgraBytes[cIdx + 2] = (byte)Math.Clamp((int)Math.Round(mixedR * invTintAlpha + bgR * tintAlpha), 0, 255);
                    compositedBgraBytes[cIdx + 3] = curA == 255
                        ? (byte)255
                        : (byte)Math.Clamp((int)Math.Round(curA + (255 - curA) * tintAlpha), 0, 255);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bufA);
            ArrayPool<byte>.Shared.Return(bufB);
        }
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int width, int height, int radius)
    {
        var kernelSize = radius * 2 + 1;
        var halfKernel = kernelSize / 2;

        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * width * 3;
            int sumB = 0, sumG = 0, sumR = 0;

            for (var k = -radius; k <= radius; k++)
            {
                var cx = Math.Clamp(k, 0, width - 1) * 3 + rowOffset;
                sumB += src[cx];
                sumG += src[cx + 1];
                sumR += src[cx + 2];
            }

            for (var x = 0; x < width; x++)
            {
                var dIdx = rowOffset + x * 3;
                dst[dIdx] = (byte)((sumB + halfKernel) / kernelSize);
                dst[dIdx + 1] = (byte)((sumG + halfKernel) / kernelSize);
                dst[dIdx + 2] = (byte)((sumR + halfKernel) / kernelSize);

                var outIdx = Math.Clamp(x - radius, 0, width - 1) * 3 + rowOffset;
                var inIdx = Math.Clamp(x + radius + 1, 0, width - 1) * 3 + rowOffset;

                sumB += src[inIdx] - src[outIdx];
                sumG += src[inIdx + 1] - src[outIdx + 1];
                sumR += src[inIdx + 2] - src[outIdx + 2];
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int width, int height, int radius)
    {
        var kernelSize = radius * 2 + 1;
        var halfKernel = kernelSize / 2;
        var rowStride = width * 3;

        for (var x = 0; x < width; x++)
        {
            var colOffset = x * 3;
            int sumB = 0, sumG = 0, sumR = 0;

            for (var k = -radius; k <= radius; k++)
            {
                var cy = Math.Clamp(k, 0, height - 1) * rowStride + colOffset;
                sumB += src[cy];
                sumG += src[cy + 1];
                sumR += src[cy + 2];
            }

            for (var y = 0; y < height; y++)
            {
                var dIdx = y * rowStride + colOffset;
                dst[dIdx] = (byte)((sumB + halfKernel) / kernelSize);
                dst[dIdx + 1] = (byte)((sumG + halfKernel) / kernelSize);
                dst[dIdx + 2] = (byte)((sumR + halfKernel) / kernelSize);

                var outIdx = Math.Clamp(y - radius, 0, height - 1) * rowStride + colOffset;
                var inIdx = Math.Clamp(y + radius + 1, 0, height - 1) * rowStride + colOffset;

                sumB += src[inIdx] - src[outIdx];
                sumG += src[inIdx + 1] - src[outIdx + 1];
                sumR += src[inIdx + 2] - src[outIdx + 2];
            }
        }
    }

    private static (byte R, byte G, byte B) SamplePerimeterBackgroundRgb(
        ReadOnlySpan<byte> sourceBgraBytes,
        int pixelWidth,
        int pixelHeight,
        ScreenRect targetRect,
        ScreenRect[] allBlockRects,
        int targetIndex)
    {
        var outerRect = ClampRectToImage(ExpandRect(targetRect, 4), pixelWidth, pixelHeight);
        var innerGapRect = ExpandRect(targetRect, 1);

        var maxSamples = Math.Max(16, outerRect.Width * outerRect.Height - targetRect.Width * targetRect.Height);
        var rented = ArrayPool<ulong>.Shared.Rent(maxSamples);
        try
        {
            // Attempt 1: 2..4px perimeter ring excluding 1px glyph fringe and other blocks' interiors.
            var count = CollectRingSamples(
                sourceBgraBytes,
                pixelWidth,
                outerRect,
                innerGapRect,
                allBlockRects,
                targetIndex,
                excludeOtherBlocks: true,
                rented);

            // Attempt 2: 1..4px ring still excluding other blocks if 2..4px ring was empty.
            if (count == 0)
            {
                count = CollectRingSamples(
                    sourceBgraBytes,
                    pixelWidth,
                    outerRect,
                    targetRect,
                    allBlockRects,
                    targetIndex,
                    excludeOtherBlocks: true,
                    rented);
            }

            // Attempt 3: 1..4px ring without neighbor exclusion if completely surrounded by blocks.
            if (count == 0)
            {
                count = CollectRingSamples(
                    sourceBgraBytes,
                    pixelWidth,
                    outerRect,
                    targetRect,
                    allBlockRects,
                    targetIndex,
                    excludeOtherBlocks: false,
                    rented);
            }

            // Attempt 4: Target rect covers the entire image — sample 2px interior border strip.
            if (count == 0)
            {
                var interiorCore = ExpandRect(targetRect, -2);
                count = CollectRingSamples(
                    sourceBgraBytes,
                    pixelWidth,
                    targetRect,
                    interiorCore,
                    allBlockRects,
                    targetIndex,
                    excludeOtherBlocks: false,
                    rented);
            }

            if (count == 0)
            {
                return (255, 255, 255);
            }

            var sampleSpan = rented.AsSpan(0, count);
            sampleSpan.Sort();

            // 35% trimmed mean around the median rejects stray border strokes on either light or dark tail.
            var trim = (int)(count * 0.35);
            var start = Math.Clamp(trim, 0, count - 1);
            var end = Math.Clamp(count - trim, start + 1, count);

            long sumR = 0;
            long sumG = 0;
            long sumB = 0;
            for (var i = start; i < end; i++)
            {
                var packed = sampleSpan[i];
                sumR += (long)((packed >> 16) & 0xFF);
                sumG += (long)((packed >> 8) & 0xFF);
                sumB += (long)(packed & 0xFF);
            }

            var sliceLen = end - start;
            return (
                (byte)Math.Clamp((sumR + sliceLen / 2) / sliceLen, 0, 255),
                (byte)Math.Clamp((sumG + sliceLen / 2) / sliceLen, 0, 255),
                (byte)Math.Clamp((sumB + sliceLen / 2) / sliceLen, 0, 255));
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(rented);
        }
    }

    private static int CollectRingSamples(
        ReadOnlySpan<byte> sourceBgraBytes,
        int pixelWidth,
        ScreenRect outerRect,
        ScreenRect excludeInnerRect,
        ScreenRect[] allBlockRects,
        int targetIndex,
        bool excludeOtherBlocks,
        ulong[] buffer)
    {
        var count = 0;
        var hasValidInner = !excludeInnerRect.IsEmpty;

        for (var y = outerRect.Y; y < outerRect.Bottom; y++)
        {
            var inInnerY = hasValidInner && y >= excludeInnerRect.Y && y < excludeInnerRect.Bottom;
            var rowOffset = y * pixelWidth * 4;

            for (var x = outerRect.X; x < outerRect.Right; x++)
            {
                if (inInnerY && x >= excludeInnerRect.X && x < excludeInnerRect.Right)
                {
                    // Jump directly across the inner excluded span!
                    x = excludeInnerRect.Right - 1;
                    continue;
                }

                if (excludeOtherBlocks && IsInsideOtherBlock(x, y, allBlockRects, targetIndex))
                {
                    continue;
                }

                if (count >= buffer.Length)
                {
                    return count;
                }

                var idx = rowOffset + x * 4;
                var b = sourceBgraBytes[idx];
                var g = sourceBgraBytes[idx + 1];
                var r = sourceBgraBytes[idx + 2];

                var lumKey = (ulong)(r * 54 + g * 183 + b * 19);
                buffer[count++] = (lumKey << 24) | ((ulong)r << 16) | ((ulong)g << 8) | b;
            }
        }

        return count;
    }

    private static bool IsInsideOtherBlock(int x, int y, ScreenRect[] rects, int selfIndex)
    {
        for (var i = 0; i < rects.Length; i++)
        {
            if (i == selfIndex)
            {
                continue;
            }

            var r = rects[i];
            if (!r.IsEmpty && x >= r.X && x < r.Right && y >= r.Y && y < r.Bottom)
            {
                return true;
            }
        }

        return false;
    }

    private static double ComputeRelativeLuminance(byte r, byte g, byte b)
    {
        var rLin = SrgbChannelToLinear(r / 255.0);
        var gLin = SrgbChannelToLinear(g / 255.0);
        var bLin = SrgbChannelToLinear(b / 255.0);
        return 0.2126 * rLin + 0.7152 * gLin + 0.0722 * bLin;
    }

    private static double SrgbChannelToLinear(double channel) =>
        channel <= 0.04045
            ? channel / 12.92
            : Math.Pow((channel + 0.055) / 1.055, 2.4);

    private static ScreenRect ExpandRect(ScreenRect rect, int delta) =>
        new(
            rect.X - delta,
            rect.Y - delta,
            rect.Width + delta * 2,
            rect.Height + delta * 2);

    private static ScreenRect ClampRectToImage(ScreenRect rect, int pixelWidth, int pixelHeight)
    {
        var left = Math.Clamp(rect.X, 0, pixelWidth);
        var top = Math.Clamp(rect.Y, 0, pixelHeight);
        var right = Math.Clamp(rect.Right, left, pixelWidth);
        var bottom = Math.Clamp(rect.Bottom, top, pixelHeight);
        return new ScreenRect(left, top, right - left, bottom - top);
    }

    private static async Task<(byte[] BgraBytes, int PixelWidth, int PixelHeight)> DecodePngToBgra32Async(
        byte[] pngBytes,
        CancellationToken cancellationToken)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(pngBytes);
            await writer.StoreAsync().AsTask(cancellationToken).ConfigureAwait(false);
            writer.DetachStream();
        }

        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
        var width = checked((int)decoder.PixelWidth);
        var height = checked((int)decoder.PixelHeight);

        var pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);

        return (pixelData.DetachPixelData(), width, height);
    }
}
