using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Caiqelle.Services
{
    public class FolderMapping
    {
        public string FolderName { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
        
        [System.Text.Json.Serialization.JsonIgnore]
        public string DisplayName => string.IsNullOrEmpty(Key) ? FolderName : $"{FolderName}({Key})";

        [System.Text.Json.Serialization.JsonIgnore]
        public string FormattedKey => string.IsNullOrEmpty(Key) ? "" : $"({Key})";
    }

    public class StickyTextItemData
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public bool IsOpen { get; set; } = true;
        public string Text { get; set; } = string.Empty;
        public string? RtfText { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double FontSize { get; set; } = 24.0;
        public bool IsBold { get; set; } = false;
        public bool IsItalic { get; set; } = false;
        public bool IsUnderline { get; set; } = false;
        public string ColorHex { get; set; } = "#FFFFFFFF";
        public int BackgroundMode { get; set; } = 0; // 0: 半透明, 1: 不透明, 2: 透過
        public bool IsStealth { get; set; } = false;
        public bool IsEditing { get; set; } = false;
    }

    public class ActionFieldMapping
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Keywords { get; set; } = string.Empty;
        public string EncryptedValue { get; set; } = string.Empty;
        public string SitePattern { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonIgnore]
        public string PlainValue
        {
            get => DpapiHelper.Unprotect(EncryptedValue);
            set => EncryptedValue = DpapiHelper.Protect(value);
        }

        [System.Text.Json.Serialization.JsonIgnore]
        public string MaskedValue => DpapiHelper.MaskValue(PlainValue);

        [System.Text.Json.Serialization.JsonIgnore]
        public string SiteDisplayText => string.IsNullOrWhiteSpace(SitePattern) ? "全サイト" : SitePattern;
    }

    /// <summary>
    /// Action エラー検知時の Web 検索エンジン
    /// </summary>
    public enum ActionErrorSearchEngine
    {
        Google = 0,
        Bing = 1,
        DuckDuckGo = 2
    }

    /// <summary>
    /// Action プロンプト自動入力用のトリガー・本文定義
    /// </summary>
    public class ActionPromptSnippet
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Trigger { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string EncryptedPrompt { get; set; } = string.Empty;
        public string SitePattern { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonIgnore]
        public string PlainPrompt
        {
            get => DpapiHelper.Unprotect(EncryptedPrompt);
            set => EncryptedPrompt = DpapiHelper.Protect(value);
        }

        [System.Text.Json.Serialization.JsonIgnore]
        public string PromptPreview
        {
            get
            {
                string plain = PlainPrompt;
                if (string.IsNullOrWhiteSpace(plain)) return string.Empty;
                string singleLine = plain.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
                return singleLine.Length > 60 ? singleLine[..60] + "..." : singleLine;
            }
        }

        [System.Text.Json.Serialization.JsonIgnore]
        public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? Trigger : Title;

        [System.Text.Json.Serialization.JsonIgnore]
        public string SiteDisplayText => string.IsNullOrWhiteSpace(SitePattern) ? "全アプリ" : SitePattern;
    }

    /// <summary>
    /// メインウィンドウ（統合フローティングハブ）の表示位置
    /// </summary>
    public enum QuickAccessWindowPosition
    {
        Top = 0,
        Bottom = 1,
        Left = 2,
        Right = 3,
        Center = 4
    }

    /// <summary>
    /// 音声リワインドの文字起こし言語設定
    /// </summary>
    public enum AudioTranscriptionLanguage
    {
        Japanese = 0,
        Auto = 1,
        English = 2
    }

    /// <summary>
    /// 通常レコーダーの指定フォルダー自動保存内容
    /// </summary>
    public enum RecorderAutoExportMode
    {
        TextOnly = 0,
        AudioOnly = 1,
        TextAndAudio = 2
    }

    /// <summary>
    /// CaiqelleBar（カプセル型ステータスUI）の表示位置
    /// </summary>
    public enum CaiqelleBarPosition
    {
        Top = 0,
        Bottom = 1,
        Left = 2,
        Right = 3
    }

    /// <summary>
    /// 文字起こし精度・パフォーマンス設定（省電力 / バランス / ウルトラパフォーマンス）
    /// </summary>
    public enum TranscriptionAccuracyMode
    {
        PowerSaving = 0,
        Balanced = 1,
        UltraPerformance = 2
    }

    public class SettingsData
    {
        public List<FolderMapping> ImageFolderMappings { get; set; } = new();
        public List<FolderMapping> AudioFolderMappings { get; set; } = new();
        public bool IsRewindEnabled { get; set; } = false;
        public bool IsRunAtStartup { get; set; } = true;
        public int RewindDurationSeconds { get; set; } = 30; // Default 30s
        public int RewindCaptureIntervalSeconds { get; set; } = 1; // 既定 1秒（1〜5秒）
        public string RewindQuality { get; set; } = "FulHD"; // Default FulHD
        public string ImageFormat { get; set; } = "PNG"; // PNG, JPEG, WEBP
        public int JpegQuality { get; set; } = 100; // 1-100
        public bool IsHijackPrintScreen { get; set; } = true;
        public bool IsHijackWinShiftS { get; set; } = true;
        public bool IsAutoCopyToClipboard { get; set; } = false;
        public bool IsAutoSaveAfterCopyEnabled { get; set; } = false;
        public string AutoSaveRegionFolderName { get; set; } = string.Empty;
        public string AutoSaveWindowFolderName { get; set; } = string.Empty;
        public string AutoSaveFullscreenFolderName { get; set; } = string.Empty;
        public bool IsIgnoreOutsideSelectionClick { get; set; } = true;
        public bool IsStickyTextStealthMode { get; set; } = true;
        public bool IsStickyTextSaveEnabled { get; set; } = true;
        public bool IsStickyTextRestoreOnOpen { get; set; } = true;
        public List<StickyTextItemData> SavedStickyTexts { get; set; } = new();
        public bool IsShiftCapsLockRewindEnabled { get; set; } = false;
        public bool IsRewindTileCompressionEnabled { get; set; } = false;
        public bool IsAutoUpdateEnabled { get; set; } = true;
        public bool IsUpdateNotificationEnabled { get; set; } = true;
        public string LastDismissedReleaseTag { get; set; } = string.Empty;
        public AccentTheme AccentTheme { get; set; } = AccentTheme.Red;
        public AppThemeMode AppThemeMode { get; set; } = AppThemeMode.System;
        public UiDesignStyle UiDesignStyle { get; set; } = UiDesignStyle.Default;
        public QuickAccessWindowPosition QuickAccessPosition { get; set; } = QuickAccessWindowPosition.Top;
        public bool IsActionAutoDetectEnabled { get; set; } = false;
        public bool IsActionOnlyOnBrowsers { get; set; } = true;
        public bool ActionRestoreClipboardAfterFill { get; set; } = true;
        public bool IsActionUrlWhitelistEnabled { get; set; } = true;
        public List<string> ActionUrlWhitelist { get; set; } = new();
        public List<ActionFieldMapping> ActionMappings { get; set; } = new();
        public bool IsActionUiaHybridEnabled { get; set; } = true;
        public bool IsActionPromptExpandEnabled { get; set; } = true;
        public bool IsActionErrorAssistEnabled { get; set; } = true;
        public ActionErrorSearchEngine ActionErrorSearchEngine { get; set; } = ActionErrorSearchEngine.Google;
        public List<ActionPromptSnippet> ActionPromptSnippets { get; set; } = new();
        public ShortcutBinding RewindToggleShortcut { get; set; } = ShortcutBinding.CreateDefaultRewindToggle();
        public ShortcutBinding AudioRewindToggleShortcut { get; set; } = ShortcutBinding.CreateDefaultAudioRewindToggle();
        public ShortcutBinding CaiqelleBarToggleShortcut { get; set; } = ShortcutBinding.CreateDefaultCaiqelleBarToggle();
        public ShortcutBinding AutoCopyToggleShortcut { get; set; } = ShortcutBinding.CreateDefaultAutoCopyToggle();
        public bool IsAudioRewindEnabled { get; set; } = false;
        public int AudioRewindDurationSeconds { get; set; } = 300; // 既定 5分
        public Audio.AudioCaptureSource AudioRewindSource { get; set; } = Audio.AudioCaptureSource.SystemOnly;
        public Audio.AudioExportFormat AudioRewindExportFormat { get; set; } = Audio.AudioExportFormat.M4a;
        public bool HasMigratedDefaultAudioFormatToM4a { get; set; } = false;
        public Audio.AudioQualityPreset AudioRewindQuality { get; set; } = Audio.AudioQualityPreset.Medium;
        public AudioTranscriptionLanguage AudioTranscriptionLanguage { get; set; } = AudioTranscriptionLanguage.Japanese;
        public bool IsLiveTranscriptionEnabled { get; set; } = true;
        public bool IsBackgroundTranscriptionEnabled { get; set; } = true;
        public bool IsAutoRecordTranscriptionEnabled { get; set; } = false;
        public bool IsAutoExportTranscriptEnabled { get; set; } = false;
        public string AutoExportTranscriptFolderPath { get; set; } = string.Empty;
        public string CustomTranscriptionDictionary { get; set; } = string.Empty;
        public bool IsAutoTranscribeAfterSaveEnabled { get; set; } = true;
        public bool IsRemoveTranscriptionFillersEnabled { get; set; } = false;
        public RecorderAutoExportMode RecorderAutoExportMode { get; set; } = RecorderAutoExportMode.TextAndAudio;
        public bool IsRecorderCaiqelleBarEnabled { get; set; } = true;
        public bool IsCaiqelleBarAlwaysVisible { get; set; } = false;
        public CaiqelleBarPosition CaiqelleBarPosition { get; set; } = CaiqelleBarPosition.Top;
        public TranscriptionAccuracyMode LiveTranscriptionAccuracyMode { get; set; } = TranscriptionAccuracyMode.Balanced;
        public TranscriptionAccuracyMode PostRecordTranscriptionAccuracyMode { get; set; } = TranscriptionAccuracyMode.Balanced;
        public TranscriptionAccuracyMode FileTranscriptionAccuracyMode { get; set; } = TranscriptionAccuracyMode.Balanced;
        public Translation.TranslationLanguage TranslationSourceLanguage { get; set; } = Translation.TranslationLanguage.Auto;
        public Translation.TranslationLanguage TranslationTargetLanguage { get; set; } = Translation.TranslationLanguage.Japanese;
        public bool IsTranslationAutoDetectSourceEnabled { get; set; } = true;
        public bool IsTranslationPreserveLineBreaksEnabled { get; set; } = true;
    }

    public class ShortcutBinding
    {
        public bool Ctrl { get; set; }
        public bool Shift { get; set; }
        public bool Alt { get; set; }
        public bool Win { get; set; }
        public int VirtualKey { get; set; }

        public int KeyCount =>
            (Ctrl ? 1 : 0) + (Shift ? 1 : 0) + (Alt ? 1 : 0) + (Win ? 1 : 0) + (VirtualKey != 0 ? 1 : 0);

        public bool IsValid => VirtualKey != 0 && KeyCount >= 1 && KeyCount <= 3;

        public string DisplayText
        {
            get
            {
                if (VirtualKey == 0) return "未設定";
                if (Win && Shift && !Ctrl && !Alt && VirtualKey == 0x86)
                {
                    return "Copilot";
                }
                var parts = new List<string>(3);
                if (Ctrl) parts.Add("Ctrl");
                if (Shift) parts.Add("Shift");
                if (Alt) parts.Add("Alt");
                if (Win) parts.Add("Win");
                parts.Add(FormatVirtualKey(VirtualKey));
                return string.Join(" + ", parts);
            }
        }

        public bool Matches(bool ctrl, bool shift, bool alt, bool win, int vk)
        {
            return IsValid
                && VirtualKey == vk
                && Ctrl == ctrl
                && Shift == shift
                && Alt == alt
                && Win == win;
        }

        public ShortcutBinding Clone() => new()
        {
            Ctrl = Ctrl,
            Shift = Shift,
            Alt = Alt,
            Win = Win,
            VirtualKey = VirtualKey
        };

        public static ShortcutBinding CreateDefaultRewindToggle() => new()
        {
            Shift = true,
            VirtualKey = 0x14 // VK_CAPITAL (CapsLock)
        };

        public static ShortcutBinding CreateDefaultAudioRewindToggle() => new()
        {
            Alt = true,
            Shift = true,
            VirtualKey = 0x41 // VK_A
        };

        public static ShortcutBinding CreateDefaultCaiqelleBarToggle() => new()
        {
            Alt = true,
            Shift = true,
            VirtualKey = 0x43 // VK_C
        };

        public static ShortcutBinding CreateDefaultAutoCopyToggle() => new()
        {
            Ctrl = true,
            Shift = true,
            VirtualKey = 0x43 // VK_C
        };

        public static string FormatVirtualKey(int vk) => vk switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x13 => "Pause",
            0x14 => "CapsLock",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2C => "PrtScn",
            0x2D => "Insert",
            0x2E => "Delete",
            >= 0x30 and <= 0x39 => ((char)vk).ToString(),
            >= 0x41 and <= 0x5A => ((char)vk).ToString(),
            >= 0x70 and <= 0x7B => $"F{vk - 0x6F}",
            >= 0x7C and <= 0x87 => $"F{vk - 0x6F}",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            0xC0 => "@",
            0xDB => "[",
            0xDC => "\\",
            0xDD => "]",
            0xDE => "^",
            0xBB => ";",
            0xBA => ":",
            _ => $"Key(0x{vk:X2})"
        };
    }

    public class SettingsManager
    {
        private readonly string _settingsFilePath;
        private readonly object _saveLock = new();
        private const long MaxSettingsFileBytes = 10 * 1024 * 1024; // 10MB 上限
        public const int MaxFolderMappingCount = 44; // 0-9, A-Z, /[]-^;:@ の合計44キー
        public const int MaxActionMappingCount = 50;
        public const int MaxActionKeywordsLength = 200;
        public const int MaxActionValueLength = 300;
        public const int MaxActionPromptCount = 50;
        public const int MinActionPromptTriggerLength = 2;
        public const int MaxActionPromptTriggerLength = 32;
        public const int MaxActionPromptTitleLength = 80;
        public const int MaxActionPromptBodyLength = 8000;
        public const int MaxStickyTextCount = 20;
        public const int MaxStickyTextBodyLength = 3000;
        private SettingsData _data;

        public List<FolderMapping> ImageFolderMappings => _data.ImageFolderMappings;
        
        public bool IsRewindEnabled 
        { 
            get => _data.IsRewindEnabled; 
            set => _data.IsRewindEnabled = value; 
        }

        public bool IsRunAtStartup
        {
            get => _data.IsRunAtStartup;
            set => _data.IsRunAtStartup = value;
        }

        public int RewindDurationSeconds 
        { 
            get => _data.RewindDurationSeconds; 
            set => _data.RewindDurationSeconds = value; 
        }

        public int RewindCaptureIntervalSeconds
        {
            get => Math.Clamp(_data.RewindCaptureIntervalSeconds, 1, 5);
            set => _data.RewindCaptureIntervalSeconds = Math.Clamp(value, 1, 5);
        }
        
        public string RewindQuality 
        { 
            get => _data.RewindQuality; 
            set => _data.RewindQuality = value; 
        }

        public string ImageFormat
        {
            get => _data.ImageFormat;
            set => _data.ImageFormat = value;
        }

        public int JpegQuality
        {
            get => _data.JpegQuality;
            set => _data.JpegQuality = value;
        }

        public bool IsHijackPrintScreen
        {
            get => _data.IsHijackPrintScreen;
            set => _data.IsHijackPrintScreen = value;
        }

        public bool IsHijackWinShiftS
        {
            get => _data.IsHijackWinShiftS;
            set => _data.IsHijackWinShiftS = value;
        }

        public bool IsAutoCopyToClipboard
        {
            get => _data.IsAutoCopyToClipboard;
            set => _data.IsAutoCopyToClipboard = value;
        }

        public bool IsAutoSaveAfterCopyEnabled
        {
            get => _data.IsAutoSaveAfterCopyEnabled;
            set => _data.IsAutoSaveAfterCopyEnabled = value;
        }

        public string AutoSaveRegionFolderName
        {
            get => _data.AutoSaveRegionFolderName;
            set => _data.AutoSaveRegionFolderName = value;
        }

        public string AutoSaveWindowFolderName
        {
            get => _data.AutoSaveWindowFolderName;
            set => _data.AutoSaveWindowFolderName = value;
        }

        public string AutoSaveFullscreenFolderName
        {
            get => _data.AutoSaveFullscreenFolderName;
            set => _data.AutoSaveFullscreenFolderName = value;
        }

        public bool IsIgnoreOutsideSelectionClick
        {
            get => _data.IsIgnoreOutsideSelectionClick;
            set => _data.IsIgnoreOutsideSelectionClick = value;
        }

        public bool IsStickyTextStealthMode
        {
            get => _data.IsStickyTextStealthMode;
            set => _data.IsStickyTextStealthMode = value;
        }

        public bool IsStickyTextSaveEnabled
        {
            get => _data.IsStickyTextSaveEnabled;
            set => _data.IsStickyTextSaveEnabled = value;
        }

        public bool IsStickyTextRestoreOnOpen
        {
            get => _data.IsStickyTextRestoreOnOpen;
            set => _data.IsStickyTextRestoreOnOpen = value;
        }

        public List<StickyTextItemData> SavedStickyTexts => _data.SavedStickyTexts;

        public bool IsShiftCapsLockRewindEnabled
        {
            get => _data.IsShiftCapsLockRewindEnabled;
            set => _data.IsShiftCapsLockRewindEnabled = value;
        }

        public bool IsRewindTileCompressionEnabled
        {
            get => _data.IsRewindTileCompressionEnabled;
            set => _data.IsRewindTileCompressionEnabled = value;
        }

        public bool IsAutoUpdateEnabled
        {
            get => _data.IsAutoUpdateEnabled;
            set => _data.IsAutoUpdateEnabled = value;
        }

        public bool IsUpdateNotificationEnabled
        {
            get => _data.IsUpdateNotificationEnabled;
            set => _data.IsUpdateNotificationEnabled = value;
        }

        public string LastDismissedReleaseTag
        {
            get => _data.LastDismissedReleaseTag;
            set => _data.LastDismissedReleaseTag = value;
        }

        public AccentTheme AccentTheme
        {
            get => _data.AccentTheme;
            set => _data.AccentTheme = value;
        }

        public AppThemeMode AppThemeMode
        {
            get => _data.AppThemeMode;
            set => _data.AppThemeMode = value;
        }

        public UiDesignStyle UiDesignStyle
        {
            get => _data.UiDesignStyle;
            set => _data.UiDesignStyle = Enum.IsDefined(typeof(UiDesignStyle), value)
                ? value
                : UiDesignStyle.Default;
        }

        public QuickAccessWindowPosition QuickAccessPosition
        {
            get => _data.QuickAccessPosition;
            set => _data.QuickAccessPosition = Enum.IsDefined(typeof(QuickAccessWindowPosition), value)
                ? value
                : QuickAccessWindowPosition.Center;
        }

        public bool IsActionAutoDetectEnabled
        {
            get => _data.IsActionAutoDetectEnabled;
            set => _data.IsActionAutoDetectEnabled = value;
        }

        public bool IsActionOnlyOnBrowsers
        {
            get => _data.IsActionOnlyOnBrowsers;
            set => _data.IsActionOnlyOnBrowsers = value;
        }

        public bool ActionRestoreClipboardAfterFill
        {
            get => _data.ActionRestoreClipboardAfterFill;
            set => _data.ActionRestoreClipboardAfterFill = value;
        }

        public bool IsActionUrlWhitelistEnabled
        {
            get => _data.IsActionUrlWhitelistEnabled;
            set => _data.IsActionUrlWhitelistEnabled = value;
        }

        public List<string> ActionUrlWhitelist => _data.ActionUrlWhitelist;

        public List<ActionFieldMapping> ActionMappings => _data.ActionMappings;

        public bool IsActionUiaHybridEnabled
        {
            get => _data.IsActionUiaHybridEnabled;
            set => _data.IsActionUiaHybridEnabled = value;
        }

        public bool IsActionPromptExpandEnabled
        {
            get => _data.IsActionPromptExpandEnabled;
            set => _data.IsActionPromptExpandEnabled = value;
        }

        public bool IsActionErrorAssistEnabled
        {
            get => _data.IsActionErrorAssistEnabled;
            set => _data.IsActionErrorAssistEnabled = value;
        }

        public ActionErrorSearchEngine ActionErrorSearchEngine
        {
            get => _data.ActionErrorSearchEngine;
            set => _data.ActionErrorSearchEngine = Enum.IsDefined(typeof(ActionErrorSearchEngine), value)
                ? value
                : ActionErrorSearchEngine.Google;
        }

        public List<ActionPromptSnippet> ActionPromptSnippets => _data.ActionPromptSnippets;

        public ActionFieldMapping[] GetActionMappingsSnapshot()
        {
            lock (_saveLock)
            {
                return _data.ActionMappings.ToArray();
            }
        }

        public ActionPromptSnippet[] GetActionPromptSnippetsSnapshot()
        {
            lock (_saveLock)
            {
                return _data.ActionPromptSnippets.ToArray();
            }
        }

        public bool TryAddActionPromptSnippet(string triggerInput, string titleInput, string plainPromptInput, string sitePatternInput, out string errorMessage)
        {
            errorMessage = string.Empty;
            string trigger = (triggerInput ?? string.Empty).Trim();
            string title = (titleInput ?? string.Empty).Trim();
            string body = plainPromptInput ?? string.Empty;
            string site = (sitePatternInput ?? string.Empty).Trim();

            if (!ValidatePromptSnippetInput(trigger, title, body, site, excludingId: null, out errorMessage))
            {
                return false;
            }

            lock (_saveLock)
            {
                if (_data.ActionPromptSnippets.Count >= MaxActionPromptCount)
                {
                    errorMessage = $"登録できるプロンプトの上限（{MaxActionPromptCount}件）に達しています。";
                    return false;
                }

                var snippet = new ActionPromptSnippet
                {
                    Trigger = trigger,
                    Title = title,
                    SitePattern = site,
                    PlainPrompt = body
                };
                _data.ActionPromptSnippets.Add(snippet);
            }
            SaveSettings();
            return true;
        }

        public bool TryUpdateActionPromptSnippet(string id, string triggerInput, string titleInput, string plainPromptInput, string sitePatternInput, out string errorMessage)
        {
            errorMessage = string.Empty;
            string trigger = (triggerInput ?? string.Empty).Trim();
            string title = (titleInput ?? string.Empty).Trim();
            string body = plainPromptInput ?? string.Empty;
            string site = (sitePatternInput ?? string.Empty).Trim();

            if (!ValidatePromptSnippetInput(trigger, title, body, site, excludingId: id, out errorMessage))
            {
                return false;
            }

            lock (_saveLock)
            {
                var target = _data.ActionPromptSnippets.Find(s => string.Equals(s.Id, id, StringComparison.Ordinal));
                if (target == null)
                {
                    errorMessage = "編集対象のプロンプトが見つかりません。";
                    return false;
                }
                target.Trigger = trigger;
                target.Title = title;
                target.SitePattern = site;
                target.PlainPrompt = body;
            }
            SaveSettings();
            return true;
        }

        public bool RemoveActionPromptSnippet(string id)
        {
            bool removed;
            lock (_saveLock)
            {
                removed = _data.ActionPromptSnippets.RemoveAll(s => string.Equals(s.Id, id, StringComparison.Ordinal)) > 0;
            }
            if (removed)
            {
                SaveSettings();
            }
            return removed;
        }

        private bool ValidatePromptSnippetInput(string trigger, string title, string body, string site, string? excludingId, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (trigger.Length < MinActionPromptTriggerLength || trigger.Length > MaxActionPromptTriggerLength)
            {
                errorMessage = $"トリガー文字は {MinActionPromptTriggerLength}〜{MaxActionPromptTriggerLength} 文字で入力してください。";
                return false;
            }
            if (System.Linq.Enumerable.Any(trigger, c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                errorMessage = "トリガー文字に空白や制御文字は使用できません。";
                return false;
            }
            if (title.Length > MaxActionPromptTitleLength)
            {
                errorMessage = $"タイトルは {MaxActionPromptTitleLength} 文字以内で入力してください。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(body))
            {
                errorMessage = "プロンプト本文を入力してください。";
                return false;
            }
            if (body.Length > MaxActionPromptBodyLength)
            {
                errorMessage = $"プロンプト本文は {MaxActionPromptBodyLength} 文字以内で入力してください。";
                return false;
            }
            if (site.Length > MaxActionKeywordsLength)
            {
                errorMessage = $"対象サイト／アプリ名は {MaxActionKeywordsLength} 文字以内で入力してください。";
                return false;
            }

            lock (_saveLock)
            {
                bool duplicate = _data.ActionPromptSnippets.Exists(s =>
                    !string.Equals(s.Id, excludingId, StringComparison.Ordinal) &&
                    string.Equals(s.Trigger, trigger, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.SitePattern ?? string.Empty, site, StringComparison.OrdinalIgnoreCase));
                if (duplicate)
                {
                    errorMessage = $"トリガー '{trigger}' は同じ対象範囲ですでに登録されています。";
                    return false;
                }
            }
            return true;
        }

        public string[] GetActionUrlWhitelistSnapshot()
        {
            lock (_saveLock)
            {
                return _data.ActionUrlWhitelist.ToArray();
            }
        }

        public ShortcutBinding RewindToggleShortcut
        {
            get => _data.RewindToggleShortcut ??= ShortcutBinding.CreateDefaultRewindToggle();
            set => _data.RewindToggleShortcut = value ?? ShortcutBinding.CreateDefaultRewindToggle();
        }

        public ShortcutBinding AudioRewindToggleShortcut
        {
            get => _data.AudioRewindToggleShortcut ??= ShortcutBinding.CreateDefaultAudioRewindToggle();
            set => _data.AudioRewindToggleShortcut = value ?? ShortcutBinding.CreateDefaultAudioRewindToggle();
        }

        public ShortcutBinding AutoCopyToggleShortcut
        {
            get => _data.AutoCopyToggleShortcut ??= ShortcutBinding.CreateDefaultAutoCopyToggle();
            set => _data.AutoCopyToggleShortcut = value ?? ShortcutBinding.CreateDefaultAutoCopyToggle();
        }

        public bool IsAudioRewindEnabled
        {
            get => _data.IsAudioRewindEnabled;
            set => _data.IsAudioRewindEnabled = value;
        }

        public int AudioRewindDurationSeconds
        {
            get => _data.AudioRewindDurationSeconds;
            set => _data.AudioRewindDurationSeconds = Math.Clamp(value, 60, 1800);
        }

        public Audio.AudioCaptureSource AudioRewindSource
        {
            get => _data.AudioRewindSource;
            set => _data.AudioRewindSource = value;
        }

        public Audio.AudioExportFormat AudioRewindExportFormat
        {
            get => _data.AudioRewindExportFormat;
            set => _data.AudioRewindExportFormat = value;
        }

        public Audio.AudioQualityPreset AudioRewindQuality
        {
            get => _data.AudioRewindQuality;
            set => _data.AudioRewindQuality = value;
        }

        public AudioTranscriptionLanguage AudioTranscriptionLanguage
        {
            get => _data.AudioTranscriptionLanguage;
            set => _data.AudioTranscriptionLanguage = Enum.IsDefined(typeof(AudioTranscriptionLanguage), value)
                ? value
                : AudioTranscriptionLanguage.Japanese;
        }

        public bool IsLiveTranscriptionEnabled
        {
            get => _data.IsLiveTranscriptionEnabled;
            set => _data.IsLiveTranscriptionEnabled = value;
        }

        public bool IsBackgroundTranscriptionEnabled
        {
            get => true; // 設定廃止により常時有効
            set => _data.IsBackgroundTranscriptionEnabled = true;
        }

        public bool IsAutoRecordTranscriptionEnabled
        {
            get => _data.IsAutoRecordTranscriptionEnabled;
            set => _data.IsAutoRecordTranscriptionEnabled = value;
        }

        public bool IsAutoExportTranscriptEnabled
        {
            get => true; // 自動保存（フォルダ選択UI）を常時デフォルト化
            set => _data.IsAutoExportTranscriptEnabled = true;
        }

        public string AutoExportTranscriptFolderPath
        {
            get => _data.AutoExportTranscriptFolderPath ?? string.Empty;
            set
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    _data.AutoExportTranscriptFolderPath = string.Empty;
                    return;
                }
                if (TryNormalizeAutoSaveFolderPath(value, out string normalized))
                {
                    _data.AutoExportTranscriptFolderPath = normalized;
                }
                else
                {
                    _data.AutoExportTranscriptFolderPath = string.Empty;
                }
            }
        }

        public string CustomTranscriptionDictionary
        {
            get => _data.CustomTranscriptionDictionary ?? string.Empty;
            set => _data.CustomTranscriptionDictionary = value ?? string.Empty;
        }

        public bool IsAutoTranscribeAfterSaveEnabled
        {
            get => _data.IsAutoTranscribeAfterSaveEnabled;
            set => _data.IsAutoTranscribeAfterSaveEnabled = value;
        }

        public bool IsRemoveTranscriptionFillersEnabled
        {
            get => _data.IsRemoveTranscriptionFillersEnabled;
            set => _data.IsRemoveTranscriptionFillersEnabled = value;
        }

        public RecorderAutoExportMode RecorderAutoExportMode
        {
            get => _data.RecorderAutoExportMode;
            set => _data.RecorderAutoExportMode = Enum.IsDefined(typeof(RecorderAutoExportMode), value)
                ? value
                : RecorderAutoExportMode.TextAndAudio;
        }

        public bool IsRecorderCaiqelleBarEnabled
        {
            get => _data.IsRecorderCaiqelleBarEnabled;
            set => _data.IsRecorderCaiqelleBarEnabled = value;
        }

        public bool IsCaiqelleBarAlwaysVisible
        {
            get => _data.IsCaiqelleBarAlwaysVisible;
            set => _data.IsCaiqelleBarAlwaysVisible = value;
        }

        public ShortcutBinding CaiqelleBarToggleShortcut
        {
            get => _data.CaiqelleBarToggleShortcut ??= ShortcutBinding.CreateDefaultCaiqelleBarToggle();
            set => _data.CaiqelleBarToggleShortcut = value ?? ShortcutBinding.CreateDefaultCaiqelleBarToggle();
        }

        public CaiqelleBarPosition CaiqelleBarPosition
        {
            get => _data.CaiqelleBarPosition;
            set => _data.CaiqelleBarPosition = Enum.IsDefined(typeof(CaiqelleBarPosition), value)
                ? value
                : CaiqelleBarPosition.Top;
        }

        public TranscriptionAccuracyMode LiveTranscriptionAccuracyMode
        {
            get => _data.LiveTranscriptionAccuracyMode;
            set => _data.LiveTranscriptionAccuracyMode = Enum.IsDefined(typeof(TranscriptionAccuracyMode), value)
                ? value
                : TranscriptionAccuracyMode.Balanced;
        }

        public TranscriptionAccuracyMode PostRecordTranscriptionAccuracyMode
        {
            get => _data.PostRecordTranscriptionAccuracyMode;
            set => _data.PostRecordTranscriptionAccuracyMode = Enum.IsDefined(typeof(TranscriptionAccuracyMode), value)
                ? value
                : TranscriptionAccuracyMode.Balanced;
        }

        public TranscriptionAccuracyMode FileTranscriptionAccuracyMode
        {
            get => _data.FileTranscriptionAccuracyMode;
            set => _data.FileTranscriptionAccuracyMode = Enum.IsDefined(typeof(TranscriptionAccuracyMode), value)
                ? value
                : TranscriptionAccuracyMode.Balanced;
        }

        public Translation.TranslationLanguage TranslationSourceLanguage
        {
            get => _data.TranslationSourceLanguage;
            set => _data.TranslationSourceLanguage = Enum.IsDefined(typeof(Translation.TranslationLanguage), value)
                ? value
                : Translation.TranslationLanguage.Auto;
        }

        public Translation.TranslationLanguage TranslationTargetLanguage
        {
            get => _data.TranslationTargetLanguage;
            set => _data.TranslationTargetLanguage = Translation.TranslationLanguageCatalog.IsValidTargetLanguage(value)
                ? value
                : Translation.TranslationLanguage.Japanese;
        }

        public bool IsTranslationAutoDetectSourceEnabled
        {
            get => _data.IsTranslationAutoDetectSourceEnabled;
            set => _data.IsTranslationAutoDetectSourceEnabled = value;
        }

        public bool IsTranslationPreserveLineBreaksEnabled
        {
            get => _data.IsTranslationPreserveLineBreaksEnabled;
            set => _data.IsTranslationPreserveLineBreaksEnabled = value;
        }

        public event Action? TranscriptionAccuracySettingsChanged;
        public void NotifyTranscriptionAccuracySettingsChanged() => TranscriptionAccuracySettingsChanged?.Invoke();

        private bool _isTranscriptionActive;
        public bool IsTranscriptionActive => _isTranscriptionActive;
        public event Action<bool>? TranscriptionActiveStateChanged;
        public void SetTranscriptionActiveState(bool isActive)
        {
            if (_isTranscriptionActive == isActive) return;
            _isTranscriptionActive = isActive;
            TranscriptionActiveStateChanged?.Invoke(isActive);
        }

        public event Action? CaiqelleBarSettingsChanged;
        public void NotifyCaiqelleBarSettingsChanged() => CaiqelleBarSettingsChanged?.Invoke();

        public event Action? AudioSettingsChanged;
        public void NotifyAudioSettingsChanged() => AudioSettingsChanged?.Invoke();

        public event Action? BackgroundTranscriptionSettingChanged;
        public void NotifyBackgroundTranscriptionSettingChanged() => BackgroundTranscriptionSettingChanged?.Invoke();

        public event Action? CustomTranscriptionDictionaryChanged;
        public void NotifyCustomTranscriptionDictionaryChanged() => CustomTranscriptionDictionaryChanged?.Invoke();

        public event Action? AudioRewindSourceChanged;
        public void NotifyAudioRewindSourceChanged() => AudioRewindSourceChanged?.Invoke();

        public event Action? RewindSettingsChanged;
        public void NotifyRewindSettingsChanged() => RewindSettingsChanged?.Invoke();

        public event Action? ShortcutsChanged;
        public void NotifyShortcutsChanged() => ShortcutsChanged?.Invoke();

        [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
        public SettingsManager() : this(null)
        {
        }

        private bool _loadFailed;

        public SettingsManager(string? settingsDirectory)
        {
            string appFolder = string.IsNullOrWhiteSpace(settingsDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Caiqelle")
                : settingsDirectory;
            Directory.CreateDirectory(appFolder);
            _settingsFilePath = Path.Combine(appFolder, "settings.json");
            
            _data = new SettingsData();
            LoadSettings();
            
            bool needSave = false;

            // 画像用フォルダ設定のデフォルト
            if (_data.ImageFolderMappings.Count == 0)
            {
                _data.ImageFolderMappings.Add(new FolderMapping { Key = "@", FolderName = "default_shot" });
                needSave = true;
            }

            // 録音用フォルダ設定のデフォルト
            if (_data.AudioFolderMappings.Count == 0)
            {
                _data.AudioFolderMappings.Add(new FolderMapping { Key = "@", FolderName = "default_recording" });
                needSave = true;
            }

            // 既定の保存形式を MP3 から M4A へ1回限り移行
            if (!_data.HasMigratedDefaultAudioFormatToM4a)
            {
                if (_data.AudioRewindExportFormat == Audio.AudioExportFormat.Mp3)
                {
                    _data.AudioRewindExportFormat = Audio.AudioExportFormat.M4a;
                }
                _data.HasMigratedDefaultAudioFormatToM4a = true;
                needSave = true;
            }

            if (needSave && !_loadFailed)
            {
                SaveSettings();
            }
        }

        public void LoadSettings()
        {
            lock (_saveLock)
            {
                _loadFailed = false;
                if (!File.Exists(_settingsFilePath)) return;

                if (TryLoadSettingsFromPath(_settingsFilePath, out var loaded))
                {
                    _data = loaded!;
                    return;
                }

                // 主ファイルが破損・読込不能な場合は世代バックアップ (.bak) から自動復旧を試みる
                string backupPath = _settingsFilePath + ".bak";
                if (File.Exists(backupPath) && TryLoadSettingsFromPath(backupPath, out var backupLoaded))
                {
                    _data = backupLoaded!;
                    System.Diagnostics.Debug.WriteLine("[SettingsManager] Recovered settings from backup.");
                    return;
                }

                // 両方失敗した場合は既存破損ファイルを退避し、コンストラクタの初期上書き保存を防止する
                _loadFailed = true;
                try
                {
                    string corruptPath = $"{_settingsFilePath}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
                    File.Copy(_settingsFilePath, corruptPath, overwrite: false);
                }
                catch { }
            }
        }

        private static bool TryLoadSettingsFromPath(string path, out SettingsData? result)
        {
            result = null;
            try
            {
                var fileInfo = new FileInfo(path);
                if (fileInfo.Length == 0 || fileInfo.Length > MaxSettingsFileBytes)
                {
                    System.Diagnostics.Debug.WriteLine($"Settings file invalid size ({fileInfo.Length} bytes): {path}");
                    return false;
                }
                if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    System.Diagnostics.Debug.WriteLine($"Refusing to load settings from reparse point: {path}");
                    return false;
                }

                string json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json) || json.IndexOf('\0') >= 0)
                {
                    return false;
                }
                var loaded = JsonSerializer.Deserialize<SettingsData>(json);
                if (loaded == null) return false;
                SanitizeLoadedData(loaded);
                result = loaded;
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to load settings from {path}: {ex.Message}");
                return false;
            }
        }

        private static void SanitizeLoadedData(SettingsData data)
        {
            data.ImageFolderMappings ??= new List<FolderMapping>();
            data.ImageFolderMappings.RemoveAll(m => m == null);

            data.AudioFolderMappings ??= new List<FolderMapping>();
            data.AudioFolderMappings.RemoveAll(m => m == null);

            data.SavedStickyTexts ??= new List<StickyTextItemData>();
            data.SavedStickyTexts.RemoveAll(item => item == null);
            foreach (var item in data.SavedStickyTexts)
            {
                if (string.IsNullOrWhiteSpace(item.Id))
                {
                    item.Id = Guid.NewGuid().ToString("N");
                }
                item.Text ??= string.Empty;
                item.ColorHex = string.IsNullOrWhiteSpace(item.ColorHex) ? "#FFFFFFFF" : item.ColorHex;
                item.FontSize = double.IsFinite(item.FontSize) ? Math.Clamp(item.FontSize, 8.0, 200.0) : 24.0;
                item.BackgroundMode = Math.Clamp(item.BackgroundMode, 0, 2);
                item.Width = Math.Clamp(item.Width, 160, 2400);
                item.Height = Math.Clamp(item.Height, 120, 1800);
            }

            data.ActionUrlWhitelist ??= new List<string>();
            data.ActionUrlWhitelist.RemoveAll(u => string.IsNullOrWhiteSpace(u));

            data.ActionMappings ??= new List<ActionFieldMapping>();
            data.ActionMappings.RemoveAll(m => m == null);
            foreach (var m in data.ActionMappings)
            {
                if (string.IsNullOrWhiteSpace(m.Id)) m.Id = Guid.NewGuid().ToString("N");
                m.Keywords ??= string.Empty;
                m.EncryptedValue ??= string.Empty;
                m.SitePattern ??= string.Empty;
            }

            if (data.ImageFolderMappings.Count > MaxFolderMappingCount)
            {
                data.ImageFolderMappings.RemoveRange(MaxFolderMappingCount, data.ImageFolderMappings.Count - MaxFolderMappingCount);
            }
            if (data.AudioFolderMappings.Count > MaxFolderMappingCount)
            {
                data.AudioFolderMappings.RemoveRange(MaxFolderMappingCount, data.AudioFolderMappings.Count - MaxFolderMappingCount);
            }
            if (data.SavedStickyTexts.Count > MaxStickyTextCount)
            {
                data.SavedStickyTexts.RemoveRange(MaxStickyTextCount, data.SavedStickyTexts.Count - MaxStickyTextCount);
            }
            foreach (var item in data.SavedStickyTexts)
            {
                if (item.Text.Length > MaxStickyTextBodyLength)
                {
                    item.Text = item.Text[..MaxStickyTextBodyLength];
                }
            }
            if (data.ActionMappings.Count > MaxActionMappingCount)
            {
                data.ActionMappings.RemoveRange(MaxActionMappingCount, data.ActionMappings.Count - MaxActionMappingCount);
            }
            foreach (var m in data.ActionMappings)
            {
                if (m.Keywords.Length > MaxActionKeywordsLength)
                {
                    m.Keywords = m.Keywords[..MaxActionKeywordsLength];
                }
                if (!string.IsNullOrEmpty(m.EncryptedValue) && !m.EncryptedValue.StartsWith("dpapi2:", StringComparison.Ordinal))
                {
                    string plain = DpapiHelper.Unprotect(m.EncryptedValue);
                    if (!string.IsNullOrEmpty(plain))
                    {
                        m.EncryptedValue = DpapiHelper.Protect(plain);
                    }
                }
            }

            data.ActionPromptSnippets ??= new List<ActionPromptSnippet>();
            data.ActionPromptSnippets.RemoveAll(s => s == null);
            if (data.ActionPromptSnippets.Count > MaxActionPromptCount)
            {
                data.ActionPromptSnippets.RemoveRange(MaxActionPromptCount, data.ActionPromptSnippets.Count - MaxActionPromptCount);
            }
            foreach (var s in data.ActionPromptSnippets)
            {
                if (string.IsNullOrWhiteSpace(s.Id)) s.Id = Guid.NewGuid().ToString("N");
                s.Trigger = (s.Trigger ?? string.Empty).Trim();
                if (s.Trigger.Length > MaxActionPromptTriggerLength)
                {
                    s.Trigger = s.Trigger[..MaxActionPromptTriggerLength];
                }
                s.Title = (s.Title ?? string.Empty).Trim();
                if (s.Title.Length > MaxActionPromptTitleLength)
                {
                    s.Title = s.Title[..MaxActionPromptTitleLength];
                }
                s.SitePattern = (s.SitePattern ?? string.Empty).Trim();
                if (s.SitePattern.Length > MaxActionKeywordsLength)
                {
                    s.SitePattern = s.SitePattern[..MaxActionKeywordsLength];
                }
                s.EncryptedPrompt ??= string.Empty;
                if (!string.IsNullOrEmpty(s.EncryptedPrompt) && !s.EncryptedPrompt.StartsWith("dpapi2:", StringComparison.Ordinal))
                {
                    string plain = DpapiHelper.Unprotect(s.EncryptedPrompt);
                    if (!string.IsNullOrEmpty(plain))
                    {
                        if (plain.Length > MaxActionPromptBodyLength)
                        {
                            plain = plain[..MaxActionPromptBodyLength];
                        }
                        s.EncryptedPrompt = DpapiHelper.Protect(plain);
                    }
                }
            }
            if (!Enum.IsDefined(typeof(ActionErrorSearchEngine), data.ActionErrorSearchEngine))
            {
                data.ActionErrorSearchEngine = ActionErrorSearchEngine.Google;
            }

            if (!string.IsNullOrWhiteSpace(data.AutoExportTranscriptFolderPath)
                && TryNormalizeAutoSaveFolderPath(data.AutoExportTranscriptFolderPath, out string normalizedTranscriptDir))
            {
                data.AutoExportTranscriptFolderPath = normalizedTranscriptDir;
            }
            else
            {
                data.AutoExportTranscriptFolderPath = string.Empty;
            }

            data.RewindQuality = string.IsNullOrWhiteSpace(data.RewindQuality) ? "FulHD" : data.RewindQuality;
            data.ImageFormat = string.IsNullOrWhiteSpace(data.ImageFormat) ? "PNG" : data.ImageFormat;
            data.JpegQuality = Math.Clamp(data.JpegQuality, 1, 100);
            data.RewindDurationSeconds = Math.Clamp(data.RewindDurationSeconds, 3, 1200);
            data.RewindCaptureIntervalSeconds = Math.Clamp(data.RewindCaptureIntervalSeconds, 1, 5);
            data.AutoSaveRegionFolderName ??= string.Empty;
            data.AutoSaveWindowFolderName ??= string.Empty;
            data.AutoSaveFullscreenFolderName ??= string.Empty;
            data.LastDismissedReleaseTag ??= string.Empty;
            data.RewindToggleShortcut ??= ShortcutBinding.CreateDefaultRewindToggle();
            data.AutoCopyToggleShortcut ??= ShortcutBinding.CreateDefaultAutoCopyToggle();
            data.AccentTheme = ThemeService.NormalizeTheme(data.AccentTheme);
            if (!Enum.IsDefined(typeof(UiDesignStyle), data.UiDesignStyle))
            {
                data.UiDesignStyle = UiDesignStyle.Default;
            }
            if (!Enum.IsDefined(typeof(QuickAccessWindowPosition), data.QuickAccessPosition))
            {
                data.QuickAccessPosition = QuickAccessWindowPosition.Top;
            }
            if (!Enum.IsDefined(typeof(AudioTranscriptionLanguage), data.AudioTranscriptionLanguage))
            {
                data.AudioTranscriptionLanguage = AudioTranscriptionLanguage.Japanese;
            }
            if (!Enum.IsDefined(typeof(Translation.TranslationLanguage), data.TranslationSourceLanguage))
            {
                data.TranslationSourceLanguage = Translation.TranslationLanguage.Auto;
            }
            if (!Translation.TranslationLanguageCatalog.IsValidTargetLanguage(data.TranslationTargetLanguage))
            {
                data.TranslationTargetLanguage = Translation.TranslationLanguage.Japanese;
            }
        }

        public event Action? MappingsChanged;
        public event Action? AutoCopyChanged;

        public void NotifyAutoCopyChanged() => AutoCopyChanged?.Invoke();

        private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        /// <summary>
        /// 単一のファイル名・フォルダ名として安全に使用できるか検証する
        /// </summary>
        public static bool IsSafeEntryName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string trimmed = name.Trim();
            if (trimmed == "." || trimmed == ".." || trimmed.EndsWith('.')) return false;
            if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;

            // 複数ドット付き予約デバイス名（CON.a.png 等）も確実に検出するため、最初の '.' より前を検査する
            int firstDot = trimmed.IndexOf('.');
            string rootName = (firstDot >= 0 ? trimmed[..firstDot] : trimmed).Trim();
            string baseName = Path.GetFileNameWithoutExtension(trimmed).Trim();
            return !ReservedDeviceNames.Contains(trimmed)
                && !ReservedDeviceNames.Contains(rootName)
                && !ReservedDeviceNames.Contains(baseName);
        }

        /// <summary>
        /// 指定パスが基準ディレクトリ配下に収まっているか検証する
        /// </summary>
        public static bool IsPathWithinDirectory(string baseDir, string candidatePath)
        {
            string normalizedBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                    + Path.DirectorySeparatorChar;
            string normalizedTarget = Path.GetFullPath(candidatePath);
            return normalizedTarget.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase);
        }

        public static string ResolveFolderPath(string folderName)
        {
            string myPictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            string baseDir = Path.Combine(myPictures, "Caiqelle");

            if (string.IsNullOrWhiteSpace(folderName))
            {
                return baseDir;
            }

            // 設定改ざん等による任意絶対パスへの書き込みを防止し、常に Pictures\Caiqelle 配下に限定
            string entryName = Path.GetFileName(folderName.Trim());
            if (!IsSafeEntryName(entryName))
            {
                return baseDir;
            }

            string resolved = Path.Combine(baseDir, entryName);
            return IsPathWithinDirectory(baseDir, resolved) ? resolved : baseDir;
        }

        /// <summary>
        /// 自動保存用フォルダパスが安全に使用可能なローカル絶対パスか検証・正規化する
        /// </summary>
        public static bool TryNormalizeAutoSaveFolderPath(string? rawPath, out string normalizedPath)
        {
            normalizedPath = string.Empty;
            if (string.IsNullOrWhiteSpace(rawPath)) return false;

            string trimmed = rawPath.Trim();
            if (trimmed.Length > 260 || System.Linq.Enumerable.Any(trimmed, char.IsControl))
            {
                return false;
            }
            if (!Path.IsPathFullyQualified(trimmed) ||
                trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                string full = Path.GetFullPath(trimmed);
                if (full.StartsWith(@"\\", StringComparison.Ordinal) ||
                    (Uri.TryCreate(full, UriKind.Absolute, out var uri) && uri.IsUnc))
                {
                    return false;
                }
                string? root = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(root) || full.Length <= root.Length)
                {
                    return false;
                }
                normalizedPath = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TryValidateFolderAndKey(
            string folderInput,
            string keyInput,
            FolderMapping? excludingMapping,
            out string folder,
            out string key,
            out string errorMessage)
        {
            errorMessage = string.Empty;
            folder = folderInput.Trim();
            key = keyInput.Trim().ToUpper();

            if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(key))
            {
                errorMessage = "フォルダ名とキーを入力してください。";
                return false;
            }

            char[] invalidChars = new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };
            if (folder.IndexOfAny(invalidChars) >= 0)
            {
                errorMessage = "フォルダ名に \\ / : * ? \" < > | は使用できません。";
                return false;
            }

            if (!IsSafeEntryName(folder))
            {
                errorMessage = "そのフォルダ名はシステム予約名または無効な形式のため使用できません。";
                return false;
            }

            if (key.Length != 1)
            {
                errorMessage = "キーは1文字のみ指定できます。";
                return false;
            }

            char k = key[0];
            bool isAlphaNumeric = (k >= '0' && k <= '9') || (k >= 'A' && k <= 'Z');
            bool isAllowedSymbol = "/[]-^;:@".Contains(k);
            if (!isAlphaNumeric && !isAllowedSymbol)
            {
                errorMessage = "キーには半角英数字(0-9, A-Z)または / [ ] - ^ ; : @ のみが使用可能です。";
                return false;
            }

            bool folderExists = false;
            bool keyExists = false;
            string resolvedFolder = ResolveFolderPath(folder);

            foreach (var m in _data.ImageFolderMappings)
            {
                if (ReferenceEquals(m, excludingMapping)) continue;

                if (string.Equals(m.FolderName, folder, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ResolveFolderPath(m.FolderName), resolvedFolder, StringComparison.OrdinalIgnoreCase))
                {
                    folderExists = true;
                }
                if (string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    keyExists = true;
                }
            }

            if (folderExists && keyExists)
            {
                errorMessage = $"フォルダ名 '{folder}' とキー '{key}' はすでに登録されています。";
                return false;
            }
            if (folderExists)
            {
                errorMessage = $"フォルダ名 '{folder}' はすでに登録されています。";
                return false;
            }
            if (keyExists)
            {
                errorMessage = $"キー '{key}' はすでに登録されています。";
                return false;
            }

            return true;
        }

        /// <summary>
        /// フォルダ名とキーを検証してマッピングを追加し、実フォルダを作成する
        /// </summary>
        public bool TryAddFolderMapping(string folderInput, string keyInput, bool createDirectory, out string errorMessage)
        {
            if (_data.ImageFolderMappings.Count >= MaxFolderMappingCount)
            {
                errorMessage = $"登録できるフォルダの上限（{MaxFolderMappingCount}件）に達しています。";
                return false;
            }

            if (!TryValidateFolderAndKey(folderInput, keyInput, null, out string folder, out string key, out errorMessage))
            {
                return false;
            }

            if (createDirectory)
            {
                try
                {
                    string targetPath = ResolveFolderPath(folder);
                    if (!Directory.Exists(targetPath))
                    {
                        Directory.CreateDirectory(targetPath);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[SettingsManager] Failed to create folder: {ex.Message}");
                    errorMessage = "フォルダの作成に失敗しました。フォルダ名やアクセス権限をご確認ください。";
                    return false;
                }
            }

            _data.ImageFolderMappings.Add(new FolderMapping { FolderName = folder, Key = key });
            SaveSettings();
            MappingsChanged?.Invoke();
            return true;
        }

        /// <summary>
        /// 既存のフォルダマッピングを検証して更新し、実フォルダが存在する場合はフォルダ名も変更する
        /// </summary>
        public bool TryUpdateFolderMapping(FolderMapping target, string folderInput, string keyInput, out string errorMessage)
        {
            if (target == null)
            {
                errorMessage = "編集対象のフォルダが見つかりません。";
                return false;
            }

            if (!TryValidateFolderAndKey(folderInput, keyInput, target, out string newFolder, out string newKey, out errorMessage))
            {
                return false;
            }

            string oldPath = ResolveFolderPath(target.FolderName);
            string newPath = ResolveFolderPath(newFolder);
            if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase) && Directory.Exists(oldPath))
            {
                if (Directory.Exists(newPath))
                {
                    errorMessage = $"変更先のフォルダ '{newFolder}' が既に存在するため変更できません。";
                    return false;
                }

                try
                {
                    Directory.Move(oldPath, newPath);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[SettingsManager] Failed to rename folder: {ex.Message}");
                    errorMessage = "フォルダ名の変更に失敗しました。別のアプリで使用中でないかご確認ください。";
                    return false;
                }
            }

            target.FolderName = newFolder;
            target.Key = newKey;
            SaveSettings();
            MappingsChanged?.Invoke();
            return true;
        }

        public void RemoveFolderMapping(FolderMapping mapping)
        {
            if (_data.ImageFolderMappings.Remove(mapping))
            {
                SaveSettings();
                MappingsChanged?.Invoke();
            }
        }

        public List<FolderMapping> AudioFolderMappings => _data.AudioFolderMappings ??= new();

        public event Action? AudioMappingsChanged;

        public string GetAudioRootFolderPath()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Path.Combine(docs, "Caiqelle", "Recordings");
        }

        public string ResolveAudioFolderPath(string folderName)
        {
            string root = GetAudioRootFolderPath();
            if (string.IsNullOrWhiteSpace(folderName)) return root;
            string safeName = Path.GetFileName(folderName.Trim());
            if (!IsSafeEntryName(safeName)) return root;
            string candidate = Path.GetFullPath(Path.Combine(root, safeName));
            if (!IsPathWithinDirectory(root, candidate))
            {
                return root;
            }
            return candidate;
        }

        public bool TryValidateAudioFolderAndKey(
            string folderInput,
            string keyInput,
            FolderMapping? excludingMapping,
            out string folder,
            out string key,
            out string errorMessage)
        {
            folder = (folderInput ?? string.Empty).Trim();
            key = (keyInput ?? string.Empty).Trim().ToUpperInvariant();
            errorMessage = string.Empty;

            if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(key))
            {
                errorMessage = "フォルダ名とキーを入力してください。";
                return false;
            }

            char[] invalidChars = new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };
            if (folder.IndexOfAny(invalidChars) >= 0)
            {
                errorMessage = "フォルダ名に \\ / : * ? \" < > | は使用できません。";
                return false;
            }

            if (!IsSafeEntryName(folder))
            {
                errorMessage = "そのフォルダ名はシステム予約名または無効な形式のため使用できません。";
                return false;
            }

            if (key.Length != 1)
            {
                errorMessage = "キーは1文字のみ指定できます。";
                return false;
            }

            char k = key[0];
            bool isAlphaNumeric = (k >= '0' && k <= '9') || (k >= 'A' && k <= 'Z');
            bool isAllowedSymbol = "/[]-^;:@".Contains(k);
            if (!isAlphaNumeric && !isAllowedSymbol)
            {
                errorMessage = "キーには半角英数字(0-9, A-Z)または / [ ] - ^ ; : @ のみが使用可能です。";
                return false;
            }

            bool folderExists = false;
            bool keyExists = false;
            string resolvedFolder = ResolveAudioFolderPath(folder);

            foreach (var m in AudioFolderMappings)
            {
                if (ReferenceEquals(m, excludingMapping)) continue;
                if (string.Equals(m.FolderName, folder, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ResolveAudioFolderPath(m.FolderName), resolvedFolder, StringComparison.OrdinalIgnoreCase))
                {
                    folderExists = true;
                }
                if (string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    keyExists = true;
                }
            }

            if (folderExists && keyExists)
            {
                errorMessage = $"フォルダ名 '{folder}' とキー '{key}' はすでに登録されています。";
                return false;
            }
            if (folderExists)
            {
                errorMessage = $"フォルダ名 '{folder}' はすでに登録されています。";
                return false;
            }
            if (keyExists)
            {
                errorMessage = $"キー '{key}' はすでに登録されています。";
                return false;
            }
            return true;
        }

        public bool TryAddAudioFolderMapping(string folderInput, string keyInput, bool createDirectory, out string errorMessage)
        {
            if (AudioFolderMappings.Count >= MaxFolderMappingCount)
            {
                errorMessage = $"登録できるフォルダの上限（{MaxFolderMappingCount}件）に達しています。";
                return false;
            }

            if (!TryValidateAudioFolderAndKey(folderInput, keyInput, null, out string folder, out string key, out errorMessage))
            {
                return false;
            }

            if (createDirectory)
            {
                try
                {
                    string targetPath = ResolveAudioFolderPath(folder);
                    if (!Directory.Exists(targetPath))
                    {
                        Directory.CreateDirectory(targetPath);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[SettingsManager] Failed to create audio folder: {ex.Message}");
                    errorMessage = "フォルダの作成に失敗しました。フォルダ名やアクセス権限をご確認ください。";
                    return false;
                }
            }

            AudioFolderMappings.Add(new FolderMapping { FolderName = folder, Key = key });
            SaveSettings();
            AudioMappingsChanged?.Invoke();
            return true;
        }

        public bool TryUpdateAudioFolderMapping(FolderMapping target, string folderInput, string keyInput, out string errorMessage)
        {
            if (target == null)
            {
                errorMessage = "編集対象のフォルダが見つかりません。";
                return false;
            }

            if (!TryValidateAudioFolderAndKey(folderInput, keyInput, target, out string newFolder, out string newKey, out errorMessage))
            {
                return false;
            }

            string oldPath = ResolveAudioFolderPath(target.FolderName);
            string newPath = ResolveAudioFolderPath(newFolder);
            if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase) && Directory.Exists(oldPath))
            {
                if (Directory.Exists(newPath))
                {
                    errorMessage = $"変更先のフォルダ '{newFolder}' が既に存在するため変更できません。";
                    return false;
                }

                try
                {
                    Directory.Move(oldPath, newPath);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[SettingsManager] Failed to rename audio folder: {ex.Message}");
                    errorMessage = "フォルダ名の変更に失敗しました。別のアプリで使用中でないかご確認ください。";
                    return false;
                }
            }

            target.FolderName = newFolder;
            target.Key = newKey;
            SaveSettings();
            AudioMappingsChanged?.Invoke();
            return true;
        }

        public void RemoveAudioFolderMapping(FolderMapping mapping)
        {
            if (AudioFolderMappings.Remove(mapping))
            {
                SaveSettings();
                AudioMappingsChanged?.Invoke();
            }
        }

        public void SaveSettings()
        {
            try
            {
                lock (_saveLock)
                {
                    if (_loadFailed)
                    {
                        System.Diagnostics.Debug.WriteLine("[SettingsManager] Refusing to overwrite settings after load failure.");
                        return;
                    }
                    if (File.Exists(_settingsFilePath) && (File.GetAttributes(_settingsFilePath) & FileAttributes.ReparsePoint) != 0)
                    {
                        System.Diagnostics.Debug.WriteLine("[SettingsManager] Refusing to write settings to reparse point.");
                        return;
                    }

                    string json = JsonSerializer.Serialize(_data);
                    byte[] bytes = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
                    string tmpPath = _settingsFilePath + ".tmp";
                    string backupPath = _settingsFilePath + ".bak";

                    // 電源断時の 0 バイト／NUL 化を防ぐため WriteThrough + Flush(true) を使用
                    using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }

                    if (File.Exists(_settingsFilePath))
                    {
                        File.Replace(tmpPath, _settingsFilePath, backupPath, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tmpPath, _settingsFilePath);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to save settings: {ex.Message}");
            }
        }
    }
}
