using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Caiqelle.Services.Translation
{
    /// <summary>
    /// 翻訳モデルの最大トークン長（M2M100: 1024 トークン等）を超えないよう、
    /// 改行・文境界を尊重して長文をチャンク分割し、翻訳後に元の段落構造へ再結合するユーティリティ
    /// </summary>
    public static class TextChunker
    {
        public const int DefaultMaxChunkChars = 320;
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

        private static readonly Regex UrlOnlyRegex = new(
            @"^(?:https?|ftp|file)://\S+$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout);

        private static readonly char[] StrongSentenceTerminators = { '。', '！', '？', '.', '!', '?' };
        private static readonly char[] SoftBreakChars = { '、', '，', ',', ';', '；', ' ', '　' };

        /// <summary>
        /// 分割された段落構造（各段落は 1 つ以上の翻訳チャンクで構成される）
        /// </summary>
        public sealed record ParagraphChunks(bool IsBlankLine, IReadOnlyList<string> Chunks);

        /// <summary>
        /// 翻訳対象として意味のある自然言語文字を含むか判定する（URL・数値・記号のみの行はスキップ）
        /// </summary>
        public static bool IsTranslatableText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string trimmed = text.Trim();

            try
            {
                if (UrlOnlyRegex.IsMatch(trimmed))
                {
                    return false;
                }
            }
            catch (RegexMatchTimeoutException) { }

            foreach (char ch in trimmed)
            {
                if (char.IsLetter(ch))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// テキストを改行構造を保ったまま安全なチャンク群へ分割する
        /// </summary>
        public static IReadOnlyList<ParagraphChunks> SplitIntoParagraphChunks(
            string text,
            bool preserveLineBreaks = true,
            int maxChunkChars = DefaultMaxChunkChars)
        {
            if (string.IsNullOrEmpty(text))
            {
                return Array.Empty<ParagraphChunks>();
            }

            int safeMax = Math.Clamp(maxChunkChars, 32, 2000);
            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');

            if (!preserveLineBreaks)
            {
                string collapsed = CollapseLineBreaks(normalized);
                if (string.IsNullOrWhiteSpace(collapsed))
                {
                    return Array.Empty<ParagraphChunks>();
                }
                return new[] { new ParagraphChunks(false, SplitSingleParagraph(collapsed, safeMax)) };
            }

            string[] lines = normalized.Split('\n');
            var result = new List<ParagraphChunks>(lines.Length);
            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    result.Add(new ParagraphChunks(true, Array.Empty<string>()));
                }
                else
                {
                    result.Add(new ParagraphChunks(false, SplitSingleParagraph(line.Trim(), safeMax)));
                }
            }
            return result;
        }

        /// <summary>
        /// 単一段落を文末・句読点・空白境界を優先して指定文字数以内に分割する
        /// </summary>
        public static IReadOnlyList<string> SplitSingleParagraph(string paragraph, int maxChunkChars = DefaultMaxChunkChars)
        {
            if (string.IsNullOrWhiteSpace(paragraph))
            {
                return Array.Empty<string>();
            }

            int safeMax = Math.Clamp(maxChunkChars, 32, 2000);
            string trimmed = paragraph.Trim();
            if (trimmed.Length <= safeMax)
            {
                return new[] { trimmed };
            }

            var chunks = new List<string>();
            int pos = 0;

            while (pos < trimmed.Length)
            {
                int remaining = trimmed.Length - pos;
                if (remaining <= safeMax)
                {
                    string tail = trimmed.Substring(pos).Trim();
                    if (tail.Length > 0) chunks.Add(tail);
                    break;
                }

                int splitEnd = FindBestSplitEnd(trimmed, pos, safeMax);
                string piece = trimmed.Substring(pos, splitEnd - pos).Trim();
                if (piece.Length > 0)
                {
                    chunks.Add(piece);
                }

                pos = splitEnd;
                while (pos < trimmed.Length && char.IsWhiteSpace(trimmed[pos]))
                {
                    pos++;
                }
            }

            return chunks;
        }

        private static int FindBestSplitEnd(string text, int start, int maxLen)
        {
            int limit = Math.Min(text.Length, start + maxLen);
            int minSearch = start + maxLen / 3;

            // 1. まず文末記号（。！？.!?）の直後を探す
            for (int i = limit - 1; i >= minSearch; i--)
            {
                if (Array.IndexOf(StrongSentenceTerminators, text[i]) >= 0)
                {
                    return i + 1;
                }
            }

            // 2. 見つからなければ読点・空白を探す
            for (int i = limit - 1; i >= minSearch; i--)
            {
                if (Array.IndexOf(SoftBreakChars, text[i]) >= 0)
                {
                    return i + 1;
                }
            }

            // 3. サロゲートペアを分断しないように上限位置で切断
            if (limit < text.Length && char.IsHighSurrogate(text[limit - 1]))
            {
                return limit - 1;
            }
            return limit;
        }

        private static string CollapseLineBreaks(string normalized)
        {
            string[] parts = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var sb = new StringBuilder(normalized.Length);
            foreach (string raw in parts)
            {
                string part = raw.Trim();
                if (part.Length == 0) continue;
                if (sb.Length > 0 && NeedsSpaceBetween(sb[^1], part[0]))
                {
                    sb.Append(' ');
                }
                sb.Append(part);
            }
            return sb.ToString();
        }

        internal static bool NeedsSpaceBetween(char prev, char next)
        {
            if (char.IsWhiteSpace(prev) || char.IsWhiteSpace(next)) return false;
            return !IsCjkOrJapaneseChar(prev) && !IsCjkOrJapaneseChar(next);
        }

        private static bool IsCjkOrJapaneseChar(char ch)
        {
            return (ch >= '\u3000' && ch <= '\u30FF') ||
                   (ch >= '\u4E00' && ch <= '\u9FFF') ||
                   (ch >= '\u3400' && ch <= '\u4DBF') ||
                   (ch >= '\uFF00' && ch <= '\uFFEF');
        }
    }
}
