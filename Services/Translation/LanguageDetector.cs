using System;
using System.Collections.Generic;

namespace Caiqelle.Services.Translation
{
    /// <summary>
    /// 外部依存なし・完全ローカルで動作する軽量言語自動判定モジュール
    /// </summary>
    public static class LanguageDetector
    {
        private static readonly HashSet<char> SimplifiedSpecificChars = new(
            "这国学会时为发们对说与里来进经个没关问题体机电数据软件译简语汉点动处实书网车东门长见马风鱼鸟龙");

        private static readonly HashSet<char> TraditionalSpecificChars = new(
            "這國學會時為發們對說與裡來進經個沒關問題體機電數據軟譯繁語漢點動處實書網車東門長見馬風魚鳥龍");

        private static readonly HashSet<string> FrenchStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "le", "la", "les", "des", "une", "est", "sont", "pour", "avec", "dans", "pas", "que", "qui", "vous", "nous", "bonjour", "merci"
        };

        private static readonly HashSet<string> GermanStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "der", "die", "das", "und", "ist", "sind", "nicht", "mit", "für", "auf", "ein", "eine", "ich", "sie", "wir", "hallo", "danke"
        };

        private static readonly HashSet<string> SpanishStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "el", "los", "las", "una", "para", "con", "por", "que", "como", "pero", "muy", "hola", "gracias", "está", "son", "del"
        };

        private static readonly HashSet<string> ItalianStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "il", "gli", "della", "delle", "che", "non", "per", "con", "sono", "ciao", "grazie", "questo", "questa", "anche", "come"
        };

        private static readonly HashSet<string> PortugueseStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "não", "com", "para", "uma", "por", "mais", "como", "você", "obrigado", "olá", "isto", "muito", "também", "pelos", "das"
        };

        private static readonly HashSet<string> EnglishStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "is", "are", "was", "were", "that", "this", "with", "for", "from", "have", "has", "not", "you", "your", "hello"
        };

        /// <summary>
        /// テキストの Unicode 文字種・特徴字・単語頻度から言語を推定する
        /// </summary>
        public static TranslationLanguage Detect(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return TranslationLanguage.English;
            }

            int hiraganaKatakana = 0;
            int hangul = 0;
            int cyrillic = 0;
            int cjkIdeograph = 0;
            int simplifiedHits = 0;
            int traditionalHits = 0;
            int latin = 0;

            int germanAccent = 0;
            int spanishAccent = 0;
            int portugueseAccent = 0;
            int frenchAccent = 0;

            foreach (char ch in text)
            {
                if ((ch >= '\u3040' && ch <= '\u309F') || // ひらがな
                    (ch >= '\u30A0' && ch <= '\u30FF') || // カタカナ
                    (ch >= '\uFF66' && ch <= '\uFF9D'))   // 半角カタカナ
                {
                    hiraganaKatakana++;
                }
                else if ((ch >= '\uAC00' && ch <= '\uD7AF') || // ハングル音節
                         (ch >= '\u1100' && ch <= '\u11FF') ||
                         (ch >= '\u3130' && ch <= '\u318F'))
                {
                    hangul++;
                }
                else if (ch >= '\u0400' && ch <= '\u04FF') // キリル文字
                {
                    cyrillic++;
                }
                else if ((ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF'))
                {
                    cjkIdeograph++;
                    if (SimplifiedSpecificChars.Contains(ch)) simplifiedHits++;
                    if (TraditionalSpecificChars.Contains(ch)) traditionalHits++;
                }
                else if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '\u00C0' && ch <= '\u017F'))
                {
                    latin++;
                    switch (char.ToLowerInvariant(ch))
                    {
                        case 'ß':
                            germanAccent += 3;
                            break;
                        case 'ä':
                        case 'ö':
                        case 'ü':
                            germanAccent += 2;
                            break;
                        case 'ñ':
                            spanishAccent += 3;
                            break;
                        case 'ã':
                        case 'õ':
                            portugueseAccent += 3;
                            break;
                        case 'œ':
                        case 'æ':
                        case 'ê':
                        case 'ë':
                        case 'î':
                        case 'ï':
                        case 'û':
                        case 'ù':
                        case 'è':
                            frenchAccent += 2;
                            break;
                    }
                }
                else if (ch == '¿' || ch == '¡')
                {
                    spanishAccent += 3;
                }
            }

            // 1. かなが存在すれば日本語（漢字混じりでも確実に日本語と判定）
            if (hiraganaKatakana > 0 && hiraganaKatakana + cjkIdeograph >= Math.Max(1, latin / 3))
            {
                return TranslationLanguage.Japanese;
            }

            // 2. ハングル優勢なら韓国語
            if (hangul > 0 && hangul >= cjkIdeograph && hangul * 2 >= latin)
            {
                return TranslationLanguage.Korean;
            }

            // 3. キリル文字優勢ならロシア語
            if (cyrillic > 0 && cyrillic >= latin)
            {
                return TranslationLanguage.Russian;
            }

            // 4. かな無しの漢字優勢なら中国語（簡体 / 繁体）
            if (cjkIdeograph > 0 && cjkIdeograph * 2 >= latin)
            {
                return traditionalHits > simplifiedHits
                    ? TranslationLanguage.ChineseTraditional
                    : TranslationLanguage.ChineseSimplified;
            }

            // 5. ラテン文字系（英・仏・独・西・伊・葡）をアクセント文字＋ストップワードで判定
            if (latin > 0)
            {
                return DetectLatinLanguage(text, frenchAccent, germanAccent, spanishAccent, portugueseAccent);
            }

            return TranslationLanguage.English;
        }

        /// <summary>
        /// 判定済み元言語と設定訳先言語が同一だった場合に、自動反転設定に応じて実効訳先言語を決定する
        /// </summary>
        public static TranslationLanguage ResolveEffectiveTargetLanguage(
            TranslationLanguage detectedSource,
            TranslationLanguage requestedTarget,
            bool autoFlipSameLanguage)
        {
            TranslationLanguage normalizedTarget = TranslationLanguageCatalog.IsValidTargetLanguage(requestedTarget)
                ? requestedTarget
                : TranslationLanguage.Japanese;

            if (!autoFlipSameLanguage || detectedSource != normalizedTarget)
            {
                return normalizedTarget;
            }

            return detectedSource == TranslationLanguage.Japanese
                ? TranslationLanguage.English
                : TranslationLanguage.Japanese;
        }

        private static TranslationLanguage DetectLatinLanguage(
            string text,
            int frenchScore,
            int germanScore,
            int spanishScore,
            int portugueseScore)
        {
            int englishScore = 0;
            int italianScore = 0;

            var words = ExtractLatinWords(text);
            foreach (string w in words)
            {
                if (EnglishStopWords.Contains(w)) englishScore += 2;
                if (FrenchStopWords.Contains(w)) frenchScore += 2;
                if (GermanStopWords.Contains(w)) germanScore += 2;
                if (SpanishStopWords.Contains(w)) spanishScore += 2;
                if (ItalianStopWords.Contains(w)) italianScore += 2;
                if (PortugueseStopWords.Contains(w)) portugueseScore += 2;
            }

            // 同点時は最も利用頻度の高い英語を優先する
            TranslationLanguage bestLang = TranslationLanguage.English;
            int bestScore = englishScore;

            void TryCandidate(TranslationLanguage lang, int score)
            {
                if (score > bestScore)
                {
                    bestScore = score;
                    bestLang = lang;
                }
            }

            TryCandidate(TranslationLanguage.French, frenchScore);
            TryCandidate(TranslationLanguage.German, germanScore);
            TryCandidate(TranslationLanguage.Spanish, spanishScore);
            TryCandidate(TranslationLanguage.Italian, italianScore);
            TryCandidate(TranslationLanguage.Portuguese, portugueseScore);

            return bestLang;
        }

        private static List<string> ExtractLatinWords(string text)
        {
            var words = new List<string>();
            int start = -1;
            for (int i = 0; i <= text.Length; i++)
            {
                bool isWordChar = i < text.Length && (char.IsLetter(text[i]) || text[i] == '\'');
                if (isWordChar)
                {
                    if (start < 0) start = i;
                }
                else if (start >= 0)
                {
                    int len = i - start;
                    if (len >= 2 && len <= 24)
                    {
                        words.Add(text.Substring(start, len));
                    }
                    start = -1;
                }
            }
            return words;
        }
    }
}
