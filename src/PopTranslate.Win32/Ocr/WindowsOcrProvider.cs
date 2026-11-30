using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using PopTranslate.Core.Contracts;
using PopTranslate.Core.Models;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using CoreOcrResult = PopTranslate.Core.Models.OcrResult;

namespace PopTranslate.Win32.Ocr;

public sealed class WindowsOcrProvider : IOcrProvider
{
    public OcrProviderKind Kind => OcrProviderKind.WindowsNative;

    public string DisplayName => "Windows 11 Native OCR";

    public Task<IReadOnlyList<OcrLanguagePackInfo>> GetAvailableLanguagesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<OcrLanguagePackInfo> result = OcrEngine.AvailableRecognizerLanguages
            .Select(lang => new OcrLanguagePackInfo(
                LanguageTag: lang.LanguageTag,
                DisplayName: lang.DisplayName,
                MappedLanguage: LanguageCode.FromBcp47(lang.LanguageTag)))
            .ToList();

        return Task.FromResult(result);
    }

    public async Task<CoreOcrResult> RecognizeAsync(
        OcrImage image,
        OcrConfig config,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(config);

        var sw = Stopwatch.StartNew();

        var hasRawBgra = image.RawBgraBytes is { Length: > 0 } && image.PixelWidth > 0 && image.PixelHeight > 0;
        var hasEncodedBytes = image.ImageBytes is { Length: > 0 };

        if (!hasRawBgra && !hasEncodedBytes)
        {
            return new CoreOcrResult(
                IsSuccess: false,
                Text: string.Empty,
                DetectedLanguage: null,
                ProviderKind: Kind,
                ErrorMessage: "OCR image payload is empty.",
                Elapsed: sw.Elapsed);
        }

        try
        {
            var engine = ResolveOcrEngine(image.PreferredLanguage, config.PreferredWindowsOcrLanguageTag);
            if (engine is null)
            {
                return new CoreOcrResult(
                    IsSuccess: false,
                    Text: string.Empty,
                    DetectedLanguage: null,
                    ProviderKind: Kind,
                    ErrorMessage: "No Windows OCR language packs are installed. Install an OCR language pack in Windows Settings > Time & language > Language & region.",
                    Elapsed: sw.Elapsed);
            }

            var (softwareBitmap, originalWidth, originalHeight) = await DecodeToSoftwareBitmapAsync(image, cancellationToken)
                .ConfigureAwait(false);
            using (softwareBitmap)
            {
                var ocrResult = await engine.RecognizeAsync(softwareBitmap)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);

                var scaleX = softwareBitmap.PixelWidth > 0 && originalWidth > 0
                    ? (double)originalWidth / softwareBitmap.PixelWidth
                    : 1.0;
                var scaleY = softwareBitmap.PixelHeight > 0 && originalHeight > 0
                    ? (double)originalHeight / softwareBitmap.PixelHeight
                    : 1.0;

                var lines = new List<string>(ocrResult.Lines.Count);
                var regions = new List<OcrTextRegion>(ocrResult.Lines.Count);
                foreach (var line in ocrResult.Lines)
                {
                    var cleaned = CleanOcrLineText(line.Text);
                    if (string.IsNullOrWhiteSpace(cleaned))
                    {
                        continue;
                    }

                    lines.Add(cleaned);
                    if (TryExtractLineBounds(line, scaleX, scaleY, originalWidth, originalHeight, out var bounds))
                    {
                        regions.Add(new OcrTextRegion(cleaned, bounds));
                    }
                }

                var text = string.Join('\n', lines);
                var detectedLanguage = LanguageCode.FromBcp47(engine.RecognizerLanguage.LanguageTag);

                return new CoreOcrResult(
                    IsSuccess: true,
                    Text: text,
                    DetectedLanguage: detectedLanguage,
                    ProviderKind: Kind,
                    ErrorMessage: null,
                    Elapsed: sw.Elapsed,
                    Regions: regions);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CoreOcrResult(
                IsSuccess: false,
                Text: string.Empty,
                DetectedLanguage: null,
                ProviderKind: Kind,
                ErrorMessage: $"Windows Native OCR failed: {ex.Message}",
                Elapsed: sw.Elapsed);
        }
    }

    public async Task<ProviderHealthCheckResult> TestAsync(
        OcrConfig config,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        var sw = Stopwatch.StartNew();
        try
        {
            var languages = await GetAvailableLanguagesAsync(cancellationToken).ConfigureAwait(false);
            if (languages.Count == 0)
            {
                return new ProviderHealthCheckResult(
                    IsSuccess: false,
                    Message: "No Windows OCR language packs are installed on this system.",
                    Latency: sw.Elapsed);
            }

            var engine = ResolveOcrEngine(null, config.PreferredWindowsOcrLanguageTag);
            if (engine is null)
            {
                return new ProviderHealthCheckResult(
                    IsSuccess: false,
                    Message: "Unable to initialize Windows OCR engine with installed language packs.",
                    Latency: sw.Elapsed);
            }

            var tags = string.Join(", ", languages.Select(l => l.LanguageTag));
            return new ProviderHealthCheckResult(
                IsSuccess: true,
                Message: $"Ready using '{engine.RecognizerLanguage.LanguageTag}' (installed packs: {tags}).",
                Latency: sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ProviderHealthCheckResult(
                IsSuccess: false,
                Message: $"Windows Native OCR check failed: {ex.Message}",
                Latency: sw.Elapsed);
        }
    }

    public static string CleanOcrLineText(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return string.Empty;
        }

        var trimmed = line.Trim();
        var sb = new StringBuilder(trimmed.Length);

        for (var i = 0; i < trimmed.Length; i++)
        {
            var current = trimmed[i];
            if (current == ' ')
            {
                var runEnd = i + 1;
                while (runEnd < trimmed.Length && trimmed[runEnd] == ' ')
                {
                    runEnd++;
                }

                if (sb.Length > 0 && runEnd < trimmed.Length)
                {
                    var prev = sb[^1];
                    var next = trimmed[runEnd];
                    if (IsCjkNoSpaceChar(prev) && IsCjkNoSpaceChar(next))
                    {
                        i = runEnd - 1;
                        continue;
                    }
                }
            }

            sb.Append(current);
        }

        return sb.ToString();
    }

    private static OcrEngine? ResolveOcrEngine(LanguageCode? preferredLanguage, string? preferredLanguageTag)
    {
        var available = OcrEngine.AvailableRecognizerLanguages;
        if (available.Count == 0)
        {
            return null;
        }

        // 1. Explicit per-image LanguageCode preference
        if (preferredLanguage is { IsAuto: false } imageLang)
        {
            var matched = available.FirstOrDefault(l =>
                LanguageCode.FromBcp47(l.LanguageTag) == imageLang);
            if (matched is not null)
            {
                var engine = OcrEngine.TryCreateFromLanguage(matched);
                if (engine is not null)
                {
                    return engine;
                }
            }
        }

        // 2. Configured Windows BCP-47 language tag preference (e.g. "zh-Hans-CN", "en-US")
        if (!string.IsNullOrWhiteSpace(preferredLanguageTag))
        {
            var trimmedTag = preferredLanguageTag.Trim();
            var exactMatch = available.FirstOrDefault(l =>
                string.Equals(l.LanguageTag, trimmedTag, StringComparison.OrdinalIgnoreCase));

            if (exactMatch is not null)
            {
                var engine = OcrEngine.TryCreateFromLanguage(exactMatch);
                if (engine is not null)
                {
                    return engine;
                }
            }

            var mappedCode = LanguageCode.FromBcp47(trimmedTag);
            if (!mappedCode.IsAuto)
            {
                var familyMatch = available.FirstOrDefault(l =>
                    LanguageCode.FromBcp47(l.LanguageTag) == mappedCode);
                if (familyMatch is not null)
                {
                    var engine = OcrEngine.TryCreateFromLanguage(familyMatch);
                    if (engine is not null)
                    {
                        return engine;
                    }
                }
            }

            try
            {
                var candidate = new Language(trimmedTag);
                if (OcrEngine.IsLanguageSupported(candidate))
                {
                    var engine = OcrEngine.TryCreateFromLanguage(candidate);
                    if (engine is not null)
                    {
                        return engine;
                    }
                }
            }
            catch
            {
                // Invalid or uninstalled BCP-47 tag — gracefully fall back below.
            }
        }

        // 3. Auto mode: check user profile language first; if non-CJK (e.g. en-US Windows UI),
        // prefer an installed zh-Hans / zh-Hant / ja recognizer since Windows CJK OCR models
        // natively recognize both CJK and Latin scripts accurately!
        var profileEngine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (profileEngine is not null && IsCjkRecognizerLanguage(profileEngine.RecognizerLanguage.LanguageTag))
        {
            return profileEngine;
        }

        LanguageCode[] smartCjkFallbacks =
        [
            LanguageCode.ChineseSimplified,
            LanguageCode.ChineseTraditional,
            LanguageCode.Japanese,
        ];

        foreach (var targetCjk in smartCjkFallbacks)
        {
            Language? cjkLang = null;
            foreach (var candidate in available)
            {
                if (LanguageCode.FromBcp47(candidate.LanguageTag) == targetCjk)
                {
                    cjkLang = candidate;
                    break;
                }
            }

            if (cjkLang is not null)
            {
                var cjkEngine = OcrEngine.TryCreateFromLanguage(cjkLang);
                if (cjkEngine is not null)
                {
                    return cjkEngine;
                }
            }
        }

        if (profileEngine is not null)
        {
            return profileEngine;
        }

        // 4. First available installed OCR language pack
        foreach (var lang in available)
        {
            var engine = OcrEngine.TryCreateFromLanguage(lang);
            if (engine is not null)
            {
                return engine;
            }
        }

        return null;
    }

    private static bool TryExtractLineBounds(
        OcrLine line,
        double scaleX,
        double scaleY,
        int originalWidth,
        int originalHeight,
        out ScreenRect bounds)
    {
        bounds = default;
        if (line.Words is null || line.Words.Count == 0)
        {
            return false;
        }

        var hasWord = false;
        var minX = double.MaxValue;
        var minY = double.MaxValue;
        var maxRight = double.MinValue;
        var maxBottom = double.MinValue;

        foreach (var word in line.Words)
        {
            var rect = word.BoundingRect;
            if (rect.Width <= 0 || rect.Height <= 0 ||
                double.IsNaN(rect.X) || double.IsNaN(rect.Y) ||
                double.IsNaN(rect.Width) || double.IsNaN(rect.Height))
            {
                continue;
            }

            hasWord = true;
            if (rect.X < minX)
            {
                minX = rect.X;
            }

            if (rect.Y < minY)
            {
                minY = rect.Y;
            }

            var wordRight = rect.X + rect.Width;
            if (wordRight > maxRight)
            {
                maxRight = wordRight;
            }

            var wordBottom = rect.Y + rect.Height;
            if (wordBottom > maxBottom)
            {
                maxBottom = wordBottom;
            }
        }

        if (!hasWord)
        {
            return false;
        }

        var left = (int)Math.Floor(minX * scaleX);
        var top = (int)Math.Floor(minY * scaleY);
        var right = (int)Math.Ceiling(maxRight * scaleX);
        var bottom = (int)Math.Ceiling(maxBottom * scaleY);

        if (originalWidth > 0 && originalHeight > 0)
        {
            left = Math.Clamp(left, 0, originalWidth - 1);
            top = Math.Clamp(top, 0, originalHeight - 1);
            right = Math.Clamp(right, left + 1, originalWidth);
            bottom = Math.Clamp(bottom, top + 1, originalHeight);
        }
        else
        {
            left = Math.Max(0, left);
            top = Math.Max(0, top);
            right = Math.Max(left + 1, right);
            bottom = Math.Max(top + 1, bottom);
        }

        bounds = new ScreenRect(left, top, right - left, bottom - top);
        return true;
    }

    private static async Task<(SoftwareBitmap Bitmap, int OriginalWidth, int OriginalHeight)> DecodeToSoftwareBitmapAsync(
        OcrImage image,
        CancellationToken cancellationToken)
    {
        var maxDim = (int)OcrEngine.MaxImageDimension;

        // Fast direct BGRA32 path when CapturedScreenshot supplies RawBgraBytes (zero PNG decode overhead).
        if (image.RawBgraBytes is { Length: > 0 } rawBgra &&
            image.PixelWidth > 0 &&
            image.PixelHeight > 0)
        {
            var expectedRawBytes = checked(image.PixelWidth * image.PixelHeight * 4);
            if (rawBgra.Length >= expectedRawBytes)
            {
                var bitmap = CreateBgraSoftwareBitmapFittingMaxDimension(
                    rawBgra,
                    expectedRawBytes,
                    image.PixelWidth,
                    image.PixelHeight,
                    maxDim);
                return (bitmap, image.PixelWidth, image.PixelHeight);
            }
        }

        if (IsRawBgra32MimeType(image.MimeType))
        {
            if (image.PixelWidth <= 0 || image.PixelHeight <= 0)
            {
                throw new ArgumentException("Raw BGRA32 OcrImage must specify positive PixelWidth and PixelHeight.");
            }

            var expectedBytes = checked(image.PixelWidth * image.PixelHeight * 4);
            if (image.ImageBytes.Length < expectedBytes)
            {
                throw new ArgumentException("Raw BGRA32 buffer is smaller than PixelWidth * PixelHeight * 4.");
            }

            var bitmap = CreateBgraSoftwareBitmapFittingMaxDimension(
                image.ImageBytes,
                expectedBytes,
                image.PixelWidth,
                image.PixelHeight,
                maxDim);
            return (bitmap, image.PixelWidth, image.PixelHeight);
        }

        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(image.ImageBytes);
            await writer.StoreAsync().AsTask(cancellationToken).ConfigureAwait(false);
            writer.DetachStream();
        }

        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);

        var maxDimUint = OcrEngine.MaxImageDimension;
        var srcWidth = decoder.PixelWidth;
        var srcHeight = decoder.PixelHeight;
        var originalWidth = image.PixelWidth > 0 ? image.PixelWidth : (int)srcWidth;
        var originalHeight = image.PixelHeight > 0 ? image.PixelHeight : (int)srcHeight;

        if (srcWidth <= maxDimUint && srcHeight <= maxDimUint)
        {
            var unscaledBitmap = await decoder
                .GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);
            return (unscaledBitmap, originalWidth, originalHeight);
        }

        var scale = Math.Min((double)maxDimUint / srcWidth, (double)maxDimUint / srcHeight);
        var transform = new BitmapTransform
        {
            ScaledWidth = Math.Max(1u, (uint)Math.Floor(srcWidth * scale)),
            ScaledHeight = Math.Max(1u, (uint)Math.Floor(srcHeight * scale)),
            InterpolationMode = BitmapInterpolationMode.Fant,
        };

        var pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);

        var scaledBytes = pixelData.DetachPixelData();
        var scaledBitmap = SoftwareBitmap.CreateCopyFromBuffer(
            scaledBytes.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            (int)transform.ScaledWidth,
            (int)transform.ScaledHeight,
            BitmapAlphaMode.Premultiplied);
        return (scaledBitmap, originalWidth, originalHeight);
    }

    private static SoftwareBitmap CreateBgraSoftwareBitmapFittingMaxDimension(
        byte[] sourceBgra,
        int expectedBytes,
        int srcWidth,
        int srcHeight,
        int maxDim)
    {
        if (srcWidth <= maxDim && srcHeight <= maxDim)
        {
            return SoftwareBitmap.CreateCopyFromBuffer(
                sourceBgra.AsBuffer(0, expectedBytes),
                BitmapPixelFormat.Bgra8,
                srcWidth,
                srcHeight,
                BitmapAlphaMode.Premultiplied);
        }

        var scale = Math.Min((double)maxDim / srcWidth, (double)maxDim / srcHeight);
        var dstWidth = Math.Max(1, (int)Math.Floor(srcWidth * scale));
        var dstHeight = Math.Max(1, (int)Math.Floor(srcHeight * scale));
        var scaled = DownscaleBgra32Bilinear(sourceBgra.AsSpan(0, expectedBytes), srcWidth, srcHeight, dstWidth, dstHeight);
        return SoftwareBitmap.CreateCopyFromBuffer(
            scaled.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            dstWidth,
            dstHeight,
            BitmapAlphaMode.Premultiplied);
    }

    private static byte[] DownscaleBgra32Bilinear(
        ReadOnlySpan<byte> src,
        int srcWidth,
        int srcHeight,
        int dstWidth,
        int dstHeight)
    {
        var dst = new byte[checked(dstWidth * dstHeight * 4)];
        var xRatio = (double)srcWidth / dstWidth;
        var yRatio = (double)srcHeight / dstHeight;

        for (var dy = 0; dy < dstHeight; dy++)
        {
            var syCenter = ((dy + 0.5) * yRatio) - 0.5;
            var sy0 = Math.Clamp((int)Math.Floor(syCenter), 0, srcHeight - 1);
            var sy1 = Math.Min(sy0 + 1, srcHeight - 1);
            var wy = Math.Clamp(syCenter - sy0, 0.0, 1.0);
            var wy0 = 1.0 - wy;

            var row0Offset = sy0 * srcWidth * 4;
            var row1Offset = sy1 * srcWidth * 4;
            var dstRowOffset = dy * dstWidth * 4;

            for (var dx = 0; dx < dstWidth; dx++)
            {
                var sxCenter = ((dx + 0.5) * xRatio) - 0.5;
                var sx0 = Math.Clamp((int)Math.Floor(sxCenter), 0, srcWidth - 1);
                var sx1 = Math.Min(sx0 + 1, srcWidth - 1);
                var wx = Math.Clamp(sxCenter - sx0, 0.0, 1.0);
                var wx0 = 1.0 - wx;

                var p00 = row0Offset + (sx0 * 4);
                var p10 = row0Offset + (sx1 * 4);
                var p01 = row1Offset + (sx0 * 4);
                var p11 = row1Offset + (sx1 * 4);
                var dstIdx = dstRowOffset + (dx * 4);

                for (var c = 0; c < 4; c++)
                {
                    var top = (src[p00 + c] * wx0) + (src[p10 + c] * wx);
                    var bottom = (src[p01 + c] * wx0) + (src[p11 + c] * wx);
                    dst[dstIdx + c] = (byte)Math.Clamp((int)Math.Round((top * wy0) + (bottom * wy)), 0, 255);
                }
            }
        }

        return dst;
    }

    private static bool IsCjkRecognizerLanguage(string? languageTag)
    {
        var mapped = LanguageCode.FromBcp47(languageTag);
        return mapped.IsChinese || mapped == LanguageCode.Japanese || mapped == LanguageCode.Korean;
    }

    private static bool IsRawBgra32MimeType(string? mimeType) =>
        string.Equals(mimeType, "raw/bgra32", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mimeType, "image/x-bgra32", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mimeType, "bgra32", StringComparison.OrdinalIgnoreCase);

    private static bool IsCjkNoSpaceChar(char c) =>
        c == '\u00B7' ||                      // Middle dot (·)
        (c >= '\u2000' && c <= '\u206F') ||   // General Punctuation (“ ” ‘ ’ — …)
        (c >= '\u3000' && c <= '\u303F') ||   // CJK Symbols and Punctuation
        (c >= '\u3040' && c <= '\u309F') ||   // Hiragana
        (c >= '\u30A0' && c <= '\u30FF') ||   // Katakana
        (c >= '\u3400' && c <= '\u4DBF') ||   // CJK Unified Ideographs Extension A
        (c >= '\u4E00' && c <= '\u9FFF') ||   // CJK Unified Ideographs
        (c >= '\uF900' && c <= '\uFAFF') ||   // CJK Compatibility Ideographs
        (c >= '\uFF00' && c <= '\uFFEF');     // Fullwidth Forms
}
