using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;

namespace Caiqelle.Services.Actions
{
    internal sealed record UiaFormDetectionResult(
        IReadOnlyList<DetectedActionField> EmptyFields,
        IReadOnlySet<string> FilledFieldIds);

    /// <summary>
    /// UI Automation を用いてアクティブウィンドウ内のフォーム入力欄（Edit 要素）を直接検知するモジュール
    /// </summary>
    internal static class UiaFormDetector
    {
        private static readonly UiaFormDetectionResult EmptyResult = new(
            Array.Empty<DetectedActionField>(),
            new HashSet<string>(StringComparer.Ordinal));

        private const int MaxScannedEditElements = 64;
        private const int UiaTimeoutMs = 250;

        private static readonly string[] IgnoredInputNames =
        {
            "address and search bar", "アドレスと検索バー", "アドレス バー", "アドレスバー",
            "search with google or enter address", "google で検索、または url を入力",
            "検索または url を入力", "search or enter address",
            "検索", "search", "find in page", "ページ内を検索"
        };

        /// <summary>
        /// UIA 探索をタイムアウト付きで実行し、未入力のフォーム欄一覧と既に入力値が入っている項目 ID 一覧を返す
        /// </summary>
        public static async Task<UiaFormDetectionResult> DetectAsync(
            IntPtr hwnd,
            string windowTitle,
            Rectangle windowBounds,
            IReadOnlyList<ActionFieldMapping> mappings,
            string? currentUrl)
        {
            if (hwnd == IntPtr.Zero || mappings == null || mappings.Count == 0)
            {
                return EmptyResult;
            }
            if (ActionService.IsExcludedSystemDialogTitle(windowTitle))
            {
                return EmptyResult;
            }

            var scanTask = Task.Run(() => DetectCore(hwnd, windowBounds, mappings, currentUrl));
            var completed = await Task.WhenAny(scanTask, Task.Delay(UiaTimeoutMs));
            if (completed != scanTask)
            {
                return EmptyResult;
            }

            try
            {
                return await scanTask;
            }
            catch
            {
                return EmptyResult;
            }
        }

        private static UiaFormDetectionResult DetectCore(
            IntPtr hwnd,
            Rectangle windowBounds,
            IReadOnlyList<ActionFieldMapping> mappings,
            string? currentUrl)
        {
            // 有効なマッピングを前処理
            var parsed = new List<(ActionFieldMapping Mapping, string PlainValue, string[] Keywords, bool IsSiteSpecific)>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in mappings)
            {
                if (m == null || string.IsNullOrWhiteSpace(m.Id) || !seenIds.Add(m.Id)) continue;
                string sitePattern = m.SitePattern?.Trim() ?? string.Empty;
                bool isSiteSpecific = !string.IsNullOrEmpty(sitePattern);
                if (isSiteSpecific && !ActionService.IsUrlAllowedByWhitelist(currentUrl, new[] { sitePattern }))
                {
                    continue;
                }

                string plain = m.PlainValue;
                if (string.IsNullOrWhiteSpace(m.Keywords) || string.IsNullOrEmpty(plain)) continue;

                var kws = ActionService.ParseNormalizedActionKeywords(m.Keywords)
                    .Select(k => k.Display)
                    .ToArray();
                if (kws.Length == 0) continue;

                parsed.Add((m, plain, kws, isSiteSpecific));
            }
            if (parsed.Count == 0) return EmptyResult;

            IUIAutomation? automation = null;
            IUIAutomationElement? root = null;
            IUIAutomationCondition? editCond = null;
            IUIAutomationElementArray? edits = null;

            var candidates = new List<(ActionFieldMapping Mapping, string PlainValue, string DisplayLabel, Point CenterPoint, bool IsExplicitPlaceholder, int Score)>();
            var filledFieldIds = new HashSet<string>(StringComparer.Ordinal);

            try
            {
                automation = UiaInterop.CreateAutomation();
                if (automation == null) return EmptyResult;

                root = automation.ElementFromHandle(hwnd);
                if (root == null) return EmptyResult;

                editCond = automation.CreatePropertyCondition(UiaInterop.PropControlType, UiaInterop.ControlTypeEdit);
                edits = root.FindAll(UiaInterop.TreeScopeSubtree, editCond);
                if (edits == null) return EmptyResult;

                int count = Math.Min(edits.Length, MaxScannedEditElements);
                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement? elem = null;
                    try
                    {
                        elem = edits.GetElement(i);
                        if (elem == null) continue;

                        // パスワード欄・無効・読み取り専用・画面外は必ず除外
                        if (UiaInterop.GetBoolProperty(elem, UiaInterop.PropIsPassword, false)) continue;
                        if (!UiaInterop.GetBoolProperty(elem, UiaInterop.PropIsEnabled, true)) continue;
                        if (UiaInterop.GetBoolProperty(elem, UiaInterop.PropIsOffscreen, false)) continue;
                        if (UiaInterop.GetBoolProperty(elem, UiaInterop.PropValueIsReadOnly, false)) continue;

                        if (!UiaInterop.TryGetBoundingRect(elem, out double left, out double top, out double width, out double height))
                        {
                            continue;
                        }
                        if (width < 20 || height < 12) continue;

                        // ブラウザ上部ツールバー（アドレスバー等）を除外
                        string? className = UiaInterop.GetStringProperty(elem, UiaInterop.PropClassName);
                        string? automationId = UiaInterop.GetStringProperty(elem, UiaInterop.PropAutomationId);
                        if (string.Equals(className, "OmniboxViewViews", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(automationId, "urlbar-input", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(automationId, "addressEditBox", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        // ウィンドウ領域外は除外
                        int cx = (int)Math.Round(left + Math.Min(width * 0.5, 80.0));
                        int cy = (int)Math.Round(top + height * 0.5);
                        if (cx < windowBounds.Left || cx > windowBounds.Right || cy < windowBounds.Top || cy > windowBounds.Bottom)
                        {
                            continue;
                        }

                        // ラベル候補文字列（Name / LabeledBy / HelpText）を収集
                        string labelCandidate = CollectLabelText(elem);
                        if (string.IsNullOrWhiteSpace(labelCandidate)) continue;
                        if (IgnoredInputNames.Any(ig => labelCandidate.Equals(ig, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }
                        if (ActionService.IsLikelyNonQuestionTitleOrSentence(labelCandidate))
                        {
                            continue;
                        }

                        // 既に入力値が入っている欄はスキップ（かつ UIA で入力済みを観測した ID として記録）
                        string? currentValue = UiaInterop.TryReadElementText(elem, maxLength: 256);
                        bool isExplicitPlaceholder = !string.IsNullOrWhiteSpace(currentValue) &&
                                                     ActionService.IsPlaceholderText(currentValue);
                        bool hasMeaningfulValue = !string.IsNullOrWhiteSpace(currentValue) && !isExplicitPlaceholder;

                        foreach (var pm in parsed)
                        {
                            int quality = ActionService.EvaluateKeywordMatchPublic(labelCandidate, pm.Keywords);
                            if (quality <= 0) continue;

                            if (hasMeaningfulValue)
                            {
                                filledFieldIds.Add(pm.Mapping.Id);
                                continue;
                            }

                            int score = (pm.IsSiteSpecific ? 5000 : 0)
                                        + 2000 // UIA 直接取得ボーナス
                                        + (quality * 100)
                                        - Math.Min(labelCandidate.Length, 40);

                            candidates.Add((pm.Mapping, pm.PlainValue, pm.Keywords[0], new Point(cx, cy), isExplicitPlaceholder, score));
                        }
                    }
                    finally
                    {
                        UiaInterop.ReleaseComSafely(elem);
                    }
                }
            }
            catch
            {
                return EmptyResult;
            }
            finally
            {
                UiaInterop.ReleaseComSafely(edits);
                UiaInterop.ReleaseComSafely(editCond);
                UiaInterop.ReleaseComSafely(root);
                UiaInterop.ReleaseComSafely(automation);
            }

            if (candidates.Count == 0)
            {
                return new UiaFormDetectionResult(Array.Empty<DetectedActionField>(), filledFieldIds);
            }

            // スコア降順でマッピング ID および座標の重複を除外して確定
            var results = new List<DetectedActionField>();
            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            var usedPoints = new List<Point>();

            foreach (var c in candidates.OrderByDescending(x => x.Score).ThenBy(x => x.CenterPoint.Y))
            {
                if (usedIds.Contains(c.Mapping.Id)) continue;
                if (usedPoints.Any(p => Math.Abs(p.X - c.CenterPoint.X) < 12 && Math.Abs(p.Y - c.CenterPoint.Y) < 12))
                {
                    continue;
                }

                results.Add(new DetectedActionField(
                    c.Mapping.Id,
                    c.DisplayLabel,
                    DpapiHelper.MaskValue(c.PlainValue),
                    c.PlainValue,
                    c.CenterPoint,
                    HasPlaceholder: c.IsExplicitPlaceholder,
                    SitePattern: c.Mapping.SitePattern?.Trim() ?? string.Empty));

                usedIds.Add(c.Mapping.Id);
                usedPoints.Add(c.CenterPoint);
            }

            return new UiaFormDetectionResult(
                results.OrderBy(r => r.TargetScreenPoint.Y).ToList(),
                filledFieldIds);
        }

        private static string CollectLabelText(IUIAutomationElement elem)
        {
            string? name = UiaInterop.GetStringProperty(elem, UiaInterop.PropName);
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name.Trim();
            }

            // LabeledBy 要素の Name を参照
            object? labeledByObj = null;
            try
            {
                elem.GetCurrentPropertyValue(UiaInterop.PropLabeledBy, out labeledByObj);
                if (labeledByObj is IUIAutomationElement labelElem)
                {
                    string? lbName = UiaInterop.GetStringProperty(labelElem, UiaInterop.PropName);
                    if (!string.IsNullOrWhiteSpace(lbName))
                    {
                        return lbName.Trim();
                    }
                }
            }
            catch { }
            finally
            {
                UiaInterop.ReleaseComSafely(labeledByObj);
            }

            string? helpText = UiaInterop.GetStringProperty(elem, UiaInterop.PropHelpText);
            return string.IsNullOrWhiteSpace(helpText) ? string.Empty : helpText.Trim();
        }
    }
}
