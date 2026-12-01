using PopTranslate.Core.Models;
using PopTranslate.Win32.Screenshot;
using Xunit;

namespace PopTranslate.Tests.Win32;

public sealed class ScreenshotOverlayBackdropProcessorTests
{
    [Fact]
    public void Process_LightSurfaceWithStrayBorderStroke_SamplesCleanBackgroundAndSelectsDarkInk()
    {
        const int width = 80;
        const int height = 50;
        var bgra = CreateSolidBgra(width, height, r: 245, g: 247, b: 250);

        var textRect = new ScreenRect(20, 15, 40, 20);
        // Paint pitch-black interior text strokes inside textRect (must not pollute perimeter sample).
        FillRectBgra(bgra, width, height, textRect, r: 0, g: 0, b: 0);

        // Paint a stray dark border stroke along part of the top perimeter (~20% of the ring).
        FillRectBgra(bgra, width, height, new ScreenRect(20, 12, 30, 2), r: 15, g: 15, b: 15);

        var result = ScreenshotOverlayBackdropProcessor.Process(
            bgra,
            width,
            height,
            dpiScale: 1.0,
            blocks: [new OverlayBlockInput(textRect, "Hello", "你好")]);

        Assert.Equal(width, result.PixelWidth);
        Assert.Equal(height, result.PixelHeight);
        var block = Assert.Single(result.Blocks);
        Assert.Equal(textRect, block.OriginalPixelBounds);
        Assert.Equal("你好", block.TranslatedText);
        Assert.Equal((byte)232, block.BackgroundAlpha);

        // Trimmed-mean / median ring sampling rejects the 20% stray dark border stroke.
        Assert.InRange(block.BackgroundR, (byte)242, (byte)248);
        Assert.InRange(block.BackgroundG, (byte)244, (byte)250);
        Assert.InRange(block.BackgroundB, (byte)247, (byte)252);

        // WCAG relative luminance > 0.45 -> crisp dark ink (20, 22, 26).
        Assert.Equal((byte)20, block.ForegroundR);
        Assert.Equal((byte)22, block.ForegroundG);
        Assert.Equal((byte)26, block.ForegroundB);
    }

    [Fact]
    public void Process_DarkSurfaceAndAdjacentNeighborBox_ExcludesNeighborInteriorAndSelectsLightInk()
    {
        const int width = 90;
        const int height = 60;
        var bgra = CreateSolidBgra(width, height, r: 28, g: 31, b: 38);

        var targetRect = new ScreenRect(15, 15, 50, 16);
        var neighborRect = new ScreenRect(15, 33, 50, 16); // Only 2px below targetRect!

        // Fill target with bright white glyphs and neighbor with bright yellow glyphs.
        FillRectBgra(bgra, width, height, targetRect, r: 255, g: 255, b: 255);
        FillRectBgra(bgra, width, height, neighborRect, r: 255, g: 240, b: 0);

        var result = ScreenshotOverlayBackdropProcessor.Process(
            bgra,
            width,
            height,
            dpiScale: 1.0,
            blocks:
            [
                new OverlayBlockInput(targetRect, "Dark mode", "深色模式"),
                new OverlayBlockInput(neighborRect, "Neighbor", "相邻文本"),
            ]);

        Assert.Equal(2, result.Blocks.Count);
        var first = result.Blocks[0];
        Assert.InRange(first.BackgroundR, (byte)25, (byte)31);
        Assert.InRange(first.BackgroundG, (byte)28, (byte)34);
        Assert.InRange(first.BackgroundB, (byte)35, (byte)41);

        // WCAG relative luminance <= 0.45 -> crisp light ink (246, 248, 252).
        Assert.Equal((byte)246, first.ForegroundR);
        Assert.Equal((byte)248, first.ForegroundG);
        Assert.Equal((byte)252, first.ForegroundB);
    }

    [Fact]
    public void Process_ImmersiveBlurAndTintErasure_ObliteratesGlyphStrokesWithRoundedCornerFalloff()
    {
        const int width = 120;
        const int height = 70;
        var source = CreateSolidBgra(width, height, r: 240, g: 242, b: 246);

        var textRect = new ScreenRect(30, 20, 60, 24);
        // Draw sharp 1px pitch-black vertical glyph strokes inside textRect.
        for (var x = textRect.X + 2; x < textRect.Right - 2; x += 3)
        {
            FillRectBgra(source, width, height, new ScreenRect(x, textRect.Y + 3, 1, textRect.Height - 6), r: 0, g: 0, b: 0);
        }

        // Put a distinct sentinel pixel just 2px outside textRect on the top straight edge to observe feathering,
        // and another sentinel at the far corner (0, 0) which must stay untouched.
        SetPixelBgra(source, width, 60, 18, r: 80, g: 90, b: 100);
        SetPixelBgra(source, width, 0, 0, r: 12, g: 34, b: 56);
        // Also put a sentinel at the outermost padded corner (textRect.X - 3, textRect.Y - 3) outside the rounded corner arc.
        SetPixelBgra(source, width, textRect.X - 3, textRect.Y - 3, r: 77, g: 88, b: 99);

        var sourceSnapshot = (byte[])source.Clone();

        var result = ScreenshotOverlayBackdropProcessor.Process(
            source,
            width,
            height,
            dpiScale: 1.0,
            blocks: [new OverlayBlockInput(textRect, "Sharp Text", "清晰译文")]);

        // Input buffer must never be mutated.
        Assert.Equal(sourceSnapshot, source);

        // Distant pixel is completely untouched.
        Assert.Equal((12, 34, 56, 255), GetPixelRgba(result.CompositedBgraBytes, width, 0, 0));

        // Outermost padded corner pixel sits outside the rounded-corner radius and stays untouched.
        Assert.Equal((77, 88, 99, 255), GetPixelRgba(result.CompositedBgraBytes, width, textRect.X - 3, textRect.Y - 3));

        // Every former pitch-black glyph pixel inside textRect is blurred + ~91% alpha-tinted into smooth light background.
        for (var y = textRect.Y + 4; y < textRect.Bottom - 4; y++)
        {
            for (var x = textRect.X + 4; x < textRect.Right - 4; x++)
            {
                var (r, g, b, a) = GetPixelRgba(result.CompositedBgraBytes, width, x, y);
                Assert.True(r >= 225 && g >= 227 && b >= 230, $"Expected erased light pixel at ({x},{y}), got RGB({r},{g},{b}).");
                Assert.Equal(255, a);
            }
        }

        // Straight-edge padding pixel 2px outside textRect (60, 18) gets partial soft falloff between original ~80 and background ~240.
        var (featherR, _, _, _) = GetPixelRgba(result.CompositedBgraBytes, width, 60, 18);
        Assert.InRange(featherR, (byte)110, (byte)230);
    }

    [Fact]
    public void Process_SingleLineVsMultiLineAndDpiScale_EstimatesAppropriateInitialFontSize()
    {
        var bgra = CreateSolidBgra(300, 140, r: 250, g: 250, b: 252);
        var singleLineRect = new ScreenRect(20, 15, 180, 36); // At 1.5x DPI -> 120x24 DIPs
        var multiLineRect = new ScreenRect(20, 60, 220, 72);  // At 1.5x DPI -> ~146.7x48 DIPs, 3 lines -> ~16 DIPs/line

        var singleResult = ScreenshotOverlayBackdropProcessor.Process(
            bgra,
            300,
            140,
            dpiScale: 1.5,
            blocks: [new OverlayBlockInput(singleLineRect, "Save", "保存")]);

        var multiResult = ScreenshotOverlayBackdropProcessor.Process(
            bgra,
            300,
            140,
            dpiScale: 1.5,
            blocks:
            [
                new OverlayBlockInput(
                    multiLineRect,
                    "First line of prose\nSecond line of prose\nThird line of prose",
                    "第一行正文\n第二行正文\n第三行正文"),
            ]);

        var singleBlock = Assert.Single(singleResult.Blocks);
        var multiBlock = Assert.Single(multiResult.Blocks);

        Assert.Equal(singleLineRect, singleBlock.MaskPixelBounds);
        Assert.False(singleBlock.IsTruncated);
        Assert.InRange(singleBlock.OptimalFontSizeDips, 15.0, 22.0);

        Assert.False(multiBlock.IsTruncated);
        // 3-line block of 48 DIPs height must NOT be treated as a 37-DIP single-line banner!
        Assert.InRange(multiBlock.OptimalFontSizeDips, 10.5, 15.5);
    }

    [Fact]
    public void Process_ModerateOverflowWithFreeMargin_ShrinksFontAndExpandsMaskWithoutTruncation()
    {
        const int width = 260;
        const int height = 90;
        var bgra = CreateSolidBgra(width, height, r: 245, g: 246, b: 248);
        var compactButtonRect = new ScreenRect(80, 32, 46, 22);

        var result = ScreenshotOverlayBackdropProcessor.Process(
            bgra,
            width,
            height,
            dpiScale: 1.0,
            blocks: [new OverlayBlockInput(compactButtonRect, "确定", "Confirm Action")]);

        var layout = Assert.Single(result.Blocks);
        Assert.Equal(compactButtonRect, layout.OriginalPixelBounds);
        Assert.Equal(10.5, layout.OptimalFontSizeDips, precision: 2);
        Assert.True(
            layout.MaskPixelBounds.Width > compactButtonRect.Width ||
            layout.MaskPixelBounds.Height > compactButtonRect.Height,
            "Expected MaskPixelBounds to expand outward into available margin when 10.5 DIPs overflows OriginalPixelBounds.");
        Assert.False(layout.IsTruncated);
    }

    [Fact]
    public void Process_AdjacentOverflowingBlocks_ExpandWithoutCollidingOrExceedingImageBounds()
    {
        const int width = 140;
        const int height = 64;
        var bgra = CreateSolidBgra(width, height, r: 34, g: 36, b: 42);

        var leftRect = new ScreenRect(8, 20, 52, 22);
        var rightRect = new ScreenRect(72, 20, 58, 22); // 12px horizontal gap

        var result = ScreenshotOverlayBackdropProcessor.Process(
            bgra,
            width,
            height,
            dpiScale: 1.0,
            blocks:
            [
                new OverlayBlockInput(leftRect, "保存", "Save Changes Immediately"),
                new OverlayBlockInput(rightRect, "取消", "Cancel Current Operation"),
            ]);

        Assert.Equal(2, result.Blocks.Count);
        var left = result.Blocks[0];
        var right = result.Blocks[1];

        AssertInImageBounds(left.MaskPixelBounds, width, height);
        AssertInImageBounds(right.MaskPixelBounds, width, height);
        Assert.True(left.MaskPixelBounds.Width > leftRect.Width, "Expected left block to expand into available margin.");
        Assert.True(right.MaskPixelBounds.Width > rightRect.Width, "Expected right block to expand into available margin.");
        Assert.False(RectsOverlap(left.MaskPixelBounds, right.MaskPixelBounds),
            $"Neighbor MaskPixelBounds collided: left={left.MaskPixelBounds}, right={right.MaskPixelBounds}");
    }

    [Fact]
    public void Process_ExtremeOverflowInConstrainedBounds_FloorsAt10Point5DipsAndSetsIsTruncated()
    {
        const int width = 84;
        const int height = 38;
        var bgra = CreateSolidBgra(width, height, r: 250, g: 250, b: 250);
        var tightRect = new ScreenRect(10, 8, 64, 22);

        var veryLongTranslation =
            "This translated explanation is far too long to fit inside a tiny constrained badge even at minimum readable font size and modest margin expansion.";

        var result = ScreenshotOverlayBackdropProcessor.Process(
            bgra,
            width,
            height,
            dpiScale: 1.0,
            blocks: [new OverlayBlockInput(tightRect, "详情", veryLongTranslation)]);

        var layout = Assert.Single(result.Blocks);
        Assert.Equal(10.5, layout.OptimalFontSizeDips, precision: 2);
        Assert.True(layout.IsTruncated);
        AssertInImageBounds(layout.MaskPixelBounds, width, height);
    }

    [Fact]
    public async Task Process_PngBytesOverload_DecodesPngAndMatchesRawBgraProcessing()
    {
        const int width = 96;
        const int height = 56;
        var bgra = CreateSolidBgra(width, height, r: 35, g: 40, b: 52);
        var textRect = new ScreenRect(18, 16, 56, 22);
        FillRectBgra(bgra, width, height, textRect, r: 245, g: 248, b: 255);

        var pngBytes = await ScreenCaptureGdi.EncodeBgra32ToPngAsync(bgra, width, height, dpiX: 120, dpiY: 120);
        var inputs = new[] { new OverlayBlockInput(textRect, "Settings", "设置") };

        var fromPng = ScreenshotOverlayBackdropProcessor.Process(pngBytes, dpiScale: 1.25, blocks: inputs);
        var fromBgra = ScreenshotOverlayBackdropProcessor.Process(bgra, width, height, dpiScale: 1.25, blocks: inputs);

        Assert.Equal(width, fromPng.PixelWidth);
        Assert.Equal(height, fromPng.PixelHeight);
        Assert.Equal(fromBgra.Blocks.Count, fromPng.Blocks.Count);
        Assert.Equal(fromBgra.Blocks[0], fromPng.Blocks[0]);
        Assert.Equal(fromBgra.CompositedBgraBytes, fromPng.CompositedBgraBytes);
    }

    [Fact]
    public void Process_EmptyBlocksAndPartiallyClippedBounds_HandlesSafelyWithoutThrowing()
    {
        const int width = 48;
        const int height = 32;
        var bgra = CreateSolidBgra(width, height, r: 220, g: 225, b: 230);

        var emptyResult = ScreenshotOverlayBackdropProcessor.Process(bgra, width, height, dpiScale: 1.0, blocks: []);
        Assert.Empty(emptyResult.Blocks);
        Assert.Equal(bgra, emptyResult.CompositedBgraBytes);

        var clippedResult = ScreenshotOverlayBackdropProcessor.Process(
            bgra,
            width,
            height,
            dpiScale: 1.0,
            blocks:
            [
                new OverlayBlockInput(new ScreenRect(-10, -5, 30, 20), "Edge", "边缘"),
                new OverlayBlockInput(new ScreenRect(100, 100, 20, 20), "Outside", "界外"),
            ]);

        var validBlock = Assert.Single(clippedResult.Blocks);
        Assert.Equal(new ScreenRect(0, 0, 20, 15), validBlock.OriginalPixelBounds);
        AssertInImageBounds(validBlock.MaskPixelBounds, width, height);
    }

    [Fact]
    public void Process_SlightlyLongerTranslationThatFitsByShrinkingAlone_ShrinksAboveFloorWithoutExpandingMask()
    {
        const int width = 220;
        const int height = 80;
        var bgra = CreateSolidBgra(width, height, r: 248, g: 249, b: 251);
        var box = new ScreenRect(40, 24, 110, 28); // Initial single-line font ~21.84 DIPs

        // "Settings" (8 chars) fits at ~18-20 DIPs, whereas "Preferences" (11 chars -> 6.16 em) needs ~17 DIPs (< 21.84, > 10.5) inside 110px!
        var result = ScreenshotOverlayBackdropProcessor.Process(
            bgra,
            width,
            height,
            dpiScale: 1.0,
            blocks: [new OverlayBlockInput(box, "设置", "Preferences")]);

        var layout = Assert.Single(result.Blocks);
        Assert.Equal(box, layout.MaskPixelBounds);
        Assert.False(layout.IsTruncated);
        Assert.True(layout.OptimalFontSizeDips > 12.0 && layout.OptimalFontSizeDips < 20.5,
            $"Expected intermediate shrunk font size in (12.0, 20.5), got {layout.OptimalFontSizeDips:F2}.");
    }

    [Fact]
    public void Process_DirectWriteLineHeightBudget_ReservesAtLeast1Point32xPerLineWithoutDescenderClipping()
    {
        var bgra = CreateSolidBgra(320, 180, r: 250, g: 250, b: 252);

        // 1. Single-line 32 DIP box: OptimalFontSizeDips * 1.33 must fit inside 32 DIPs so DirectWrite descenders never clip.
        var singleBox = new ScreenRect(20, 20, 220, 32);
        var singleResult = ScreenshotOverlayBackdropProcessor.Process(
            bgra,
            320,
            180,
            dpiScale: 1.0,
            blocks: [new OverlayBlockInput(singleBox, "Typography", "排版测试")]);

        var singleLayout = Assert.Single(singleResult.Blocks);
        Assert.False(singleLayout.IsTruncated);
        Assert.True(
            singleLayout.OptimalFontSizeDips * 1.33 <= (singleLayout.MaskPixelBounds.Height / 1.0) + 0.25,
            $"Single-line font {singleLayout.OptimalFontSizeDips:F2} * 1.33 exceeds box height {singleLayout.MaskPixelBounds.Height}.");

        // 2. Multi-line 3-line 48 DIP box (72px at 1.5x DPI): 3 lines * 1.32 * OptimalFontSizeDips must fit inside MaskPixelBounds height.
        var multiBox = new ScreenRect(20, 70, 240, 72);
        var multiResult = ScreenshotOverlayBackdropProcessor.Process(
            bgra,
            320,
            180,
            dpiScale: 1.5,
            blocks:
            [
                new OverlayBlockInput(
                    multiBox,
                    "Line one text\nLine two text\nLine three text",
                    "第一行译文\n第二行译文\n第三行译文"),
            ]);

        var multiLayout = Assert.Single(multiResult.Blocks);
        Assert.False(multiLayout.IsTruncated);
        var maskHeightDips = multiLayout.MaskPixelBounds.Height / 1.5;
        Assert.True(
            3.0 * multiLayout.OptimalFontSizeDips * 1.32 <= maskHeightDips + 0.25,
            $"3-line font {multiLayout.OptimalFontSizeDips:F2} * 3 * 1.32 exceeds mask height {maskHeightDips:F2} DIPs.");
    }

    private static void AssertInImageBounds(ScreenRect rect, int width, int height)
    {
        Assert.True(rect.X >= 0 && rect.Y >= 0, $"Rect origin out of bounds: {rect}");
        Assert.True(rect.Right <= width && rect.Bottom <= height, $"Rect extent out of bounds ({width}x{height}): {rect}");
    }

    private static bool RectsOverlap(ScreenRect a, ScreenRect b) =>
        !a.IsEmpty && !b.IsEmpty &&
        a.X < b.Right && a.Right > b.X &&
        a.Y < b.Bottom && a.Bottom > b.Y;

    private static (byte R, byte G, byte B, byte A) GetPixelRgba(byte[] bgra, int width, int x, int y)
    {
        var idx = (y * width + x) * 4;
        return (bgra[idx + 2], bgra[idx + 1], bgra[idx], bgra[idx + 3]);
    }

    private static void SetPixelBgra(byte[] bgra, int width, int x, int y, byte r, byte g, byte b, byte a = 255)
    {
        var idx = (y * width + x) * 4;
        bgra[idx] = b;
        bgra[idx + 1] = g;
        bgra[idx + 2] = r;
        bgra[idx + 3] = a;
    }

    private static byte[] CreateSolidBgra(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        var bytes = new byte[width * height * 4];
        for (var i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = b;
            bytes[i + 1] = g;
            bytes[i + 2] = r;
            bytes[i + 3] = a;
        }

        return bytes;
    }

    private static void FillRectBgra(
        byte[] bytes,
        int width,
        int height,
        ScreenRect rect,
        byte r,
        byte g,
        byte b,
        byte a = 255)
    {
        var x0 = Math.Clamp(rect.X, 0, width);
        var y0 = Math.Clamp(rect.Y, 0, height);
        var x1 = Math.Clamp(rect.Right, x0, width);
        var y1 = Math.Clamp(rect.Bottom, y0, height);

        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var idx = (y * width + x) * 4;
                bytes[idx] = b;
                bytes[idx + 1] = g;
                bytes[idx + 2] = r;
                bytes[idx + 3] = a;
            }
        }
    }
}
