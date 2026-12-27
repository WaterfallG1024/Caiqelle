using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Caiqelle.Services.Actions
{
    /// <summary>
    /// フォーカス中の入力欄末尾のテキストを UI Automation で軽量監視し、
    /// 事前登録されたトリガー文字を検知してプロンプト展開候補を返すモジュール
    /// </summary>
    public static class PromptTriggerDetector
    {
        private const int UiaTimeoutMs = 350;

        /// <summary>
        /// フォーカス中の要素がパスワード欄またはブラウザアドレスバー（プロンプト展開禁止領域）かどうかを軽量判定する
        /// </summary>
        public static async Task<bool> IsFocusedElementRestrictedAsync()
        {
            var checkTask = Task.Run(IsFocusedElementRestrictedCore);
            var completed = await Task.WhenAny(checkTask, Task.Delay(180));
            if (completed != checkTask)
            {
                return false;
            }
            try
            {
                return await checkTask;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// フォーカス中の入力欄の末尾テキストを軽量取得する（Backspace 後の残留確認用）
        /// </summary>
        public static async Task<string?> ReadFocusedElementTailTextAsync(int maxLength = 128)
        {
            var task = Task.Run(() =>
            {
                IUIAutomation? automation = null;
                IUIAutomationElement? focused = null;
                try
                {
                    automation = UiaInterop.CreateAutomation();
                    if (automation == null) return null;
                    focused = automation.GetFocusedElement();
                    if (focused == null) return null;
                    if (UiaInterop.GetBoolProperty(focused, UiaInterop.PropIsPassword, false)) return null;
                    return UiaInterop.TryReadElementText(focused, maxLength);
                }
                catch
                {
                    return null;
                }
                finally
                {
                    UiaInterop.ReleaseComSafely(focused);
                    UiaInterop.ReleaseComSafely(automation);
                }
            });

            var completed = await Task.WhenAny(task, Task.Delay(150));
            if (completed != task) return null;
            try { return await task; } catch { return null; }
        }

        private static bool IsFocusedElementRestrictedCore()
        {
            IUIAutomation? automation = null;
            IUIAutomationElement? focused = null;
            try
            {
                automation = UiaInterop.CreateAutomation();
                if (automation == null) return false;

                focused = automation.GetFocusedElement();
                if (focused == null) return false;

                if (UiaInterop.GetBoolProperty(focused, UiaInterop.PropIsPassword, false)) return true;
                if (UiaInterop.GetBoolProperty(focused, UiaInterop.PropValueIsReadOnly, false)) return true;

                string? className = UiaInterop.GetStringProperty(focused, UiaInterop.PropClassName);
                string? automationId = UiaInterop.GetStringProperty(focused, UiaInterop.PropAutomationId);
                if (string.Equals(className, "OmniboxViewViews", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(automationId, "urlbar-input", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(automationId, "addressEditBox", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                UiaInterop.ReleaseComSafely(focused);
                UiaInterop.ReleaseComSafely(automation);
            }
        }

        /// <summary>
        /// フォーカス中の要素からトリガー一致を検知する（非同期・タイムアウト保護付き）
        /// </summary>
        public static async Task<DetectedPromptMatch?> DetectFocusedAsync(
            IntPtr foregroundHwnd,
            string windowTitle,
            string? activeUrl,
            IReadOnlyList<ActionPromptSnippet> snippets)
        {
            if (foregroundHwnd == IntPtr.Zero || snippets == null || snippets.Count == 0)
            {
                return null;
            }

            var scanTask = Task.Run(() => DetectFocusedCore(foregroundHwnd, windowTitle, activeUrl, snippets));
            var completed = await Task.WhenAny(scanTask, Task.Delay(UiaTimeoutMs));
            if (completed != scanTask)
            {
                return null;
            }

            try
            {
                return await scanTask;
            }
            catch
            {
                return null;
            }
        }

        private static DetectedPromptMatch? DetectFocusedCore(
            IntPtr foregroundHwnd,
            string windowTitle,
            string? activeUrl,
            IReadOnlyList<ActionPromptSnippet> snippets)
        {
            IUIAutomation? automation = null;
            IUIAutomationElement? focused = null;

            try
            {
                automation = UiaInterop.CreateAutomation();
                if (automation == null) return null;

                focused = automation.GetFocusedElement();
                if (focused == null) return null;

                // パスワード欄・無効・読み取り専用は即座に除外
                if (UiaInterop.GetBoolProperty(focused, UiaInterop.PropIsPassword, false)) return null;
                if (!UiaInterop.GetBoolProperty(focused, UiaInterop.PropIsEnabled, true)) return null;
                if (UiaInterop.GetBoolProperty(focused, UiaInterop.PropValueIsReadOnly, false)) return null;

                // ブラウザのアドレスバーはプロンプト展開対象外
                string? className = UiaInterop.GetStringProperty(focused, UiaInterop.PropClassName);
                string? automationId = UiaInterop.GetStringProperty(focused, UiaInterop.PropAutomationId);
                if (string.Equals(className, "OmniboxViewViews", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(automationId, "urlbar-input", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(automationId, "addressEditBox", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                string? tailText = UiaInterop.TryReadElementText(focused, maxLength: 128);
                if (string.IsNullOrEmpty(tailText)) return null;

                return MatchTriggerFromText(tailText, foregroundHwnd, windowTitle, activeUrl, snippets);
            }
            catch
            {
                return null;
            }
            finally
            {
                UiaInterop.ReleaseComSafely(focused);
                UiaInterop.ReleaseComSafely(automation);
            }
        }

        /// <summary>
        /// 入力テキスト末尾から登録済みトリガーを照合する純粋ロジック（単体テスト対象）
        /// </summary>
        public static DetectedPromptMatch? MatchTriggerFromText(
            string? inputText,
            IntPtr targetHwnd,
            string? windowTitle,
            string? activeUrl,
            IReadOnlyList<ActionPromptSnippet> snippets,
            bool isPasswordField = false)
        {
            if (isPasswordField || string.IsNullOrEmpty(inputText) || snippets == null || snippets.Count == 0)
            {
                return null;
            }

            // 末尾の制御文字（\r, \n 等）が単独でついている場合を除き、末尾文字列をそのまま評価
            string text = inputText.TrimEnd('\r', '\n');
            if (text.Length < SettingsManager.MinActionPromptTriggerLength)
            {
                return null;
            }

            // サイト指定あり → トリガー文字が長い順 に優先評価
            ActionPromptSnippet? bestSnippet = null;
            string bestPlain = string.Empty;
            int bestScore = -1;

            foreach (var snippet in snippets)
            {
                if (snippet == null || string.IsNullOrWhiteSpace(snippet.Trigger)) continue;
                string trigger = snippet.Trigger.Trim();
                if (trigger.Length < SettingsManager.MinActionPromptTriggerLength) continue;
                if (text.Length < trigger.Length) continue;

                string sitePattern = snippet.SitePattern?.Trim() ?? string.Empty;
                bool isSiteSpecific = !string.IsNullOrEmpty(sitePattern);
                if (isSiteSpecific && !MatchesSiteOrWindow(sitePattern, activeUrl, windowTitle))
                {
                    continue;
                }

                if (!text.EndsWith(trigger, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // 単語境界チェック：トリガーの直前が英数字・アンダースコアなら文章途中の誤爆として除外
                int beforeIndex = text.Length - trigger.Length - 1;
                if (beforeIndex >= 0)
                {
                    char prev = text[beforeIndex];
                    if (char.IsLetterOrDigit(prev) || prev == '_')
                    {
                        continue;
                    }
                }

                string plain = snippet.PlainPrompt;
                if (string.IsNullOrWhiteSpace(plain)) continue;

                int score = (isSiteSpecific ? 1000 : 0) + trigger.Length;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestSnippet = snippet;
                    bestPlain = plain;
                }
            }

            if (bestSnippet == null) return null;

            string matchedTrigger = bestSnippet.Trigger.Trim();
            string title = string.IsNullOrWhiteSpace(bestSnippet.Title) ? matchedTrigger : bestSnippet.Title.Trim();
            int graphemeLength = new StringInfo(matchedTrigger).LengthInTextElements;
            return new DetectedPromptMatch(
                bestSnippet.Id,
                matchedTrigger,
                title,
                bestPlain,
                graphemeLength,
                targetHwnd,
                bestSnippet.SitePattern?.Trim() ?? string.Empty);
        }

        private static bool MatchesSiteOrWindow(string sitePattern, string? activeUrl, string? windowTitle)
        {
            if (!string.IsNullOrWhiteSpace(activeUrl) &&
                ActionService.IsUrlAllowedByWhitelist(activeUrl, new[] { sitePattern }))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(windowTitle) &&
                windowTitle.Contains(sitePattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }
    }
}
