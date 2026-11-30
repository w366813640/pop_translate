using System.Runtime.InteropServices;
using PopTranslate.Core.Models;
using PopTranslate.Win32.Ocr;
using PopTranslate.Win32.Screenshot;
using Xunit;

namespace PopTranslate.Tests.Win32;

public sealed class WindowsOcrProviderTests
{
    private readonly WindowsOcrProvider _provider = new();

    [Fact]
    public void Metadata_MatchesWindowsNativeContract()
    {
        Assert.Equal(OcrProviderKind.WindowsNative, _provider.Kind);
        Assert.Equal("Windows 11 Native OCR", _provider.DisplayName);
    }

    [Fact]
    public async Task GetAvailableLanguagesAsync_ReturnsInstalledWindows11Packs()
    {
        var languages = await _provider.GetAvailableLanguagesAsync();

        Assert.NotEmpty(languages);
        Assert.All(languages, pack =>
        {
            Assert.False(string.IsNullOrWhiteSpace(pack.LanguageTag));
            Assert.False(string.IsNullOrWhiteSpace(pack.DisplayName));
            Assert.False(pack.MappedLanguage.IsAuto);
        });
    }

    [Fact]
    public async Task TestAsync_DefaultConfig_ReportsReady()
    {
        var health = await _provider.TestAsync(new OcrConfig());

        Assert.True(health.IsSuccess, health.Message);
        Assert.False(string.IsNullOrWhiteSpace(health.Message));
    }

    [Theory]
    [InlineData("你 好 ， 世 界 ！", "你好，世界！")]
    [InlineData("Hello World 2026", "Hello World 2026")]
    [InlineData("Windows 11 翻 译 测 试", "Windows 11 翻译测试")]
    [InlineData("こ ん に ち は", "こんにちは")]
    public void CleanOcrLineText_RemovesSpuriousInterCjkSpacesOnly(string raw, string expected)
    {
        Assert.Equal(expected, WindowsOcrProvider.CleanOcrLineText(raw));
    }

    [Fact]
    public async Task RecognizeAsync_EmptyImageBytes_ReturnsCleanFailureWithoutThrowing()
    {
        var result = await _provider.RecognizeAsync(
            new OcrImage([], 0, 0),
            new OcrConfig());

        Assert.False(result.IsSuccess);
        Assert.Equal(OcrProviderKind.WindowsNative, result.ProviderKind);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public async Task RecognizeAsync_PngAndRawBgra32Images_WithUnknownPreferredPack_FallbackCleanly()
    {
        const int width = 120;
        const int height = 40;
        var whiteBgra = new byte[width * height * 4];
        Array.Fill(whiteBgra, (byte)0xFF);

        var configWithMissingPack = new OcrConfig
        {
            PreferredWindowsOcrLanguageTag = "zz-ZZ-nonexistent",
        };

        // 1. Raw BGRA32 path
        var rawResult = await _provider.RecognizeAsync(
            new OcrImage(whiteBgra, width, height, 1.0, MimeType: "raw/bgra32"),
            configWithMissingPack);

        Assert.True(rawResult.IsSuccess, rawResult.ErrorMessage);
        Assert.NotNull(rawResult.DetectedLanguage);

        // 2. Encoded PNG path
        var pngBytes = await ScreenCaptureGdi.EncodeBgra32ToPngAsync(whiteBgra, width, height);
        var pngResult = await _provider.RecognizeAsync(
            new OcrImage(pngBytes, width, height, 1.0, MimeType: "image/png"),
            configWithMissingPack);

        Assert.True(pngResult.IsSuccess, pngResult.ErrorMessage);
        Assert.NotNull(pngResult.DetectedLanguage);
    }

    [Fact]
    public async Task RecognizeAsync_ExtractsLineRegions_FromMultiLineRenderedImage()
    {
        const int width = 420;
        const int height = 180;
        var bgra = RenderTextLinesToBgra32(
            width,
            height,
            fontPixelHeight: 34,
            (32, 24, "Hello World"),
            (32, 96, "Open Settings"));

        var result = await _provider.RecognizeAsync(
            new OcrImage(bgra, width, height, 1.0, MimeType: "raw/bgra32", PreferredLanguage: LanguageCode.English),
            new OcrConfig());

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.NotNull(result.Regions);
        Assert.Equal(2, result.Regions!.Count);

        var first = result.Regions[0];
        var second = result.Regions[1];

        Assert.Contains("Hello", first.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("World", first.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Open", second.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Settings", second.Text, StringComparison.OrdinalIgnoreCase);

        Assert.InRange(first.Bounds.X, 15, 65);
        Assert.InRange(first.Bounds.Y, 10, 55);
        Assert.True(first.Bounds.Width > 80);
        Assert.True(first.Bounds.Height > 14);
        Assert.True(first.Bounds.Right <= width);
        Assert.True(first.Bounds.Bottom <= height);

        Assert.True(second.Bounds.Y >= first.Bounds.Bottom);
        Assert.InRange(second.Bounds.X, 15, 65);
        Assert.True(second.Bounds.Right <= width);
        Assert.True(second.Bounds.Bottom <= height);
    }

    [Fact]
    public async Task RecognizeAsync_OversizedImageExceedingMaxDimension_CompensatesDownscaledRegionBounds()
    {
        const int width = 5000;
        const int height = 220;
        var bgra = RenderTextLinesToBgra32(
            width,
            height,
            fontPixelHeight: 48,
            (4150, 60, "Scale Check"));

        var pngBytes = await ScreenCaptureGdi.EncodeBgra32ToPngAsync(bgra, width, height);
        var pngResult = await _provider.RecognizeAsync(
            new OcrImage(pngBytes, width, height, 1.0, MimeType: "image/png", PreferredLanguage: LanguageCode.English),
            new OcrConfig());

        Assert.True(pngResult.IsSuccess, pngResult.ErrorMessage);
        Assert.NotNull(pngResult.Regions);
        var region = Assert.Single(pngResult.Regions!);
        Assert.Contains("Scale", region.Text, StringComparison.OrdinalIgnoreCase);

        // Without downscale compensation (4096 / 5000 = 0.8192), X would be ~3400 instead of ~4150.
        Assert.InRange(region.Bounds.X, 4050, 4260);
        Assert.True(region.Bounds.Right <= width);
        Assert.True(region.Bounds.Bottom <= height);

        // Also verify RawBgraBytes path when dimensions exceed OcrEngine.MaxImageDimension.
        var rawResult = await _provider.RecognizeAsync(
            new OcrImage([], width, height, 1.0, MimeType: "image/png", PreferredLanguage: LanguageCode.English, RawBgraBytes: bgra),
            new OcrConfig());

        Assert.True(rawResult.IsSuccess, rawResult.ErrorMessage);
        Assert.NotNull(rawResult.Regions);
        var rawRegion = Assert.Single(rawResult.Regions!);
        Assert.InRange(rawRegion.Bounds.X, 4050, 4260);
        Assert.True(rawRegion.Bounds.Right <= width);
        Assert.True(rawRegion.Bounds.Bottom <= height);
    }

    private static byte[] RenderTextLinesToBgra32(
        int width,
        int height,
        int fontPixelHeight,
        params (int X, int Y, string Text)[] lines)
    {
        var screenDc = GetDC(nint.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        _ = ReleaseDC(nint.Zero, screenDc);

        try
        {
            var bmi = new BitmapInfoHeader
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = width,
                biHeight = -height, // Top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };

            var dib = CreateDIBSection(memDc, ref bmi, 0, out var bitsPtr, nint.Zero, 0);
            if (dib == nint.Zero || bitsPtr == nint.Zero)
            {
                throw new InvalidOperationException("CreateDIBSection failed in test.");
            }

            var oldBmp = SelectObject(memDc, dib);
            var font = CreateFontW(
                -fontPixelHeight,
                0,
                0,
                0,
                600,
                0,
                0,
                0,
                1,
                0,
                0,
                5, // CLEARTYPE_QUALITY
                0,
                "Segoe UI");
            var oldFont = SelectObject(memDc, font);

            try
            {
                var byteLen = checked(width * height * 4);
                var white = new byte[byteLen];
                Array.Fill(white, (byte)0xFF);
                Marshal.Copy(white, 0, bitsPtr, byteLen);

                _ = SetBkMode(memDc, 2); // OPAQUE
                _ = SetBkColor(memDc, 0x00FFFFFF);
                _ = SetTextColor(memDc, 0x00101010);

                foreach (var (x, y, text) in lines)
                {
                    _ = TextOutW(memDc, x, y, text, text.Length);
                }

                _ = GdiFlush();

                var output = new byte[byteLen];
                Marshal.Copy(bitsPtr, output, 0, byteLen);
                for (var i = 3; i < output.Length; i += 4)
                {
                    output[i] = 0xFF;
                }

                return output;
            }
            finally
            {
                _ = SelectObject(memDc, oldFont);
                _ = DeleteObject(font);
                _ = SelectObject(memDc, oldBmp);
                _ = DeleteObject(dib);
            }
        }
        finally
        {
            _ = DeleteDC(memDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(
        nint hdc,
        ref BitmapInfoHeader pbmi,
        uint usage,
        out nint ppvBits,
        nint hSection,
        uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateFontW(
        int cHeight,
        int cWidth,
        int cEscapement,
        int cOrientation,
        int cWeight,
        uint bItalic,
        uint bUnderline,
        uint bStrikeOut,
        uint iCharSet,
        uint iOutPrecision,
        uint iClipPrecision,
        uint iQuality,
        uint iPitchAndFamily,
        string pszFaceName);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool TextOutW(nint hdc, int x, int y, string lpString, int c);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetBkColor(nint hdc, uint color);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(nint hdc, uint color);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
}
