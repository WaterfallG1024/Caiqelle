using System;
using System.Collections.Generic;
using System.Drawing;

namespace Caiqelle.Services
{
    /// <summary>
    /// Action 検知種別
    /// </summary>
    public enum ActionKind
    {
        FormFill = 0,
        PromptExpand = 1,
        ErrorAssist = 2
    }

    public record DetectedActionField(
        string FieldId,
        string Label,
        string MaskedValue,
        string PlainValue,
        Point TargetScreenPoint,
        bool HasPlaceholder = false,
        string SitePattern = "");

    /// <summary>
    /// 入力中トリガー文字から検知されたプロンプト展開候補
    /// </summary>
    public record DetectedPromptMatch(
        string SnippetId,
        string Trigger,
        string Title,
        string PlainPrompt,
        int TriggerLength,
        IntPtr TargetHwnd,
        string SitePattern = "");

    /// <summary>
    /// 画面上のエラーメッセージ・スタックトレース検知結果
    /// </summary>
    public record DetectedErrorMatch(
        string ErrorCode,
        string DisplaySummary,
        string CopyText,
        string SanitizedSearchQuery,
        string Signature);

    /// <summary>
    /// CaiqelleBar へ通知される統一 Action コンテキスト
    /// </summary>
    public record ActionDetectionContext(
        IntPtr WindowHwnd,
        string WindowTitle,
        IReadOnlyList<DetectedActionField> Fields,
        ActionKind Kind = ActionKind.FormFill,
        string? SummaryTextH = null,
        string? SummaryTextV = null,
        string? PrimaryButtonText = null,
        string? SecondaryButtonText = null,
        DetectedPromptMatch? PromptMatch = null,
        DetectedErrorMatch? ErrorMatch = null)
    {
        public string EffectiveSummaryTextH
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(SummaryTextH)) return SummaryTextH;
                if (Kind == ActionKind.FormFill)
                {
                    if (Fields.Count == 1) return $"{Fields[0].Label} を検出";
                    if (Fields.Count > 1) return $"{Fields[0].Label} など {Fields.Count}件を検出";
                    return "フォームを検出";
                }
                if (Kind == ActionKind.PromptExpand && PromptMatch != null)
                {
                    return $"プロンプト: {PromptMatch.Title}";
                }
                if (Kind == ActionKind.ErrorAssist && ErrorMatch != null)
                {
                    return $"エラー: {ErrorMatch.DisplaySummary}";
                }
                return "アクションを検出";
            }
        }

        public string EffectiveSummaryTextV
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(SummaryTextV)) return SummaryTextV;
                if (Kind == ActionKind.FormFill) return $"{Fields.Count}件検出";
                if (Kind == ActionKind.PromptExpand && PromptMatch != null) return PromptMatch.Trigger;
                if (Kind == ActionKind.ErrorAssist && ErrorMatch != null)
                {
                    return string.IsNullOrWhiteSpace(ErrorMatch.ErrorCode) ? "エラー" : ErrorMatch.ErrorCode;
                }
                return "検出";
            }
        }

        public string EffectivePrimaryButtonText => !string.IsNullOrWhiteSpace(PrimaryButtonText)
            ? PrimaryButtonText
            : Kind switch
            {
                ActionKind.FormFill => "入力",
                ActionKind.PromptExpand => "展開",
                ActionKind.ErrorAssist => "コピー",
                _ => "実行"
            };

        public string? EffectiveSecondaryButtonText => !string.IsNullOrWhiteSpace(SecondaryButtonText)
            ? SecondaryButtonText
            : Kind == ActionKind.ErrorAssist ? "検索" : null;
    }
}
