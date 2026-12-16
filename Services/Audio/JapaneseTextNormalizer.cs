using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// 日本語文字起こしテキストの後処理正規化（漢数字 → アラビア数字変換）。
    /// ReazonSpeech が出力しやすい漢数字表記を、一般的な熟語・慣用句を保護しつつ自然なアラビア数字へ変換する。
    /// </summary>
    public static class JapaneseTextNormalizer
    {
        // 漢数字の連続マッチ（〇, 零, 一〜九, 十, 百, 千, 万, 億）
        private static readonly Regex KanjiNumberRegex = new(
            @"[〇零一二三四五六七八九十百千万億]+",
            RegexOptions.Compiled);

        // 変換を許可する直後の助数詞・単位（単独 1 文字漢数字や「十」「百」の直後チェック用）
        private static readonly Regex CounterSuffixRegex = new(
            @"^(?:年間|年|ヶ月|か月|カ月|箇月|月|日間|日|時間|時|分間|分前|分後|分|秒間|秒|円|ドル|ユーロ|個|回|件|名|人|歳|才|階|号|番|度|位|等|勝|敗|歩|曲|話|章|節|行|列|文字|畳|坪|杯|匹|頭|羽|組|棟|足|着|袋|箱|缶|瓶|粒|滴|通|ページ|頁|割|％|%|パーセント|倍|社|点|枚|本|台|冊|軒|箇所|か所|週間|週|メートル|キロメートル|キログラム|キロ|センチ|ミリ|グラム|リットル|バイト|ギガ|メガ|ヘルツ|万|億|つ)",
            RegexOptions.Compiled);

        // 単独「十分」が時間（10分）として使われている場合の直後語
        private static readonly Regex TenMinutesSuffixRegex = new(
            @"^(?:間|前|後|程度|くらい|ぐらい|ほど|以内|以上|未満|弱|強|半|過ぎ|ごろ|頃)",
            RegexOptions.Compiled);

        // 保護すべき熟語・慣用句（直後文字列チェック）
        private static readonly Dictionary<string, string[]> ProtectedNextPrefixes = new()
        {
            ["一"] = new[]
            {
                "緒", "番", "般", "応", "度", "部", "覧", "旦", "致", "貫",
                "生", "瞬", "方", "見", "括", "連", "定", "斉", "律", "様",
                "概", "切", "通り", "時的", "人", "体", "気", "心", "層", "段",
                "流", "面", "員", "種", "例", "端", "環", "助", "歩", "息", "旦"
            },
            ["二"] = new[] { "人", "重", "次", "度", "言", "の次" },
            ["三"] = new[] { "重", "次", "角", "者" },
            ["四"] = new[] { "捨五入", "角", "季", "方", "面" },
            ["五"] = new[] { "感", "臓" },
            ["六"] = new[] { "感" },
            ["七"] = new[] { "五三", "転び" },
            ["八"] = new[] { "方", "百屋" },
            ["九"] = new[] { "死" },
            ["十"] = new[] { "中八九", "人十色", "字" },
            ["百"] = new[] { "均", "科", "姓", "貨", "戦" },
            ["千"] = new[] { "里", "差万別", "万" },
            ["万"] = new[] { "全", "能", "が一", "人", "歳", "年", "一" }
        };

        // 直前文字が熟語の一部である場合は変換しない（例: 数百, 数千, 統一, 唯一, 万一, 第一 など）
        private static readonly HashSet<char> ProtectedPrevChars = new()
        {
            '数', '統', '唯', '単', '画', '随', '万', '第', '約' // ※「約」は別処理で許可するため後述
        };

        static JapaneseTextNormalizer()
        {
            // 「約三百」などは変換したいので「約」は除外
            ProtectedPrevChars.Remove('約');
        }

        // 途中切れ・接続助詞で終わっている語尾（句点「。」ではなく読点「、」でつなぐべきパターン）
        private static readonly string[] ContinuationEndings =
        {
            "けれども", "けれど", "けど", "ので", "のに", "ながら", "たり", "から",
            "ても", "でも", "って", "という", "および", "または", "そして", "しかし",
            "ですが", "ますが", "でしたが", "ましたが", "けれど",
            "て", "で", "が", "し", "ば", "と", "を", "に", "へ", "は", "も", "の"
        };

        // 文末の終止表現（句点「。」を自然に付与すべきパターン）
        private static readonly string[] SentenceEndings =
        {
            "ませんでした", "ましたね", "ましたよ", "ましたか", "ました",
            "ませんか", "ません", "でしょうか", "でしょう",
            "でしたか", "でした", "ですね", "ですよ", "ですか", "です",
            "ますね", "ますよ", "ますか", "ます",
            "ください", "下さい", "ましょう", "ございます",
            "てしまった", "てしまう", "ていた", "ている", "てある", "ておく",
            "だった", "である", "だろう", "と思う", "思います",
            "ない", "たい", "した", "った", "んだ", "よね", "だね", "だよ", "かな"
        };

        // 人数・金額・数量などの 4 桁以上数値に 3 桁区切りカンマを付与する正規表現（西暦「年」や番号系は対象外）
        private static readonly Regex GroupableNumberRegex = new(
            @"(?<![0-9,\.])(\d{4,})(?=(?:\.\d+)?(?:円|ドル|ユーロ|ポンド|ウォン|人|名|件|個|回|社|点|枚|本|台|冊|軒|箇所|か所|世帯|票|口|株|文字|バイト|メートル|キロメートル|キログラム|グラム|リットル))",
            RegexOptions.Compiled);

        // 重複句読点・不自然な空白の正規化
        private static readonly Regex MultiCommaRegex = new(@"、{2,}", RegexOptions.Compiled);
        private static readonly Regex MultiPeriodRegex = new(@"。{2,}", RegexOptions.Compiled);
        private static readonly Regex MixedPunctRegex = new(@"(?:、。|。、)", RegexOptions.Compiled);
        private static readonly Regex JapaneseInnerSpaceRegex = new(@"(?<=[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}、。])[\u0020\u3000]+(?=[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}])", RegexOptions.Compiled);

        // ReazonSpeech で頻出する安全な単語変換補正辞書（誤変換・表記ゆれを自然に統一）
        private static readonly (string From, string To)[] WordCorrections =
        {
            ("文字起し", "文字起こし"),
            ("クリップボート", "クリップボード"),
            ("クリップ ボード", "クリップボード"),
            ("バック グラウンド", "バックグラウンド"),
            ("リアル タイム", "リアルタイム"),
            ("スクリーン ショット", "スクリーンショット"),
            ("エーアイ", "AI"),
            ("ユーアイ", "UI"),
            ("シーピーユー", "CPU"),
            ("ジーピーユー", "GPU"),
            ("エヌピーユー", "NPU"),
            ("エーピーアイ", "API"),
            ("ユーアールエル", "URL"),
            ("ピーディーエフ", "PDF"),
            ("シーエスブイ", "CSV"),
            ("エスアールティー", "SRT"),
            ("エムピースリー", "MP3"),
            ("ウィンドウズ", "Windows"),
            ("チャットジーピーティー", "ChatGPT"),
            ("ギットハブ", "GitHub"),
            ("ユーチューブ", "YouTube"),
            ("グーグル", "Google")
        };

        /// <summary>
        /// 文字起こしテキストの漢数字→アラビア数字変換、金額・人数等へのカンマ付与、単語変換補正を行う
        /// </summary>
        public static string NormalizeTranscript(string text, bool appendTerminalPunctuation = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return text;

            string trimmed = text.Trim();
            string normalized = KanjiNumberRegex.Replace(trimmed, match =>
            {
                string token = match.Value;
                int start = match.Index;
                int end = start + match.Length;
                char prevChar = start > 0 ? trimmed[start - 1] : '\0';
                string after = end < trimmed.Length ? trimmed.Substring(end) : string.Empty;

                if (ShouldPreserveAsIdiom(token, prevChar, after))
                {
                    return token;
                }

                // 1. 「〇」「零」を含む連続表記（例: 二〇二六, 一〇五）→ 単純桁置換
                if (token.Length >= 2 && (token.Contains('〇') || token.Contains('零')) && !ContainsUnitChar(token))
                {
                    return ConvertPositionalDigits(token);
                }

                // 2. 単独の「万」「億」「千」は数詞ではなく熟語の一部になりやすいため、直後に単位がない限り保護
                if (token.Length == 1 && (token[0] == '万' || token[0] == '億'))
                {
                    return token;
                }

                // 3. 位取り語（十, 百, 千, 万, 億）を含む 2 文字以上の漢数字（例: 二十五, 三百五十, 二千二十六, 一万二千）
                bool hasUnit = ContainsUnitChar(token);
                bool hasCounterAfter = CounterSuffixRegex.IsMatch(after);

                // 「十分」単独は「じゅうぶん」として保護（直後に「間」「前」等がある場合は 10分 として変換）
                if (token == "十" && after.StartsWith("分", StringComparison.Ordinal))
                {
                    string afterFun = after.Length > 1 ? after.Substring(1) : string.Empty;
                    if (!TenMinutesSuffixRegex.IsMatch(afterFun))
                    {
                        return token;
                    }
                }

                // 単独「人」が直後の場合: 一人・二人は保護、三人以上は 3人 へ変換
                bool isPersonCounter = after.StartsWith("人", StringComparison.Ordinal);

                if (hasUnit && token.Length >= 2)
                {
                    if (TryParseKanjiNumber(token, out long val))
                    {
                        return val.ToString();
                    }
                }

                // 4. 助数詞・単位直前の漢数字（例: 三月, 五分, 百円, 十個, 三人）
                if (hasCounterAfter || (isPersonCounter && token != "一" && token != "二"))
                {
                    if (TryParseKanjiNumber(token, out long val))
                    {
                        return val.ToString();
                    }
                }

                return token;
            });

            // 人数・金額・数量などの 4 桁以上数値に 3 桁区切りカンマを付与
            normalized = FormatGroupedNumbers(normalized);

            // よくある単語の誤変換・表記ゆれ・重複句読点を補正
            normalized = ApplyWordCorrections(normalized);

            // フィラー除去オプションが ON の場合、独立したフィラー（「えーと」「あのー」等）を除去
            if (IsRemoveFillersEnabled)
            {
                normalized = RemoveFillers(normalized);
            }

            if (appendTerminalPunctuation)
            {
                normalized = EnsureTerminalPunctuation(normalized);
            }

            return normalized;
        }

        /// <summary>
        /// 金額・人数・数量を表す 4 桁以上の数値に 3 桁区切りカンマを付与する（西暦「年」等は付与しない）
        /// </summary>
        public static string FormatGroupedNumbers(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return GroupableNumberRegex.Replace(text, match =>
            {
                if (long.TryParse(match.Groups[1].Value, out long value))
                {
                    return value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
                }
                return match.Value;
            });
        }

        private static volatile bool _isRemoveFillersEnabled = false;

        /// <summary>
        /// フィラー（「えーと」「あのー」等）の自動除去が有効かどうか（スレッドセーフ）
        /// </summary>
        public static bool IsRemoveFillersEnabled
        {
            get => _isRemoveFillersEnabled;
            set => _isRemoveFillersEnabled = value;
        }

        // 文頭・読点・改行直後の独立したフィラーのみにマッチ（通常の単語「あの人」「その件」等は保護）
        private static readonly Regex IndependentFillerRegex = new(
            @"(?:(?<=^)|(?<=[、。！？\n\r\s]))(?:えーっと|えーと|えっと|えー|あのー|あのう|うーん|うーんと|まあ|まぁ|そのー)(?:[、,\s]+|(?=$))",
            RegexOptions.Compiled);

        /// <summary>
        /// 会話中の独立したフィラー（「えーと」「あのー」等）を安全に除去する
        /// </summary>
        public static string RemoveFillers(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return text;
            string cleaned = IndependentFillerRegex.Replace(text, string.Empty);
            cleaned = MultiCommaRegex.Replace(cleaned, "、");
            return cleaned.TrimStart('、', ' ').Trim();
        }

        private static volatile (string From, string To)[] _customReplacements = Array.Empty<(string, string)>();

        /// <summary>
        /// ユーザー辞書テキストから「誤変換=>正解」形式の置換ルールを設定する（スレッドセーフ）
        /// </summary>
        public static void SetCustomReplacements(string? rawDictionaryText)
        {
            if (string.IsNullOrWhiteSpace(rawDictionaryText))
            {
                _customReplacements = Array.Empty<(string, string)>();
                return;
            }

            var list = new List<(string From, string To)>();
            var lines = rawDictionaryText.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                int sep = line.IndexOf("=>", StringComparison.Ordinal);
                if (sep <= 0) continue;

                string from = line.Substring(0, sep).Trim();
                string to = line.Substring(sep + 2).Trim();
                if (!string.IsNullOrEmpty(from) && !string.IsNullOrEmpty(to) && !string.Equals(from, to, StringComparison.Ordinal))
                {
                    list.Add((from, to));
                }
            }

            list.Sort((a, b) => b.From.Length.CompareTo(a.From.Length));
            _customReplacements = list.ToArray();
        }

        /// <summary>
        /// ユーザー辞書テキストから Sherpa-ONNX ホットワード用の単語リストを抽出する。
        /// ・「単語のみ」行はそのまま登録
        /// ・「誤変換=>正解」行は正解側を登録
        /// </summary>
        public static IReadOnlyList<string> ExtractHotwords(string? rawDictionaryText)
        {
            if (string.IsNullOrWhiteSpace(rawDictionaryText))
            {
                return Array.Empty<string>();
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var words = new List<string>();
            var lines = rawDictionaryText.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                string word;
                int sep = line.IndexOf("=>", StringComparison.Ordinal);
                if (sep >= 0)
                {
                    word = line.Substring(sep + 2).Trim();
                }
                else
                {
                    word = line;
                }

                if (!string.IsNullOrEmpty(word) && seen.Add(word))
                {
                    words.Add(word);
                }
            }

            return words;
        }

        /// <summary>
        /// 頻出する誤変換・表記ゆれ・重複句読点・日本語間の不要スペースを補正する
        /// </summary>
        public static string ApplyWordCorrections(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;

            string result = text;
            var custom = _customReplacements;
            for (int i = 0; i < custom.Length; i++)
            {
                var (from, to) = custom[i];
                if (result.Contains(from, StringComparison.Ordinal))
                {
                    result = result.Replace(from, to, StringComparison.Ordinal);
                }
            }

            foreach (var (from, to) in WordCorrections)
            {
                if (result.Contains(from, StringComparison.Ordinal))
                {
                    result = result.Replace(from, to, StringComparison.Ordinal);
                }
            }

            result = JapaneseInnerSpaceRegex.Replace(result, string.Empty);
            result = MultiCommaRegex.Replace(result, "、");
            result = MultiPeriodRegex.Replace(result, "。");
            result = MixedPunctRegex.Replace(result, "。");
            return result.Trim();
        }

        /// <summary>
        /// 文末が終止表現で終わっており句読点がない場合に句点「。」を付与する
        /// </summary>
        public static string EnsureTerminalPunctuation(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return text;
            string trimmed = text.TrimEnd();
            if (HasTerminalPunctuation(trimmed)) return trimmed;
            return ShouldEndWithPeriod(trimmed) ? trimmed + "。" : trimmed;
        }

        /// <summary>
        /// テキスト末尾にすでに句読点（。、！？!?）が付いているか判定する
        /// </summary>
        public static bool HasTerminalPunctuation(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            char last = text[^1];
            return last == '。' || last == '、' || last == '！' || last == '？' || last == '!' || last == '?';
        }

        /// <summary>
        /// 日本語の語尾から、文の区切りとして句点「。」を置くべきか（true）、読点「、」でつなぐべきか（false）を判定する
        /// </summary>
        public static bool ShouldEndWithPeriod(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string trimmed = text.TrimEnd();
            if (trimmed.Length < 2) return false;
            if (HasTerminalPunctuation(trimmed)) return false;

            // 先に「ですが」「ますが」などの逆接・接続表現を判定して途中切れとみなす
            foreach (string cont in ContinuationEndings)
            {
                if (trimmed.EndsWith(cont, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            foreach (string end in SentenceEndings)
            {
                if (trimmed.EndsWith(end, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ShouldPreserveAsIdiom(string token, char prevChar, string after)
        {
            if (prevChar != '\0' && ProtectedPrevChars.Contains(prevChar))
            {
                return true;
            }

            if (ProtectedNextPrefixes.TryGetValue(token, out var prefixes))
            {
                foreach (string prefix in prefixes)
                {
                    if (after.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            // 「四捨五入」「十中八九」「七五三」などの数字連続熟語
            if (token == "七五三" || token == "五分" && after.StartsWith("五分", StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        private static bool ContainsUnitChar(string token)
        {
            foreach (char c in token)
            {
                if (c == '十' || c == '百' || c == '千' || c == '万' || c == '億') return true;
            }
            return false;
        }

        private static string ConvertPositionalDigits(string token)
        {
            var sb = new StringBuilder(token.Length);
            foreach (char c in token)
            {
                int d = DigitValue(c);
                if (d < 0) return token;
                sb.Append((char)('0' + d));
            }
            return sb.ToString();
        }

        /// <summary>
        /// 位取り表記の漢数字（例: 二千二十六, 一万五千三百, 百五十, 十二）を数値へ変換する
        /// </summary>
        public static bool TryParseKanjiNumber(string token, out long result)
        {
            result = 0;
            if (string.IsNullOrEmpty(token)) return false;

            // 位取り文字がなく 2 文字以上の数字列（例: 二五 → 25、二〇二六 → 2026）
            if (!ContainsUnitChar(token))
            {
                long acc = 0;
                foreach (char c in token)
                {
                    int d = DigitValue(c);
                    if (d < 0) return false;
                    acc = acc * 10 + d;
                }
                result = acc;
                return true;
            }

            long total = 0;
            long section = 0;
            long currentDigit = 0;
            bool hasCurrentDigit = false;

            foreach (char c in token)
            {
                int d = DigitValue(c);
                if (d >= 0)
                {
                    currentDigit = hasCurrentDigit ? currentDigit * 10 + d : d;
                    hasCurrentDigit = true;
                    continue;
                }

                switch (c)
                {
                    case '十':
                        section += (hasCurrentDigit ? currentDigit : 1) * 10;
                        currentDigit = 0;
                        hasCurrentDigit = false;
                        break;
                    case '百':
                        section += (hasCurrentDigit ? currentDigit : 1) * 100;
                        currentDigit = 0;
                        hasCurrentDigit = false;
                        break;
                    case '千':
                        section += (hasCurrentDigit ? currentDigit : 1) * 1000;
                        currentDigit = 0;
                        hasCurrentDigit = false;
                        break;
                    case '万':
                        section += hasCurrentDigit ? currentDigit : 0;
                        total += (section == 0 ? 1 : section) * 10_000;
                        section = 0;
                        currentDigit = 0;
                        hasCurrentDigit = false;
                        break;
                    case '億':
                        section += hasCurrentDigit ? currentDigit : 0;
                        total += (section == 0 ? 1 : section) * 100_000_000;
                        section = 0;
                        currentDigit = 0;
                        hasCurrentDigit = false;
                        break;
                    default:
                        return false;
                }
            }

            result = total + section + (hasCurrentDigit ? currentDigit : 0);
            return true;
        }

        private static int DigitValue(char c) => c switch
        {
            '〇' or '零' => 0,
            '一' => 1,
            '二' => 2,
            '三' => 3,
            '四' => 4,
            '五' => 5,
            '六' => 6,
            '七' => 7,
            '八' => 8,
            '九' => 9,
            _ => -1
        };

        /// <summary>
        /// 文末記号（。！？!?）の直後に後続文が続く場合、読みやすく改行を挿入する
        /// </summary>
        public static string InsertSentenceLineBreaks(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;

            var sb = new StringBuilder(text.Length + 8);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                sb.Append(c);

                if ((c == '。' || c == '！' || c == '？' || c == '!' || c == '?') && i + 1 < text.Length)
                {
                    char next = text[i + 1];
                    // 連続する記号・閉じ括弧・すでに改行されている場合はスキップ
                    if (next != '\n' && next != '\r' &&
                        next != '。' && next != '！' && next != '？' && next != '!' && next != '?' &&
                        next != '」' && next != '』' && next != '）' && next != ')' && next != '"' && next != '”')
                    {
                        sb.Append('\n');
                    }
                }
            }
            return sb.ToString();
        }
    }
}
