using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Caiqelle.Services.Actions
{
    /// <summary>
    /// 画面 OCR テキストからエラーコード・例外・スタックトレースを検知し、
    /// コピー用テキストおよび個人情報をマスクした安全な Web 検索クエリを生成するモジュール
    /// </summary>
    public static class ErrorContextDetector
    {
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

        private static readonly Regex CompilerErrorRegex = new(
            @"\b(CS\d{4}|MSB\d{4}|NU\d{4}|CA\d{4}|TS\d{4,5}|LNK\d{4}|C\d{4})\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            RegexTimeout);

        private static readonly Regex HResultRegex = new(
            @"\b0x800[0-9A-Fa-f]{5}\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            RegexTimeout);

        private static readonly Regex ExceptionRegex = new(
            @"\b([A-Za-z_][A-Za-z0-9_.]*(?:Exception|Error))\s*[:：]",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            RegexTimeout);

        private static readonly Regex NodeErrCodeRegex = new(
            @"\b(ERR_[A-Z0-9_]{3,}|ECONNREFUSED|ENOENT|EACCES|ETIMEDOUT|EADDRINUSE)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            RegexTimeout);

        private static readonly Regex HttpErrorRegex = new(
            @"\bHTTP(?:/\d(?:\.\d)?)?\s+(4\d{2}|5\d{2})\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout);

        private static readonly Regex StackFrameRegex = new(
            @"^\s*(?:at\s+\S+|場所\s+\S+|File\s+""[^""]+""|Traceback\s+\(most recent call last\))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout);

        // 個人情報・機密情報マスク用パターン
        private static readonly Regex WindowsUserPathRegex = new(
            @"[A-Za-z]:\\Users\\[^\\\s""']+\\",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout);

        private static readonly Regex UnixHomePathRegex = new(
            @"/(?:Users|home)/[^/\s""']+/",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout);

        private static readonly Regex EmailRegex = new(
            @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            RegexTimeout);

        private static readonly Regex SecretTokenRegex = new(
            @"\b(?:sk-[A-Za-z0-9_-]{16,}|ghp_[A-Za-z0-9]{20,}|Bearer\s+[A-Za-z0-9._\-]{16,})\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout);

        /// <summary>
        /// OCR 行一覧からエラーコンテキストを検知する
        /// </summary>
        public static DetectedErrorMatch? DetectFromOcrLines(IReadOnlyList<OcrLineBox> lines)
        {
            if (lines == null || lines.Count == 0) return null;

            var ordered = lines
                .Where(l => !string.IsNullOrWhiteSpace(l.Text))
                .OrderBy(l => l.Bounds.Top)
                .ThenBy(l => l.Bounds.Left)
                .Select(l => l.Text.Trim())
                .ToList();

            return DetectFromTexts(ordered);
        }

        /// <summary>
        /// テキスト行一覧からエラーコード・例外・スタックトレースを検知する（単体テスト対象）
        /// </summary>
        public static DetectedErrorMatch? DetectFromTexts(IReadOnlyList<string> lines)
        {
            if (lines == null || lines.Count == 0) return null;

            int bestIndex = -1;
            int bestScore = 0;
            string bestCode = string.Empty;

            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line) || line.Length > 500) continue;

                int score = 0;
                string code = string.Empty;

                try
                {
                    var compMatch = CompilerErrorRegex.Match(line);
                    if (compMatch.Success)
                    {
                        score = Math.Max(score, 100);
                        code = compMatch.Groups[1].Value;
                    }

                    var exMatch = ExceptionRegex.Match(line);
                    if (exMatch.Success)
                    {
                        score = Math.Max(score, 95);
                        if (string.IsNullOrEmpty(code)) code = exMatch.Groups[1].Value;
                    }

                    var hrMatch = HResultRegex.Match(line);
                    if (hrMatch.Success)
                    {
                        score = Math.Max(score, 90);
                        if (string.IsNullOrEmpty(code)) code = hrMatch.Value;
                    }

                    var nodeMatch = NodeErrCodeRegex.Match(line);
                    if (nodeMatch.Success)
                    {
                        score = Math.Max(score, 85);
                        if (string.IsNullOrEmpty(code)) code = nodeMatch.Groups[1].Value;
                    }

                    var httpMatch = HttpErrorRegex.Match(line);
                    if (httpMatch.Success)
                    {
                        score = Math.Max(score, 75);
                        if (string.IsNullOrEmpty(code)) code = "HTTP " + httpMatch.Groups[1].Value;
                    }

                    if (score == 0 && line.Contains("Traceback (most recent call last)", StringComparison.OrdinalIgnoreCase))
                    {
                        score = 80;
                        code = "Traceback";
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    continue;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestIndex = i;
                    bestCode = code;
                }
            }

            if (bestIndex < 0 || bestScore <= 0) return null;

            // 検知行とその直後のスタックトレース行（最大 4 行）をコピー対象として収集
            var copyBuilder = new StringBuilder();
            string primaryLine = lines[bestIndex];
            copyBuilder.Append(primaryLine);

            int extraCount = 0;
            for (int j = bestIndex + 1; j < lines.Count && extraCount < 4; j++)
            {
                string nextLine = lines[j];
                if (string.IsNullOrWhiteSpace(nextLine)) break;

                bool isStack = false;
                try
                {
                    isStack = StackFrameRegex.IsMatch(nextLine);
                }
                catch (RegexMatchTimeoutException) { }

                if (isStack || (bestCode == "Traceback" && extraCount < 3))
                {
                    copyBuilder.AppendLine();
                    copyBuilder.Append(nextLine);
                    extraCount++;
                }
                else
                {
                    break;
                }
            }

            string copyText = copyBuilder.ToString().Trim();
            string sanitizedQuery = SanitizeForSearch(primaryLine);
            if (string.IsNullOrWhiteSpace(sanitizedQuery))
            {
                sanitizedQuery = bestCode;
            }

            string displaySummary = !string.IsNullOrWhiteSpace(bestCode)
                ? bestCode
                : (sanitizedQuery.Length > 28 ? sanitizedQuery[..28] + "..." : sanitizedQuery);

            string signature = $"{bestCode}|{sanitizedQuery}";
            return new DetectedErrorMatch(
                bestCode,
                displaySummary,
                copyText,
                sanitizedQuery,
                signature);
        }

        /// <summary>
        /// 検索クエリからローカルユーザー名・メールアドレス・トークン等の機密情報を除去する
        /// </summary>
        public static string SanitizeForSearch(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim();

            try
            {
                s = WindowsUserPathRegex.Replace(s, @"<path>\");
                s = UnixHomePathRegex.Replace(s, "/<path>/");
                s = EmailRegex.Replace(s, "<email>");
                s = SecretTokenRegex.Replace(s, "<redacted>");
            }
            catch (RegexMatchTimeoutException) { }

            // 連続空白を 1 つに正規化し、検索クエリ上限 160 文字に制限
            s = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (s.Length > 160)
            {
                s = s[..160].TrimEnd();
            }
            return s;
        }

        /// <summary>
        /// 選択された検索エンジンに応じた安全な https:// 検索 URL を構築する
        /// </summary>
        public static string BuildSearchUrl(string sanitizedQuery, ActionErrorSearchEngine engine)
        {
            string encoded = Uri.EscapeDataString(sanitizedQuery ?? string.Empty);
            return engine switch
            {
                ActionErrorSearchEngine.Bing => $"https://www.bing.com/search?q={encoded}",
                ActionErrorSearchEngine.DuckDuckGo => $"https://duckduckgo.com/?q={encoded}",
                _ => $"https://www.google.com/search?q={encoded}"
            };
        }
    }
}
