using PopTranslate.Core.Models;
using PopTranslate.Core.Ocr;
using Xunit;

namespace PopTranslate.Tests.Core;

public sealed class OcrBlockGrouperTests
{
    [Fact]
    public void GroupRegions_EmptyWhitespaceOrZeroAreaInput_ReturnsEmpty()
    {
        var regions = new[]
        {
            new OcrTextRegion("   ", new ScreenRect(10, 10, 100, 20)),
            new OcrTextRegion("Valid text", new ScreenRect(10, 40, 0, 20)),
            new OcrTextRegion("Zero height", new ScreenRect(10, 70, 100, 0)),
        };

        Assert.Empty(OcrBlockGrouper.GroupRegions([]));
        Assert.Empty(OcrBlockGrouper.GroupRegions(regions));
    }

    [Fact]
    public void GroupRegions_MultiLineLatinProseParagraph_SortsMergesBoundsAndJoinsCleanly()
    {
        // Deliberately passed out of vertical order and containing a hyphenated wrap.
        var rawLines = new[]
        {
            new OcrTextRegion("overlay window without stealing focus.", new ScreenRect(24, 76, 260, 22)),
            new OcrTextRegion("PopTranslate renders an auto-", new ScreenRect(24, 20, 340, 22)),
            new OcrTextRegion("matic high-contrast translation", new ScreenRect(24, 48, 332, 22)),
        };

        var grouped = OcrBlockGrouper.GroupRegions(rawLines);

        var block = Assert.Single(grouped);
        Assert.Equal(
            "PopTranslate renders an automatic high-contrast translation overlay window without stealing focus.",
            block.Text);
        Assert.Equal(new ScreenRect(24, 20, 340, 78), block.Bounds);
    }

    [Fact]
    public void GroupRegions_MultiLineCjkProseParagraph_JoinsWithoutSpuriousSpaces()
    {
        var rawLines = new[]
        {
            new OcrTextRegion("框选截图翻译后，在屏幕原选区悬浮贴图并直接", new ScreenRect(30, 30, 360, 24)),
            new OcrTextRegion("将原文覆盖为译文，同时在侧边弹出翻译窗口。", new ScreenRect(30, 62, 352, 24)),
        };

        var grouped = OcrBlockGrouper.GroupRegions(rawLines);

        var block = Assert.Single(grouped);
        Assert.Equal(
            "框选截图翻译后，在屏幕原选区悬浮贴图并直接将原文覆盖为译文，同时在侧边弹出翻译窗口。",
            block.Text);
        Assert.Equal(new ScreenRect(30, 30, 360, 56), block.Bounds);
    }

    [Fact]
    public void GroupRegions_TwoColumnInterleavedLayout_MergesWithinEachColumnWithoutCrossMerging()
    {
        var rawLines = new[]
        {
            new OcrTextRegion("Left column explains how local OCR", new ScreenRect(20, 20, 210, 22)),
            new OcrTextRegion("Right column describes how the non-", new ScreenRect(280, 22, 220, 22)),
            new OcrTextRegion("extracts accurate pixel bounds.", new ScreenRect(20, 48, 195, 22)),
            new OcrTextRegion("activating window preserves focus.", new ScreenRect(280, 50, 210, 22)),
        };

        var grouped = OcrBlockGrouper.GroupRegions(rawLines);

        Assert.Equal(2, grouped.Count);
        Assert.Equal("Left column explains how local OCR extracts accurate pixel bounds.", grouped[0].Text);
        Assert.Equal(new ScreenRect(20, 20, 210, 50), grouped[0].Bounds);

        Assert.Equal("Right column describes how the non-activating window preserves focus.", grouped[1].Text);
        Assert.Equal(new ScreenRect(280, 22, 220, 50), grouped[1].Bounds);
    }

    [Fact]
    public void GroupRegions_HeadingsAndWideParagraphGaps_StayDistinctFromProseParagraphs()
    {
        var rawLines = new[]
        {
            // Taller heading (34px vs 20px > 35% height difference) even with small vertical gap
            new OcrTextRegion("Screenshot Translation Overview", new ScreenRect(24, 16, 320, 34)),
            // Paragraph 1 (2 lines, tight 6px gap)
            new OcrTextRegion("First paragraph explains the capture pipeline", new ScreenRect(24, 58, 340, 20)),
            new OcrTextRegion("and automatic background color sampling.", new ScreenRect(24, 84, 300, 20)),
            // Paragraph 2 separated by wide 26px gap (> 0.75 * 20px = 15px)
            new OcrTextRegion("Second paragraph covers language switching", new ScreenRect(24, 130, 336, 20)),
            new OcrTextRegion("synchronized with the companion popup.", new ScreenRect(24, 156, 290, 20)),
        };

        var grouped = OcrBlockGrouper.GroupRegions(rawLines);

        Assert.Equal(3, grouped.Count);
        Assert.Equal("Screenshot Translation Overview", grouped[0].Text);
        Assert.Equal("First paragraph explains the capture pipeline and automatic background color sampling.", grouped[1].Text);
        Assert.Equal("Second paragraph covers language switching synchronized with the companion popup.", grouped[2].Text);
    }

    [Fact]
    public void GroupRegions_ShortUiButtonsSidebarItemsAndTableCells_StayDistinctInReadingOrder()
    {
        var rawLines = new[]
        {
            // Row 1 table cells with 2px Y jitter (Right cell slightly higher than Left cell)
            new OcrTextRegion("Ctrl + Alt + S", new ScreenRect(240, 18, 110, 20)),
            new OcrTextRegion("Screenshot Translate", new ScreenRect(20, 20, 145, 20)),
            // Row 2 table cells
            new OcrTextRegion("Save Changes", new ScreenRect(20, 50, 110, 20)),
            new OcrTextRegion("Cancel", new ScreenRect(240, 50, 64, 20)),
            // Stacked Chinese short UI buttons with tight vertical gap (8px)
            new OcrTextRegion("常规设置", new ScreenRect(20, 90, 80, 22)),
            new OcrTextRegion("快捷键设置", new ScreenRect(20, 120, 96, 22)),
        };

        var grouped = OcrBlockGrouper.GroupRegions(rawLines);

        Assert.Equal(6, grouped.Count);
        Assert.Equal(
            [
                "Screenshot Translate",
                "Ctrl + Alt + S",
                "Save Changes",
                "Cancel",
                "常规设置",
                "快捷键设置",
            ],
            grouped.Select(b => b.Text).ToArray());
    }

    [Fact]
    public void GroupRegions_CenterAlignedMultiLineCallout_MergesCleanly()
    {
        var rawLines = new[]
        {
            // Both centered around X = 210
            new OcrTextRegion("Capture any region on your screen and", new ScreenRect(70, 40, 280, 22)),
            new OcrTextRegion("view instant translations in place.", new ScreenRect(95, 68, 230, 22)),
        };

        var grouped = OcrBlockGrouper.GroupRegions(rawLines);

        var block = Assert.Single(grouped);
        Assert.Equal("Capture any region on your screen and view instant translations in place.", block.Text);
        Assert.Equal(new ScreenRect(70, 40, 280, 50), block.Bounds);
    }

    [Fact]
    public void GroupRegions_CjkFirstLineTwoEmIndentAndShortParagraphTail_SplitsCleanlyAtParagraphEnd()
    {
        var rawLines = new[]
        {
            // Paragraph 1: 2-em indented first line (X=68..380), full second line (X=20..380), short terminal third line (X=20..135)
            new OcrTextRegion("框选截图翻译后，在屏幕原选区悬浮", new ScreenRect(68, 20, 312, 24)),
            new OcrTextRegion("贴图并直接将原文覆盖为译文，同时在", new ScreenRect(20, 50, 360, 24)),
            new OcrTextRegion("侧边弹出窗口。", new ScreenRect(20, 80, 115, 24)),
            // Paragraph 2 immediately below with tight 10px gap: must NOT merge onto short finished tail of Paragraph 1
            new OcrTextRegion("按住眼睛图标或空格键即可随时对比原图。", new ScreenRect(20, 114, 340, 24)),
        };

        var grouped = OcrBlockGrouper.GroupRegions(rawLines);

        Assert.Equal(2, grouped.Count);
        Assert.Equal("框选截图翻译后，在屏幕原选区悬浮贴图并直接将原文覆盖为译文，同时在侧边弹出窗口。", grouped[0].Text);
        Assert.Equal(new ScreenRect(20, 20, 360, 84), grouped[0].Bounds);
        Assert.Equal("按住眼睛图标或空格键即可随时对比原图。", grouped[1].Text);
    }
}
