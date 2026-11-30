using System.Collections.Frozen;
using System.Text;
using PopTranslate.Core.Models;

namespace PopTranslate.Core.Ocr;

public static class OcrBlockGrouper
{
    private static readonly FrozenSet<string> PreservedHyphenPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "self", "real", "open", "non", "cross", "well", "built",
        "high", "low", "zero", "one", "two", "read", "thread", "type",
        "user", "full",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<OcrTextRegion> GroupRegions(IReadOnlyList<OcrTextRegion> lineRegions)
    {
        if (lineRegions is null || lineRegions.Count == 0)
        {
            return Array.Empty<OcrTextRegion>();
        }

        var candidates = new List<OcrTextRegion>(lineRegions.Count);
        foreach (var region in lineRegions)
        {
            if (region is null || region.Bounds.IsEmpty || string.IsNullOrWhiteSpace(region.Text))
            {
                continue;
            }

            candidates.Add(new OcrTextRegion(region.Text.Trim(), region.Bounds));
        }

        if (candidates.Count == 0)
        {
            return Array.Empty<OcrTextRegion>();
        }

        // Strict transitive top-to-bottom, left-to-right initial ordering.
        candidates.Sort(static (a, b) =>
        {
            var cmpY = a.Bounds.Y.CompareTo(b.Bounds.Y);
            if (cmpY != 0)
            {
                return cmpY;
            }

            var cmpX = a.Bounds.X.CompareTo(b.Bounds.X);
            if (cmpX != 0)
            {
                return cmpX;
            }

            var cmpW = a.Bounds.Width.CompareTo(b.Bounds.Width);
            return cmpW != 0 ? cmpW : a.Bounds.Height.CompareTo(b.Bounds.Height);
        });

        var blocks = new List<BlockAccumulator>(candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            BlockAccumulator? bestMatch = null;
            var bestGap = double.MaxValue;

            foreach (var block in blocks)
            {
                if (!CanMergeIntoBlock(block, candidate, candidates, out var verticalGap))
                {
                    continue;
                }

                if (verticalGap < bestGap)
                {
                    bestGap = verticalGap;
                    bestMatch = block;
                }
            }

            if (bestMatch is not null)
            {
                bestMatch.AddLine(candidate);
            }
            else
            {
                blocks.Add(new BlockAccumulator(candidate));
            }
        }

        var grouped = new List<OcrTextRegion>(blocks.Count);
        foreach (var block in blocks)
        {
            grouped.Add(block.Build());
        }

        return SortIntoReadingOrder(grouped);
    }

    private static bool CanMergeIntoBlock(
        BlockAccumulator block,
        OcrTextRegion candidate,
        List<OcrTextRegion> allCandidates,
        out double verticalGap)
    {
        var last = block.LastLine;
        verticalGap = candidate.Bounds.Y - last.Bounds.Bottom;

        var minLineHeight = Math.Min(last.Bounds.Height, candidate.Bounds.Height);
        var maxLineHeight = Math.Max(last.Bounds.Height, candidate.Bounds.Height);
        var avgLineHeight = 0.5 * (last.Bounds.Height + candidate.Bounds.Height);

        // 1. Similar line height within ~35% (both pairwise and relative to paragraph average).
        if (maxLineHeight > minLineHeight * 1.35)
        {
            return false;
        }

        var blockAvgHeight = block.AverageLineHeight;
        if (Math.Max(blockAvgHeight, candidate.Bounds.Height) > Math.Min(blockAvgHeight, candidate.Bounds.Height) * 1.35)
        {
            return false;
        }

        // 2. Vertical adjacency: candidate must sit below last line with gap <= ~0.75x line height.
        var lastCenterY = last.Bounds.Y + (last.Bounds.Height * 0.5);
        var candCenterY = candidate.Bounds.Y + (candidate.Bounds.Height * 0.5);
        if (candCenterY <= lastCenterY + (minLineHeight * 0.55))
        {
            return false;
        }

        if (verticalGap < -0.25 * minLineHeight || verticalGap > 0.75 * avgLineHeight)
        {
            return false;
        }

        // 3. Horizontal overlap (prevents cross-column or horizontally separated table cell merges).
        var lineOverlap = Math.Min(last.Bounds.Right, candidate.Bounds.Right) - Math.Max(last.Bounds.X, candidate.Bounds.X);
        var minWidth = Math.Min(last.Bounds.Width, candidate.Bounds.Width);
        if (lineOverlap < minWidth * 0.30)
        {
            return false;
        }

        // 4. Left or center horizontal alignment.
        var leftTolerance = Math.Max(avgLineHeight * 1.15, 14.0);
        var isLeftAligned = Math.Abs(candidate.Bounds.X - block.AnchorLeftX) <= leftTolerance;

        var isFirstLineIndent = block.LineCount == 1 &&
                                last.Bounds.X > candidate.Bounds.X &&
                                (last.Bounds.X - candidate.Bounds.X) <= avgLineHeight * 2.6 &&
                                Math.Abs(last.Bounds.Right - candidate.Bounds.Right) <= avgLineHeight * 2.0;

        var blockCenterX = block.Bounds.X + (block.Bounds.Width * 0.5);
        var candCenterX = candidate.Bounds.X + (candidate.Bounds.Width * 0.5);
        var centerTolerance = Math.Max(avgLineHeight * 0.95, block.Bounds.Width * 0.08);
        var isCenterAligned = Math.Abs(candCenterX - blockCenterX) <= centerTolerance;

        if (!isLeftAligned && !isFirstLineIndent && !isCenterAligned)
        {
            return false;
        }

        // 5. Width wrap progression: a narrow heading or finished short paragraph tail should not merge into a much wider line below it.
        if (last.Bounds.Width < candidate.Bounds.Width * 0.60)
        {
            return false;
        }

        if (block.LineCount >= 2 &&
            last.Bounds.Width < block.Bounds.Width * 0.78 &&
            EndsWithTerminalPunctuation(last.Text))
        {
            return false;
        }

        // 6. Do not jump across an intervening line in the same horizontal span.
        var spanLeft = Math.Min(last.Bounds.X, candidate.Bounds.X);
        var spanRight = Math.Max(last.Bounds.Right, candidate.Bounds.Right);
        foreach (var other in allCandidates)
        {
            if (ReferenceEquals(other, last) || ReferenceEquals(other, candidate))
            {
                continue;
            }

            var otherCenterY = other.Bounds.Y + (other.Bounds.Height * 0.5);
            if (otherCenterY <= lastCenterY + (minLineHeight * 0.35) ||
                otherCenterY >= candCenterY - (minLineHeight * 0.35))
            {
                continue;
            }

            var horizontalOverlap = Math.Min(spanRight, other.Bounds.Right) - Math.Max(spanLeft, other.Bounds.X);
            if (horizontalOverlap > 0)
            {
                return false;
            }
        }

        // 7. Multi-word / prose continuation check (keeps buttons, nav labels, and new list items separate).
        return IsProseContinuation(last.Text, candidate.Text);
    }

    private static bool IsProseContinuation(string prevText, string nextText)
    {
        if (StartsNewListOrHeadingItem(nextText))
        {
            return false;
        }

        AnalyzeTextStats(prevText, out var prevCjk, out var prevWords, out var prevNonSpaceChars);
        AnalyzeTextStats(nextText, out var nextCjk, out var nextWords, out _);

        // CJK-dominant prose check
        if (prevCjk >= 1 && prevCjk * 2 >= prevNonSpaceChars)
        {
            if (prevCjk >= 8)
            {
                return true;
            }

            if (prevCjk >= 5 && (HasProseClausePunctuation(prevText) || nextCjk >= 6))
            {
                return true;
            }

            return false;
        }

        // Hyphenated word wrap at end of line (e.g. "auto-\nmatic")
        if (prevText.Length >= 2 &&
            prevText[^1] == '-' &&
            char.IsLetter(prevText[^2]) &&
            nextText.Length > 0 &&
            char.IsLower(nextText[0]))
        {
            return true;
        }

        // Multi-word Western prose check
        if (prevWords >= 4 && prevNonSpaceChars >= 16)
        {
            return true;
        }

        if (prevWords >= 3)
        {
            var prevEndsContinuation = prevText.EndsWith(',') ||
                                       prevText.EndsWith(';') ||
                                       (char.IsLetter(prevText[^1]) && char.IsLower(prevText[^1]));
            var nextStartsContinuation = nextText.Length > 0 && char.IsLower(nextText[0]);
            if (prevEndsContinuation && (nextStartsContinuation || nextWords >= 3))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeTextStats(string text, out int cjkCount, out int wordCount, out int nonSpaceChars)
    {
        cjkCount = 0;
        wordCount = 0;
        nonSpaceChars = 0;
        var inWord = false;

        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                inWord = false;
                continue;
            }

            nonSpaceChars++;
            if (IsCjkChar(ch))
            {
                cjkCount++;
                inWord = false;
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                if (!inWord)
                {
                    wordCount++;
                    inWord = true;
                }
            }
            else if (ch is not ('-' or '\'' or '’'))
            {
                inWord = false;
            }
        }
    }

    private static bool StartsNewListOrHeadingItem(string text)
    {
        var span = text.AsSpan().TrimStart();
        if (span.IsEmpty)
        {
            return false;
        }

        if (span[0] is '•' or '●' or '◦' or '▪' or '#')
        {
            return true;
        }

        if (span.Length >= 2 && span[0] is '-' or '*' && char.IsWhiteSpace(span[1]))
        {
            return true;
        }

        var digitLen = 0;
        while (digitLen < span.Length && digitLen < 3 && char.IsAsciiDigit(span[digitLen]))
        {
            digitLen++;
        }

        if (digitLen > 0 &&
            digitLen + 1 < span.Length &&
            span[digitLen] is '.' or ')' or '、' &&
            (span[digitLen] == '、' || char.IsWhiteSpace(span[digitLen + 1])))
        {
            return true;
        }

        return false;
    }

    private static bool EndsWithTerminalPunctuation(string text)
    {
        for (var i = text.Length - 1; i >= 0; i--)
        {
            var ch = text[i];
            if (ch is '"' or '\'' or '”' or '’' or ')' or '）' or ']' or '】')
            {
                continue;
            }

            return ch is '.' or '!' or '?' or '。' or '！' or '？' or ':' or '：';
        }

        return false;
    }

    private static bool HasProseClausePunctuation(string text)
    {
        foreach (var ch in text)
        {
            if (ch is '，' or '、' or '；' or '：' or '。' or ',' or ';' or '“' or '”')
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<OcrTextRegion> SortIntoReadingOrder(List<OcrTextRegion> blocks)
    {
        if (blocks.Count <= 1)
        {
            return blocks;
        }

        // Band blocks whose vertical centers align on the same visual row so left-to-right order
        // wins over 1-3px OCR top-edge jitter on the same horizontal row.
        blocks.Sort(static (a, b) =>
        {
            var cmpY = a.Bounds.Y.CompareTo(b.Bounds.Y);
            return cmpY != 0 ? cmpY : a.Bounds.X.CompareTo(b.Bounds.X);
        });

        var result = new List<OcrTextRegion>(blocks.Count);
        var i = 0;
        while (i < blocks.Count)
        {
            var rowEnd = i + 1;
            var bandAnchor = blocks[i].Bounds;
            var bandCenterY = bandAnchor.Y + (bandAnchor.Height * 0.5);
            var bandTolerance = bandAnchor.Height * 0.40;

            while (rowEnd < blocks.Count)
            {
                var next = blocks[rowEnd].Bounds;
                var nextCenterY = next.Y + (next.Height * 0.5);
                if (Math.Abs(nextCenterY - bandCenterY) <= Math.Max(bandTolerance, next.Height * 0.40) &&
                    next.Y < bandAnchor.Bottom)
                {
                    rowEnd++;
                }
                else
                {
                    break;
                }
            }

            if (rowEnd - i > 1)
            {
                blocks.Sort(i, rowEnd - i, LeftToRightComparer.Instance);
            }

            for (var k = i; k < rowEnd; k++)
            {
                result.Add(blocks[k]);
            }

            i = rowEnd;
        }

        return result;
    }

    private static void AppendJoinedLine(StringBuilder sb, string nextLine)
    {
        if (sb.Length == 0 || nextLine.Length == 0)
        {
            sb.Append(nextLine);
            return;
        }

        var lastChar = sb[^1];
        var firstNext = nextLine[0];

        if (lastChar == '-' &&
            sb.Length >= 2 &&
            IsLatinLetter(sb[^2]) &&
            char.IsLower(firstNext))
        {
            if (!ShouldPreserveCompoundHyphen(sb))
            {
                sb.Length -= 1;
            }

            sb.Append(nextLine);
            return;
        }

        if (IsCjkOrCjkPunctuation(lastChar) || IsCjkOrCjkPunctuation(firstNext))
        {
            sb.Append(nextLine);
            return;
        }

        sb.Append(' ');
        sb.Append(nextLine);
    }

    private static bool ShouldPreserveCompoundHyphen(StringBuilder sb)
    {
        // sb ends with '-', find the preceding alphabetic prefix token.
        var end = sb.Length - 1;
        var start = end;
        while (start > 0 && IsLatinLetter(sb[start - 1]))
        {
            start--;
        }

        if (start >= end)
        {
            return false;
        }

        // Preserve multi-hyphen chains like "state-of-the-\nart"
        if (start > 0 && sb[start - 1] == '-')
        {
            return true;
        }

        var prefix = sb.ToString(start, end - start);
        return PreservedHyphenPrefixes.Contains(prefix);
    }

    private static bool IsLatinLetter(char ch) =>
        (ch >= 'A' && ch <= 'Z') ||
        (ch >= 'a' && ch <= 'z') ||
        (ch >= '\u00C0' && ch <= '\u024F');

    private static bool IsCjkChar(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF')
            or (>= '\u3400' and <= '\u4DBF')
            or (>= '\uF900' and <= '\uFAFF')
            or (>= '\u3040' and <= '\u30FF')
            or (>= '\uAC00' and <= '\uD7AF');

    private static bool IsCjkOrCjkPunctuation(char ch) =>
        IsCjkChar(ch) ||
        ch is (>= '\u3000' and <= '\u303F')
            or (>= '\uFF00' and <= '\uFFEF')
            or (>= '\u2014' and <= '\u2026')
            or '\u00B7';

    private sealed class LeftToRightComparer : IComparer<OcrTextRegion>
    {
        public static readonly LeftToRightComparer Instance = new();

        public int Compare(OcrTextRegion? x, OcrTextRegion? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            var cmpX = x.Bounds.X.CompareTo(y.Bounds.X);
            return cmpX != 0 ? cmpX : x.Bounds.Y.CompareTo(y.Bounds.Y);
        }
    }

    private sealed class BlockAccumulator
    {
        private readonly StringBuilder _textBuilder = new();
        private double _heightSum;

        public BlockAccumulator(OcrTextRegion firstLine)
        {
            FirstLine = firstLine;
            LastLine = firstLine;
            Bounds = firstLine.Bounds;
            AnchorLeftX = firstLine.Bounds.X;
            LineCount = 1;
            _heightSum = firstLine.Bounds.Height;
            _textBuilder.Append(firstLine.Text);
        }

        public OcrTextRegion FirstLine { get; }

        public OcrTextRegion LastLine { get; private set; }

        public ScreenRect Bounds { get; private set; }

        public int AnchorLeftX { get; private set; }

        public int LineCount { get; private set; }

        public double AverageLineHeight => _heightSum / LineCount;

        public void AddLine(OcrTextRegion line)
        {
            AppendJoinedLine(_textBuilder, line.Text);
            if (LineCount == 1 && line.Bounds.X < AnchorLeftX)
            {
                AnchorLeftX = line.Bounds.X;
            }

            Bounds = UnionRect(Bounds, line.Bounds);
            LastLine = line;
            LineCount++;
            _heightSum += line.Bounds.Height;
        }

        public OcrTextRegion Build() => new(_textBuilder.ToString(), Bounds);

        private static ScreenRect UnionRect(ScreenRect a, ScreenRect b)
        {
            var left = Math.Min(a.X, b.X);
            var top = Math.Min(a.Y, b.Y);
            var right = Math.Max(a.Right, b.Right);
            var bottom = Math.Max(a.Bottom, b.Bottom);
            return new ScreenRect(left, top, right - left, bottom - top);
        }
    }
}
