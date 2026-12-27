using System;
using System.Collections.Generic;
using System.Drawing;

namespace Caiqelle.Services.Translation
{
    /// <summary>
    /// ローカル翻訳でサポートする言語一覧（M2M100-418M / MIT ライセンス対応）
    /// </summary>
    public enum TranslationLanguage
    {
        Auto = 0,
        Japanese = 1,
        English = 2,
        ChineseSimplified = 3,
        ChineseTraditional = 4,
        Korean = 5,
        French = 6,
        German = 7,
        Spanish = 8,
        Italian = 9,
        Portuguese = 10,
        Russian = 11
    }

    /// <summary>
    /// 翻訳処理の実行結果ステータス
    /// </summary>
    public enum TranslationStatus
    {
        Succeeded = 0,
        ModelNotInstalled = 1,
        EngineNotImplemented = 2,
        SameLanguageSkipped = 3,
        EmptyInput = 4,
        Cancelled = 5,
        Failed = 6
    }

    /// <summary>
    /// 翻訳言語のメタ情報（UI 表示名・ISO コード・M2M100 モデル言語コード）
    /// </summary>
    public sealed record TranslationLanguageInfo(
        TranslationLanguage Language,
        string DisplayName,
        string IsoCode,
        string ModelLanguageCode);

    /// <summary>
    /// サポート言語の定義および M2M100 言語コード解決カタログ
    /// </summary>
    public static class TranslationLanguageCatalog
    {
        private static readonly IReadOnlyList<TranslationLanguageInfo> AllInfos = new[]
        {
            new TranslationLanguageInfo(TranslationLanguage.Auto,               "自動検出",       "auto",    string.Empty),
            new TranslationLanguageInfo(TranslationLanguage.Japanese,           "日本語",         "ja",      "ja"),
            new TranslationLanguageInfo(TranslationLanguage.English,            "英語",           "en",      "en"),
            new TranslationLanguageInfo(TranslationLanguage.ChineseSimplified,  "中国語 (簡体)",  "zh-Hans", "zh"),
            new TranslationLanguageInfo(TranslationLanguage.ChineseTraditional, "中国語 (繁体)",  "zh-Hant", "zh"),
            new TranslationLanguageInfo(TranslationLanguage.Korean,             "韓国語",         "ko",      "ko"),
            new TranslationLanguageInfo(TranslationLanguage.French,             "フランス語",     "fr",      "fr"),
            new TranslationLanguageInfo(TranslationLanguage.German,             "ドイツ語",       "de",      "de"),
            new TranslationLanguageInfo(TranslationLanguage.Spanish,            "スペイン語",     "es",      "es"),
            new TranslationLanguageInfo(TranslationLanguage.Italian,            "イタリア語",     "it",      "it"),
            new TranslationLanguageInfo(TranslationLanguage.Portuguese,         "ポルトガル語",   "pt",      "pt"),
            new TranslationLanguageInfo(TranslationLanguage.Russian,            "ロシア語",       "ru",      "ru")
        };

        private static readonly Dictionary<TranslationLanguage, TranslationLanguageInfo> ByLanguage = BuildLanguageMap();
        private static readonly Dictionary<string, TranslationLanguage> ByModelCode = BuildModelCodeMap();

        public static IReadOnlyList<TranslationLanguageInfo> SourceLanguages => AllInfos;

        public static IReadOnlyList<TranslationLanguageInfo> TargetLanguages { get; } = BuildTargetLanguages();

        public static TranslationLanguageInfo GetInfo(TranslationLanguage language)
        {
            return ByLanguage.TryGetValue(language, out var info)
                ? info
                : ByLanguage[TranslationLanguage.English];
        }

        public static string GetModelLanguageCode(TranslationLanguage language)
        {
            return GetInfo(language).ModelLanguageCode;
        }

        /// <summary>
        /// M2M100 トークナイザの言語トークン表記（例: "__ja__", "__en__"）を返す
        /// </summary>
        public static string GetM2M100LangToken(TranslationLanguage language)
        {
            string code = GetModelLanguageCode(language);
            return string.IsNullOrEmpty(code) ? string.Empty : $"__{code}__";
        }

        public static bool TryFromModelLanguageCode(string? modelCode, out TranslationLanguage language)
        {
            language = TranslationLanguage.Auto;
            if (string.IsNullOrWhiteSpace(modelCode)) return false;
            return ByModelCode.TryGetValue(modelCode.Trim(), out language);
        }

        public static bool IsValidTargetLanguage(TranslationLanguage language)
        {
            return language != TranslationLanguage.Auto && ByLanguage.ContainsKey(language);
        }

        private static Dictionary<TranslationLanguage, TranslationLanguageInfo> BuildLanguageMap()
        {
            var dict = new Dictionary<TranslationLanguage, TranslationLanguageInfo>(AllInfos.Count);
            foreach (var info in AllInfos)
            {
                dict[info.Language] = info;
            }
            return dict;
        }

        private static Dictionary<string, TranslationLanguage> BuildModelCodeMap()
        {
            var dict = new Dictionary<string, TranslationLanguage>(StringComparer.OrdinalIgnoreCase);
            foreach (var info in AllInfos)
            {
                if (!string.IsNullOrEmpty(info.ModelLanguageCode) && !dict.ContainsKey(info.ModelLanguageCode))
                {
                    dict[info.ModelLanguageCode] = info.Language;
                }
            }
            return dict;
        }

        private static IReadOnlyList<TranslationLanguageInfo> BuildTargetLanguages()
        {
            var list = new List<TranslationLanguageInfo>(AllInfos.Count - 1);
            foreach (var info in AllInfos)
            {
                if (info.Language != TranslationLanguage.Auto)
                {
                    list.Add(info);
                }
            }
            return list;
        }
    }

    /// <summary>
    /// テキスト翻訳リクエスト
    /// </summary>
    public sealed record TranslationRequest(
        string Text,
        TranslationLanguage SourceLanguage = TranslationLanguage.Auto,
        TranslationLanguage TargetLanguage = TranslationLanguage.Japanese,
        bool PreserveLineBreaks = true,
        bool AutoFlipSameLanguage = false);

    /// <summary>
    /// 単一チャンクの推論結果
    /// </summary>
    public sealed record TranslationChunkResult(
        TranslationStatus Status,
        string TranslatedText,
        string? ErrorMessage = null);

    /// <summary>
    /// テキスト翻訳結果
    /// </summary>
    public sealed record TranslationResult(
        TranslationStatus Status,
        string OriginalText,
        string TranslatedText,
        TranslationLanguage DetectedSourceLanguage,
        TranslationLanguage EffectiveTargetLanguage,
        bool FromCache = false,
        string? ErrorMessage = null)
    {
        public bool IsSuccess => Status == TranslationStatus.Succeeded || Status == TranslationStatus.SameLanguageSkipped;
    }

    /// <summary>
    /// 座標付き OCR 行から段落単位へ結合されたテキストブロック
    /// </summary>
    public sealed record OcrTextBlock(
        string Text,
        Rectangle Bounds,
        IReadOnlyList<OcrLineBox> SourceLines);

    /// <summary>
    /// 画面翻訳オーバーレイ表示用の座標付き翻訳結果ブロック
    /// </summary>
    public sealed record TranslatedBlock(
        string OriginalText,
        string TranslatedText,
        Rectangle Bounds,
        TranslationLanguage DetectedSourceLanguage,
        TranslationLanguage EffectiveTargetLanguage,
        TranslationStatus Status,
        bool FromCache = false,
        string? ErrorMessage = null);

    /// <summary>
    /// 画面画像／OCR 行一覧に対する一括翻訳結果
    /// </summary>
    public sealed record ScreenTranslationResult(
        TranslationStatus Status,
        IReadOnlyList<TranslatedBlock> Blocks,
        string CombinedOriginalText,
        string CombinedTranslatedText,
        string? ErrorMessage = null)
    {
        public bool IsSuccess => Status == TranslationStatus.Succeeded || Status == TranslationStatus.SameLanguageSkipped;
    }
}
