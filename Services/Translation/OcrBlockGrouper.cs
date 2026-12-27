using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;

namespace Caiqelle.Services.Translation
{
    /// <summary>
    /// OcrService が抽出した行単位の座標矩形（OcrLineBox）を、
    /// 縦間隔・水平重なり・インデントの一致度から意味的な段落ブロック（OcrTextBlock）へ結合するモジュール
    /// </summary>
    public static class OcrBlockGrouper
    {
        /// <summary>
        /// 座標付き OCR 行一覧を段落ブロック一覧へグルーピングする
        /// </summary>
        public static IReadOnlyList<OcrTextBlock> GroupLines(IReadOnlyList<OcrLineBox>? lines)
        {
            if (lines == null || lines.Count == 0)
            {
                return Array.Empty<OcrTextBlock>();
            }

            var validLines = lines
                .Where(l => l != null && !string.IsNullOrWhiteSpace(l.Text) && l.Bounds.Width > 0 && l.Bounds.Height > 0)
                .OrderBy(l => l.Bounds.Top)
                .ThenBy(l => l.Bounds.Left)
                .ToList();

            if (validLines.Count == 0)
            {
                return Array.Empty<OcrTextBlock>();
            }

            var builders = new List<BlockBuilder>();

            foreach (var line in validLines)
            {
                BlockBuilder? bestMatch = null;
                int bestVerticalGap = int.MaxValue;

                foreach (var b in builders)
                {
                    if (CanAppendToBlock(b, line, out int verticalGap) && verticalGap < bestVerticalGap)
                    {
                        bestVerticalGap = verticalGap;
                        bestMatch = b;
                    }
                }

                if (bestMatch != null)
                {
                    bestMatch.AddLine(line);
                }
                else
                {
                    builders.Add(new BlockBuilder(line));
                }
            }

            return builders
                .OrderBy(b => b.Bounds.Top)
                .ThenBy(b => b.Bounds.Left)
                .Select(b => b.Build())
                .ToList();
        }

        private static bool CanAppendToBlock(BlockBuilder block, OcrLineBox candidate, out int verticalGap)
        {
            var last = block.LastLine;
            verticalGap = candidate.Bounds.Top - last.Bounds.Bottom;

            double avgHeight = Math.Max(8.0, (block.AverageLineHeight + candidate.Bounds.Height) * 0.5);

            // 1. 同一行の横並び断片ではなく、直下の近接行であること（わずかな縦重なり〜行高の 1.6 倍以内）
            if (verticalGap < -(int)(avgHeight * 0.35) || verticalGap > (int)Math.Ceiling(avgHeight * 1.6))
            {
                return false;
            }

            // 2. フォントサイズ（行高）が大きく異なる場合は見出しと本文の境界とみなして分離
            double heightRatio = Math.Max(block.AverageLineHeight, candidate.Bounds.Height) /
                                 Math.Max(1.0, Math.Min(block.AverageLineHeight, candidate.Bounds.Height));
            if (heightRatio > 1.75)
            {
                return false;
            }

            // 3. 水平方向の重なりまたは左端インデント近似（2 カラムレイアウトの誤結合を防止）
            int overlapLeft = Math.Max(block.Bounds.Left, candidate.Bounds.Left);
            int overlapRight = Math.Min(block.Bounds.Right, candidate.Bounds.Right);
            int overlapWidth = overlapRight - overlapLeft;

            int minWidth = Math.Max(1, Math.Min(block.Bounds.Width, candidate.Bounds.Width));
            bool hasHorizontalOverlap = overlapWidth >= Math.Min(16, minWidth * 0.3);
            bool alignedLeft = Math.Abs(block.Bounds.Left - candidate.Bounds.Left) <= Math.Max(28, (int)(avgHeight * 2.0));

            return hasHorizontalOverlap || alignedLeft;
        }

        private sealed class BlockBuilder
        {
            private readonly List<OcrLineBox> _lines = new();
            private int _totalHeight;

            public Rectangle Bounds { get; private set; }
            public OcrLineBox LastLine => _lines[^1];
            public double AverageLineHeight => _lines.Count == 0 ? 12.0 : (double)_totalHeight / _lines.Count;

            public BlockBuilder(OcrLineBox firstLine)
            {
                _lines.Add(firstLine);
                _totalHeight = firstLine.Bounds.Height;
                Bounds = firstLine.Bounds;
            }

            public void AddLine(OcrLineBox line)
            {
                _lines.Add(line);
                _totalHeight += line.Bounds.Height;
                Bounds = Rectangle.Union(Bounds, line.Bounds);
            }

            public OcrTextBlock Build()
            {
                var sb = new StringBuilder();
                foreach (var line in _lines)
                {
                    string t = line.Text.Trim();
                    if (t.Length == 0) continue;
                    if (sb.Length > 0 && TextChunker.NeedsSpaceBetween(sb[^1], t[0]))
                    {
                        sb.Append(' ');
                    }
                    sb.Append(t);
                }
                return new OcrTextBlock(sb.ToString(), Bounds, _lines.ToArray());
            }
        }
    }
}
