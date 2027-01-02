using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.System;
using Caiqelle.Services;

namespace Caiqelle.ViewModels
{
    /// <summary>
    /// メインウィンドウの表示タブ種別
    /// </summary>
    public enum MainTab
    {
        Home,
        Folder,
        Rewind,
        Audio,
        Action,
        Settings
    }

    /// <summary>
    /// ComboBox 用の選択項目モデル（有効/無効状態をバインディング可能）
    /// </summary>
    public partial class SelectableOption : ObservableObject
    {
        public string Label { get; }
        public string Value { get; }

        [ObservableProperty]
        public partial bool IsEnabled { get; set; } = true;

        public SelectableOption(string label, string value)
        {
            Label = label;
            Value = value;
        }
    }

    /// <summary>
    /// カラーテーマ選択用の表示モデル
    /// </summary>
    public class AccentThemeOption
    {
        public string Label { get; }
        public AccentTheme Value { get; }
        public Microsoft.UI.Xaml.Media.SolidColorBrush ColorBrush { get; }

        public AccentThemeOption(AccentThemeInfo info)
        {
            Label = info.DisplayName;
            Value = info.Theme;
            ColorBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(info.Color);
        }
    }

    /// <summary>
    /// アプリテーマ（システム／ライト／ダーク）選択用の表示モデル
    /// </summary>
    public sealed class AppThemeOption
    {
        public string Label { get; }
        public AppThemeMode Value { get; }

        public AppThemeOption(AppThemeMode value, string label)
        {
            Value = value;
            Label = label;
        }
    }

    /// <summary>
    /// UI デザイン（デフォルト / フロスト）選択用の表示モデル
    /// </summary>
    public sealed class UiDesignStyleOption
    {
        public string Label { get; }
        public UiDesignStyle Value { get; }

        public UiDesignStyleOption(UiDesignStyle value, string label)
        {
            Value = value;
            Label = label;
        }
    }

    public sealed class QuickAccessPositionOption
    {
        public string Label { get; }
        public QuickAccessWindowPosition Value { get; }

        public QuickAccessPositionOption(QuickAccessWindowPosition value, string label)
        {
            Value = value;
            Label = label;
        }
    }

    /// <summary>
    /// MainWindow の状態・コマンドを管理する ViewModel
    /// </summary>
    public partial class MainViewModel : ObservableObject, IDisposable
    {
        private readonly SettingsManager _settings;
        private readonly RewindService _rewindService;
        private readonly Services.Audio.AudioRewindService? _audioRewindService;
        private readonly Services.Audio.SherpaModelManager? _sherpaModelManager;
        private readonly HookService _hookService;
        private readonly ScreenshotService _screenshotService;
        private readonly StartupService _startupService;
        private readonly NotificationService _notificationService;
        private readonly ThemeService _themeService;
        private readonly StickyTextService _stickyTextService;
        private readonly ActionService? _actionService;
        private readonly UpdateService? _updateService;
        private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcherQueue;

        private bool _isInitializing = true;
        private bool _isUpdatingConstraints;
        private ReleaseInfo? _latestRelease;

        /// <summary>
        /// キャプチャ開始前にウィンドウを非表示にするためのコールバック
        /// </summary>
        public Action? RequestHideWindow { get; set; }

        /// <summary>
        /// キャプチャマネージャー取得用デリゲート
        /// </summary>
        public Func<CaptureManager?>? GetCaptureManager { get; set; }

        /// <summary>
        /// タブ切替時にスクロール位置を先頭に戻すための通知イベント
        /// </summary>
        public event EventHandler? TabChanged;

        // --- ナビゲーション状態 ---

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsHomeTabVisible))]
        [NotifyPropertyChangedFor(nameof(IsFolderTabVisible))]
        [NotifyPropertyChangedFor(nameof(IsRewindTabVisible))]
        [NotifyPropertyChangedFor(nameof(IsAudioTabVisible))]
        [NotifyPropertyChangedFor(nameof(IsActionTabVisible))]
        [NotifyPropertyChangedFor(nameof(IsSettingsTabVisible))]
        [NotifyPropertyChangedFor(nameof(HeaderTitle))]
        public partial MainTab CurrentTab { get; set; } = MainTab.Home;

        public bool IsHomeTabVisible => CurrentTab == MainTab.Home;
        public bool IsFolderTabVisible => CurrentTab == MainTab.Folder;
        public bool IsRewindTabVisible => CurrentTab == MainTab.Rewind;
        public bool IsAudioTabVisible => CurrentTab == MainTab.Audio;
        public bool IsActionTabVisible => CurrentTab == MainTab.Action;
        public bool IsSettingsTabVisible => CurrentTab == MainTab.Settings;

        // --- リワインドサブタブ (0: 画面 / 1: 音声) ---

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsScreenRewindSubTabVisible))]
        [NotifyPropertyChangedFor(nameof(IsAudioRewindSubTabVisible))]
        public partial int SelectedRewindSubTabIndex { get; set; } = 0;

        public bool IsScreenRewindSubTabVisible => SelectedRewindSubTabIndex == 0;
        public bool IsAudioRewindSubTabVisible => SelectedRewindSubTabIndex == 1;

        [ObservableProperty]
        public partial bool IsAudioRewindEnabled { get; set; }

        [ObservableProperty]
        public partial int SelectedAudioRewindSourceIndex { get; set; } = 0;

        [ObservableProperty]
        public partial int SelectedAudioRewindDurationIndex { get; set; } = 2; // 既定 5分

        [ObservableProperty]
        public partial int SelectedAudioRewindExportFormatIndex { get; set; } = 1; // 既定 MP3

        [ObservableProperty]
        public partial int SelectedAudioRewindQualityIndex { get; set; } = 1; // 既定 中音質

        [ObservableProperty]
        public partial int SelectedAudioTranscriptionLanguageIndex { get; set; } = 0; // 既定 日本語

        private System.Threading.CancellationTokenSource? _modelDownloadCts;

        [ObservableProperty]
        public partial string TranscriptionModelStatusText { get; set; } = "未ダウンロード（ReazonSpeech + 話者識別 / 約 198 MB）";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanDownloadTranscriptionModel))]
        [NotifyPropertyChangedFor(nameof(CanDeleteTranscriptionModel))]
        public partial bool IsTranscriptionModelDownloaded { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanDownloadTranscriptionModel))]
        [NotifyPropertyChangedFor(nameof(CanDeleteTranscriptionModel))]
        public partial bool IsTranscriptionModelDownloading { get; set; }

        [ObservableProperty]
        public partial double TranscriptionModelDownloadProgress { get; set; }

        public bool CanDownloadTranscriptionModel => !IsTranscriptionModelDownloaded && !IsTranscriptionModelDownloading;
        public bool CanDeleteTranscriptionModel => IsTranscriptionModelDownloaded && !IsTranscriptionModelDownloading;

        [ObservableProperty]
        public partial bool IsBackgroundTranscriptionEnabled { get; set; } = true;

        [ObservableProperty]
        public partial bool IsAutoRecordTranscriptionEnabled { get; set; } = false;

        [ObservableProperty]
        public partial bool IsAutoExportTranscriptEnabled { get; set; }

        [ObservableProperty]
        public partial string AutoExportTranscriptFolderDisplay { get; set; } = "未指定（ドキュメント\\Caiqelle\\Transcripts）";

        [ObservableProperty]
        public partial string CustomTranscriptionDictionary { get; set; } = string.Empty;

        [ObservableProperty]
        public partial bool IsAutoTranscribeAfterSaveEnabled { get; set; } = true;

        [ObservableProperty]
        public partial bool IsRemoveTranscriptionFillersEnabled { get; set; } = false;

        /// <summary>
        /// 録音保存後の自動文字起こしがONのときのみ「テキストのみ」「テキストと音声」を選択可能にする
        /// </summary>
        public bool IsTextExportOptionEnabled => IsAutoTranscribeAfterSaveEnabled;

        [ObservableProperty]
        public partial int SelectedRecorderAutoExportModeIndex { get; set; } = 2; // 既定 テキストと音声

        [ObservableProperty]
        public partial bool IsRecorderCaiqelleBarEnabled { get; set; } = true;

        [ObservableProperty]
        public partial bool IsCaiqelleBarAlwaysVisible { get; set; } = false;

        [ObservableProperty]
        public partial int SelectedCaiqelleBarPositionIndex { get; set; } = 0; // 既定 上部中央

        [ObservableProperty]
        public partial int SelectedLiveAccuracyIndex { get; set; } = 1; // 既定 バランス

        [ObservableProperty]
        public partial int SelectedPostRecordAccuracyIndex { get; set; } = 1; // 既定 バランス

        [ObservableProperty]
        public partial int SelectedFileAccuracyIndex { get; set; } = 1; // 既定 バランス

        [ObservableProperty]
        public partial bool CanChangeTranscriptionAccuracy { get; set; } = true;

        private bool _isTranscriptionActiveSubscribed;

        [ObservableProperty]
        public partial bool IsAudioRewindStatusVisible { get; set; }

        [ObservableProperty]
        public partial string AudioRewindStatusText { get; set; } = "自動録音停止中";

        [ObservableProperty]
        public partial string AudioRewindPauseButtonText { get; set; } = "一時停止";

        [ObservableProperty]
        public partial string AudioRewindPauseButtonGlyph { get; set; } = "\uE769";

        [ObservableProperty]
        public partial string AudioRewindMemoryEstimateText { get; set; } = "約 53 MB（44.1kHz Stereo・5分保持）";

        [ObservableProperty]
        public partial string AudioRewindMemoryInfoTitle { get; set; } = "音声リワインド (試験機能)";

        [ObservableProperty]
        public partial InfoBarSeverity AudioRewindMemoryInfoSeverity { get; set; } = InfoBarSeverity.Informational;

        public string HeaderTitle => CurrentTab switch
        {
            MainTab.Home => "クイック アクセス",
            MainTab.Folder => "フォルダ管理",
            MainTab.Rewind => "リワインド",
            MainTab.Audio => "録音・文字起こし",
            MainTab.Action => "アクション",
            MainTab.Settings => "設定",
            _ => "クイック アクセス"
        };

        // --- What's New バナー ---

        [ObservableProperty]
        public partial bool IsWhatsNewVisible { get; set; }

        [ObservableProperty]
        public partial string WhatsNewTitle { get; set; } = string.Empty;

        // --- リワインド状態カード ---

        [ObservableProperty]
        public partial bool IsRewindStatusVisible { get; set; }

        [ObservableProperty]
        public partial string RewindStatusText { get; set; } = string.Empty;

        // --- フォルダ管理タブ ---

        [ObservableProperty]
        public partial int SelectedFolderSubTabIndex { get; set; }

        public string FolderTabHeaderTitle => SelectedFolderSubTabIndex == 1 ? "録音保存先フォルダ" : "画像保存先フォルダ";
        public string FolderTabDefaultRootText => SelectedFolderSubTabIndex == 1
            ? @"標準フォルダ: Documents\Caiqelle\Recordings"
            : @"標準フォルダ: Pictures\Caiqelle";

        partial void OnSelectedFolderSubTabIndexChanged(int value)
        {
            IsValidationErrorOpen = false;
            ReloadCurrentFolderMappings();
            OnPropertyChanged(nameof(FolderTabHeaderTitle));
            OnPropertyChanged(nameof(FolderTabDefaultRootText));
        }

        public ObservableCollection<FolderMapping> Mappings { get; } = new();

        public string FolderMappingCountText => $"{Mappings.Count}/{SettingsManager.MaxFolderMappingCount}";
        public bool CanAddFolderMapping => Mappings.Count < SettingsManager.MaxFolderMappingCount;
        public bool IsFolderLimitReached => !CanAddFolderMapping;

        [ObservableProperty]
        public partial string FolderNameInput { get; set; } = string.Empty;

        partial void OnFolderNameInputChanged(string value)
        {
            IsValidationErrorOpen = false;
        }

        [ObservableProperty]
        public partial string KeyInput { get; set; } = string.Empty;

        partial void OnKeyInputChanged(string value)
        {
            IsValidationErrorOpen = false;
        }

        [ObservableProperty]
        public partial bool IsValidationErrorOpen { get; set; }

        [ObservableProperty]
        public partial string ValidationErrorMessage { get; set; } = string.Empty;

        // --- リワインド設定タブ ---

        [ObservableProperty]
        public partial bool IsRewindEnabled { get; set; }

        [ObservableProperty]
        public partial bool CanEnableRewind { get; set; } = true;

        [ObservableProperty]
        public partial string RewindPauseButtonText { get; set; } = "一時停止";

        [ObservableProperty]
        public partial string RewindPauseButtonGlyph { get; set; } = "\uE769";

        [ObservableProperty]
        public partial bool IsRewindTileCompressionEnabled { get; set; } = false;

        [ObservableProperty]
        public partial string RewindMemoryInfoTitle { get; set; } = "メモリ搭載量に応じた制限について";

        [ObservableProperty]
        public partial string RewindMemoryInfoMessage { get; set; } = string.Empty;

        [ObservableProperty]
        public partial InfoBarSeverity RewindMemoryInfoSeverity { get; set; } = InfoBarSeverity.Informational;

        public ObservableCollection<SelectableOption> RewindDurationOptions { get; } = new()
        {
            new SelectableOption("3秒", "3"),
            new SelectableOption("5秒", "5"),
            new SelectableOption("10秒", "10"),
            new SelectableOption("20秒", "20"),
            new SelectableOption("30秒", "30"),
            new SelectableOption("60秒", "60"),
            new SelectableOption("1分30秒", "90"),
            new SelectableOption("2分", "120"),
            new SelectableOption("3分", "180"),
            new SelectableOption("4分", "240"),
            new SelectableOption("5分", "300"),
            new SelectableOption("10分", "600"),
            new SelectableOption("15分", "900"),
            new SelectableOption("20分", "1200")
        };

        public ObservableCollection<SelectableOption> RewindQualityOptions { get; } = new()
        {
            new SelectableOption("低画質(720p)", "720p"),
            new SelectableOption("中画質(FullHD)", "FulHD"),
            new SelectableOption("高画質(2K)", "2K"),
            new SelectableOption("最高画質(4K)", "4K")
        };

        public ObservableCollection<SelectableOption> RewindIntervalOptions { get; } = new()
        {
            new SelectableOption("1秒(デフォルト)", "1"),
            new SelectableOption("2秒", "2"),
            new SelectableOption("3秒", "3"),
            new SelectableOption("4秒", "4"),
            new SelectableOption("5秒", "5")
        };

        [ObservableProperty]
        public partial string SelectedRewindDuration { get; set; } = "30";

        [ObservableProperty]
        public partial string SelectedRewindQuality { get; set; } = "FulHD";

        [ObservableProperty]
        public partial string SelectedRewindInterval { get; set; } = "1";

        // --- 全体設定タブ ---

        public ObservableCollection<SelectableOption> ImageFormatOptions { get; } = new()
        {
            new SelectableOption("PNG", "PNG"),
            new SelectableOption("JPEG", "JPEG")
        };

        public ObservableCollection<SelectableOption> ImageCompressionOptions { get; } = new()
        {
            new SelectableOption("最高画質(100%)", "100"),
            new SelectableOption("高画質(90%)", "90"),
            new SelectableOption("標準(70%)", "70"),
            new SelectableOption("低画質(50%)", "50")
        };

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsImageCompressionEnabled))]
        public partial string SelectedImageFormat { get; set; } = "PNG";

        public bool IsImageCompressionEnabled => SelectedImageFormat != "PNG";

        [ObservableProperty]
        public partial string SelectedJpegQuality { get; set; } = "90";

        [ObservableProperty]
        public partial bool IsHijackPrintScreen { get; set; }

        [ObservableProperty]
        public partial bool IsHijackWinShiftS { get; set; }

        [ObservableProperty]
        public partial bool IsRunAtStartup { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanConfigureAutoSaveFolders))]
        public partial bool IsAutoCopyToClipboard { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanConfigureAutoSaveFolders))]
        public partial bool IsAutoSaveAfterCopyEnabled { get; set; }

        public bool CanConfigureAutoSaveFolders => IsAutoCopyToClipboard && IsAutoSaveAfterCopyEnabled;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(AutoSaveRegionFolderDisplay))]
        public partial string AutoSaveRegionFolderPath { get; set; } = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(AutoSaveWindowFolderDisplay))]
        public partial string AutoSaveWindowFolderPath { get; set; } = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(AutoSaveFullscreenFolderDisplay))]
        public partial string AutoSaveFullscreenFolderPath { get; set; } = string.Empty;

        public string AutoSaveRegionFolderDisplay => string.IsNullOrWhiteSpace(AutoSaveRegionFolderPath) ? "未設定" : AutoSaveRegionFolderPath;
        public string AutoSaveWindowFolderDisplay => string.IsNullOrWhiteSpace(AutoSaveWindowFolderPath) ? "未設定" : AutoSaveWindowFolderPath;
        public string AutoSaveFullscreenFolderDisplay => string.IsNullOrWhiteSpace(AutoSaveFullscreenFolderPath) ? "未設定" : AutoSaveFullscreenFolderPath;

        [ObservableProperty]
        public partial bool IsIgnoreOutsideSelectionClick { get; set; } = true;

        [ObservableProperty]
        public partial bool IsStickyTextStealthMode { get; set; } = false;

        [ObservableProperty]
        public partial bool IsStickyTextSaveEnabled { get; set; } = false;

        [ObservableProperty]
        public partial bool IsStickyTextRestoreOnOpen { get; set; } = true;

        [ObservableProperty]
        public partial bool IsAutoUpdateEnabled { get; set; }

        [ObservableProperty]
        public partial bool IsUpdateNotificationEnabled { get; set; } = true;

        [ObservableProperty]
        public partial string VersionText { get; set; } = "v0.1.0";

        [ObservableProperty]
        public partial string UpdateStatusText { get; set; } = string.Empty;

        [ObservableProperty]
        public partial bool IsUpdateStatusVisible { get; set; }

        [ObservableProperty]
        public partial bool IsRestartToUpdateVisible { get; set; }

        [ObservableProperty]
        public partial string PendingUpdateBannerText { get; set; } = string.Empty;

        public ObservableCollection<AccentThemeOption> AccentThemeOptions { get; } = new();

        [ObservableProperty]
        public partial AccentTheme SelectedAccentTheme { get; set; } = AccentTheme.Red;

        public int SelectedAccentThemeIndex
        {
            get
            {
                for (int i = 0; i < AccentThemeOptions.Count; i++)
                {
                    if (AccentThemeOptions[i].Value == SelectedAccentTheme) return i;
                }
                return 0;
            }
            set
            {
                if (value >= 0 && value < AccentThemeOptions.Count)
                {
                    SelectedAccentTheme = AccentThemeOptions[value].Value;
                }
            }
        }

        public ObservableCollection<AppThemeOption> AppThemeOptions { get; } = new()
        {
            new AppThemeOption(AppThemeMode.System, "システム既定"),
            new AppThemeOption(AppThemeMode.Light, "ライト"),
            new AppThemeOption(AppThemeMode.Dark, "ダーク")
        };

        [ObservableProperty]
        public partial AppThemeMode SelectedAppTheme { get; set; } = AppThemeMode.System;

        public int SelectedAppThemeIndex
        {
            get => (int)SelectedAppTheme;
            set
            {
                if (value >= 0 && value < AppThemeOptions.Count)
                {
                    SelectedAppTheme = AppThemeOptions[value].Value;
                }
            }
        }

        public ObservableCollection<UiDesignStyleOption> UiDesignStyleOptions { get; } = new()
        {
            new UiDesignStyleOption(UiDesignStyle.Default, "デフォルト"),
            new UiDesignStyleOption(UiDesignStyle.Frost, "フロスト")
        };

        [ObservableProperty]
        public partial UiDesignStyle SelectedUiDesignStyle { get; set; } = UiDesignStyle.Default;

        public int SelectedUiDesignStyleIndex
        {
            get => (int)SelectedUiDesignStyle;
            set
            {
                if (value >= 0 && value < UiDesignStyleOptions.Count)
                {
                    SelectedUiDesignStyle = UiDesignStyleOptions[value].Value;
                }
            }
        }

        public ObservableCollection<QuickAccessPositionOption> QuickAccessPositionOptions { get; } = new()
        {
            new QuickAccessPositionOption(QuickAccessWindowPosition.Top, "画面上部中央"),
            new QuickAccessPositionOption(QuickAccessWindowPosition.Bottom, "画面下部中央"),
            new QuickAccessPositionOption(QuickAccessWindowPosition.Left, "画面左端中央"),
            new QuickAccessPositionOption(QuickAccessWindowPosition.Right, "画面右端中央"),
            new QuickAccessPositionOption(QuickAccessWindowPosition.Center, "画面中央")
        };

        [ObservableProperty]
        public partial QuickAccessWindowPosition SelectedQuickAccessPosition { get; set; } = QuickAccessWindowPosition.Top;

        public int SelectedQuickAccessPositionIndex
        {
            get => (int)SelectedQuickAccessPosition;
            set
            {
                if (value >= 0 && value < QuickAccessPositionOptions.Count)
                {
                    SelectedQuickAccessPosition = QuickAccessPositionOptions[value].Value;
                }
            }
        }

        public MainViewModel(
            SettingsManager settings,
            RewindService rewindService,
            HookService hookService,
            ScreenshotService screenshotService,
            StartupService startupService,
            NotificationService notificationService,
            ThemeService themeService,
            StickyTextService stickyTextService,
            ActionService? actionService = null,
            UpdateService? updateService = null,
            Services.Audio.AudioRewindService? audioRewindService = null,
            Services.Audio.SherpaModelManager? sherpaModelManager = null)
        {
            _settings = settings;
            _rewindService = rewindService;
            _audioRewindService = audioRewindService;
            _sherpaModelManager = sherpaModelManager;
            _hookService = hookService;
            _screenshotService = screenshotService;
            _startupService = startupService;
            _notificationService = notificationService;
            _themeService = themeService;
            _stickyTextService = stickyTextService;
            _actionService = actionService;
            _updateService = updateService;
            _dispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

            foreach (var info in ThemeService.AvailableThemes)
            {
                AccentThemeOptions.Add(new AccentThemeOption(info));
            }

            InitializeFromSettings();

            _rewindService.StateChanged += RewindService_StateChanged;
            if (_audioRewindService != null)
            {
                _audioRewindService.StateChanged += AudioRewindService_StateChanged;
            }
            _settings.MappingsChanged += Settings_MappingsChanged;
            _settings.AudioMappingsChanged += Settings_AudioMappingsChanged;
            _settings.AutoCopyChanged += Settings_AutoCopyChanged;
            _settings.AudioRewindSourceChanged += Settings_AudioRewindSourceChanged;
            Mappings.CollectionChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(FolderMappingCountText));
                OnPropertyChanged(nameof(CanAddFolderMapping));
                OnPropertyChanged(nameof(IsFolderLimitReached));
            };
            ActionMappings.CollectionChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(ActionMappingCountText));
                OnPropertyChanged(nameof(CanAddActionMapping));
                OnPropertyChanged(nameof(IsActionLimitReached));
            };
            ActionPromptSnippets.CollectionChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(ActionPromptCountText));
                OnPropertyChanged(nameof(CanAddActionPromptSnippet));
                OnPropertyChanged(nameof(IsActionPromptLimitReached));
            };
            if (_updateService != null)
            {
                _updateService.UpdateDownloaded += UpdateService_UpdateDownloaded;
                if (_updateService.HasPendingUpdate)
                {
                    ApplyPendingUpdateUi(_updateService.PendingUpdateVersion ?? string.Empty);
                }
            }
            _ = CheckAndShowWhatsNewBannerAsync();
        }

        private void UpdateService_UpdateDownloaded(string version)
        {
            _dispatcherQueue?.TryEnqueue(() => ApplyPendingUpdateUi(version));
        }

        private void ApplyPendingUpdateUi(string version)
        {
            IsUpdateStatusVisible = true;
            UpdateStatusText = string.IsNullOrEmpty(version)
                ? "更新の準備が完了しました。"
                : $"新バージョン ({version}) の準備が完了しました。";
            PendingUpdateBannerText = string.IsNullOrEmpty(version)
                ? "アップデートの適用準備が完了しました"
                : $"新バージョン ({version}) の適用準備が完了しました";
            IsRestartToUpdateVisible = true;
        }

        private void Settings_AutoCopyChanged() => SyncAutoCopyFromSettings();

        private void Settings_AudioRewindSourceChanged()
        {
            _dispatcherQueue?.TryEnqueue(() =>
            {
                int idx = (int)_settings.AudioRewindSource;
                if (SelectedAudioRewindSourceIndex == idx) return;
                bool prev = _isInitializing;
                _isInitializing = true;
                try
                {
                    SelectedAudioRewindSourceIndex = idx;
                    UpdateAudioRewindStatusCard();
                }
                finally
                {
                    _isInitializing = prev;
                }
            });
        }

        private void Settings_MappingsChanged()
        {
            _dispatcherQueue?.TryEnqueue(() =>
            {
                if (SelectedFolderSubTabIndex == 0)
                {
                    ReloadCurrentFolderMappings();
                }
                RefreshAutoSaveFolderOptions();
            });
        }

        private void Settings_AudioMappingsChanged()
        {
            _dispatcherQueue?.TryEnqueue(() =>
            {
                if (SelectedFolderSubTabIndex == 1)
                {
                    ReloadCurrentFolderMappings();
                }
            });
        }

        private void ReloadCurrentFolderMappings()
        {
            Mappings.Clear();
            var source = SelectedFolderSubTabIndex == 1
                ? _settings.AudioFolderMappings
                : _settings.ImageFolderMappings;
            foreach (var mapping in source)
            {
                Mappings.Add(mapping);
            }
        }

        private void RefreshAutoSaveFolderOptions()
        {
            AutoSaveRegionFolderPath = SettingsManager.TryNormalizeAutoSaveFolderPath(_settings.AutoSaveRegionFolderName, out string regionPath)
                ? regionPath : string.Empty;
            AutoSaveWindowFolderPath = SettingsManager.TryNormalizeAutoSaveFolderPath(_settings.AutoSaveWindowFolderName, out string windowPath)
                ? windowPath : string.Empty;
            AutoSaveFullscreenFolderPath = SettingsManager.TryNormalizeAutoSaveFolderPath(_settings.AutoSaveFullscreenFolderName, out string fullPath)
                ? fullPath : string.Empty;
        }

        public bool SetAutoSaveFolder(string kind, string? rawPath)
        {
            string normalized = string.Empty;
            if (!string.IsNullOrWhiteSpace(rawPath) && !SettingsManager.TryNormalizeAutoSaveFolderPath(rawPath, out normalized))
            {
                return false;
            }

            switch (kind)
            {
                case "Region":
                    _settings.AutoSaveRegionFolderName = normalized;
                    AutoSaveRegionFolderPath = normalized;
                    break;
                case "Window":
                    _settings.AutoSaveWindowFolderName = normalized;
                    AutoSaveWindowFolderPath = normalized;
                    break;
                case "Fullscreen":
                    _settings.AutoSaveFullscreenFolderName = normalized;
                    AutoSaveFullscreenFolderPath = normalized;
                    break;
                default:
                    return false;
            }

            _settings.SaveSettings();
            return true;
        }

        private void InitializeFromSettings()
        {
            _isInitializing = true;
            try
            {
                ReloadCurrentFolderMappings();

                IsHijackPrintScreen = _settings.IsHijackPrintScreen;
                IsHijackWinShiftS = _settings.IsHijackWinShiftS;
                IsRunAtStartup = _settings.IsRunAtStartup;
                IsAutoCopyToClipboard = _settings.IsAutoCopyToClipboard;
                IsAutoSaveAfterCopyEnabled = _settings.IsAutoSaveAfterCopyEnabled;
                RefreshAutoSaveFolderOptions();
                IsIgnoreOutsideSelectionClick = _settings.IsIgnoreOutsideSelectionClick;
                IsStickyTextStealthMode = _settings.IsStickyTextStealthMode;
                IsStickyTextSaveEnabled = _settings.IsStickyTextSaveEnabled;
                IsStickyTextRestoreOnOpen = _settings.IsStickyTextRestoreOnOpen;
                IsAutoUpdateEnabled = _settings.IsAutoUpdateEnabled;
                IsUpdateNotificationEnabled = _settings.IsUpdateNotificationEnabled;

                IsActionAutoDetectEnabled = _settings.IsActionAutoDetectEnabled;
                IsActionOnlyOnBrowsers = _settings.IsActionOnlyOnBrowsers;
                ActionRestoreClipboardAfterFill = _settings.ActionRestoreClipboardAfterFill;
                IsActionUrlWhitelistEnabled = _settings.IsActionUrlWhitelistEnabled;
                IsActionUiaHybridEnabled = _settings.IsActionUiaHybridEnabled;
                IsActionPromptExpandEnabled = _settings.IsActionPromptExpandEnabled;
                IsActionErrorAssistEnabled = _settings.IsActionErrorAssistEnabled;
                SelectedActionErrorSearchEngineIndex = (int)_settings.ActionErrorSearchEngine;
                ActionUrlWhitelist.Clear();
                foreach (var url in _settings.ActionUrlWhitelist)
                {
                    ActionUrlWhitelist.Add(url);
                }
                ActionMappings.Clear();
                foreach (var actionItem in _settings.ActionMappings)
                {
                    ActionMappings.Add(actionItem);
                }
                ActionPromptSnippets.Clear();
                foreach (var snippet in _settings.ActionPromptSnippets)
                {
                    ActionPromptSnippets.Add(snippet);
                }

                OnPropertyChanged(nameof(RewindToggleShortcutText));
                OnPropertyChanged(nameof(AutoCopyToggleShortcutText));

                VersionText = $"v{GetCurrentVersionString()}";

                SelectedImageFormat = string.IsNullOrEmpty(_settings.ImageFormat) ? "PNG" : _settings.ImageFormat;
                SelectedJpegQuality = _settings.JpegQuality.ToString();
                SelectedAccentTheme = _settings.AccentTheme;
                SelectedAppTheme = _settings.AppThemeMode;
                SelectedUiDesignStyle = _settings.UiDesignStyle;
                SelectedQuickAccessPosition = _settings.QuickAccessPosition;

                LoadRewindSettings();
                UpdateRewindUIConstraints();

                _hookService.IsHijackPrintScreen = _settings.IsHijackPrintScreen;
                _hookService.IsHijackWinShiftS = _settings.IsHijackWinShiftS;
                _hookService.IsRewindEnabled = _settings.IsRewindEnabled;
                _hookService.IsAudioRewindEnabled = _settings.IsAudioRewindEnabled;
                _hookService.RewindToggleShortcut = _settings.RewindToggleShortcut;
                _hookService.AudioRewindToggleShortcut = _settings.AudioRewindToggleShortcut;
                // CaiqelleBar は Alt+PrtSc 一本化のため、旧ショートカットフックは null のまま維持する
                _hookService.CaiqelleBarToggleShortcut = null;
                _hookService.AutoCopyToggleShortcut = _settings.AutoCopyToggleShortcut;

                OnPropertyChanged(nameof(RewindToggleShortcutText));
                OnPropertyChanged(nameof(AudioRewindToggleShortcutText));
                OnPropertyChanged(nameof(CaiqelleBarToggleShortcutText));
                OnPropertyChanged(nameof(AutoCopyToggleShortcutText));

                UpdateRewindStatusCard();
                LoadAudioRewindSettings();
                UpdateAudioRewindStatusCard();
            }
            finally
            {
                _isInitializing = false;
            }
        }

        private void RewindService_StateChanged(object? sender, EventArgs e)
        {
            _dispatcherQueue?.TryEnqueue(UpdateRewindStatusCard);
        }

        private void UpdateRewindStatusCard()
        {
            if (!_settings.IsRewindEnabled)
            {
                IsRewindStatusVisible = false;
                return;
            }

            IsRewindStatusVisible = true;
            string durationLabel = FormatDuration(_settings.RewindDurationSeconds);
            int intervalSec = _settings.RewindCaptureIntervalSeconds;
            bool isPausedState = !_rewindService.IsRunning || _rewindService.IsPaused;
            RewindStatusText = isPausedState
                ? $"リワインド一時停止中 ({durationLabel} / {_settings.RewindQuality} / {intervalSec}秒間隔)"
                : $"リワインド録画中 ({durationLabel} / {_settings.RewindQuality} / {intervalSec}秒間隔)";
            RewindPauseButtonText = isPausedState ? "再開" : "一時停止";
            RewindPauseButtonGlyph = isPausedState ? "\uE768" : "\uE769";
        }

        [RelayCommand]
        private void ToggleRewindPause()
        {
            if (!_settings.IsRewindEnabled) return;

            if (_rewindService.IsRunning && !_rewindService.IsPaused)
            {
                _rewindService.Pause();
            }
            else if (_rewindService.IsRunning)
            {
                _rewindService.Resume();
            }
            else
            {
                _rewindService.Start(clearBuffer: false);
            }
            UpdateRewindStatusCard();
        }

        private void AudioRewindService_StateChanged(object? sender, EventArgs e)
        {
            _dispatcherQueue?.TryEnqueue(UpdateAudioRewindStatusCard);
        }

        private void LoadAudioRewindSettings()
        {
            IsAudioRewindEnabled = _settings.IsAudioRewindEnabled;
            SelectedAudioRewindSourceIndex = (int)_settings.AudioRewindSource;
            SelectedAudioRewindDurationIndex = _settings.AudioRewindDurationSeconds switch
            {
                <= 60 => 0,
                <= 180 => 1,
                <= 300 => 2,
                <= 600 => 3,
                <= 900 => 4,
                <= 1200 => 5,
                _ => 6
            };
            SelectedAudioRewindExportFormatIndex = (int)_settings.AudioRewindExportFormat;
            SelectedAudioRewindQualityIndex = (int)_settings.AudioRewindQuality;
            SelectedAudioTranscriptionLanguageIndex = (int)_settings.AudioTranscriptionLanguage;
            IsBackgroundTranscriptionEnabled = _settings.IsBackgroundTranscriptionEnabled;
            IsAutoRecordTranscriptionEnabled = _settings.IsAutoRecordTranscriptionEnabled;
            IsAutoExportTranscriptEnabled = _settings.IsAutoExportTranscriptEnabled;
            AutoExportTranscriptFolderDisplay = string.IsNullOrWhiteSpace(_settings.AutoExportTranscriptFolderPath)
                ? "デフォルト(ドキュメント\\Caiqelle\\Transcripts)"
                : _settings.AutoExportTranscriptFolderPath;
            CustomTranscriptionDictionary = _settings.CustomTranscriptionDictionary;
            IsAutoTranscribeAfterSaveEnabled = _settings.IsAutoTranscribeAfterSaveEnabled;
            IsRemoveTranscriptionFillersEnabled = _settings.IsRemoveTranscriptionFillersEnabled;
            Services.Audio.JapaneseTextNormalizer.IsRemoveFillersEnabled = IsRemoveTranscriptionFillersEnabled;
            if (!IsAutoTranscribeAfterSaveEnabled && _settings.RecorderAutoExportMode != RecorderAutoExportMode.AudioOnly)
            {
                _settings.RecorderAutoExportMode = RecorderAutoExportMode.AudioOnly;
                _settings.SaveSettings();
            }
            SelectedRecorderAutoExportModeIndex = (int)_settings.RecorderAutoExportMode;
            OnPropertyChanged(nameof(IsTextExportOptionEnabled));
            IsRecorderCaiqelleBarEnabled = _settings.IsRecorderCaiqelleBarEnabled;
            IsCaiqelleBarAlwaysVisible = _settings.IsCaiqelleBarAlwaysVisible;
            SelectedCaiqelleBarPositionIndex = (int)_settings.CaiqelleBarPosition;
            SelectedLiveAccuracyIndex = (int)_settings.LiveTranscriptionAccuracyMode;
            SelectedPostRecordAccuracyIndex = (int)_settings.PostRecordTranscriptionAccuracyMode;
            SelectedFileAccuracyIndex = (int)_settings.FileTranscriptionAccuracyMode;
            CanChangeTranscriptionAccuracy = !_settings.IsTranscriptionActive;
            if (!_isTranscriptionActiveSubscribed)
            {
                _isTranscriptionActiveSubscribed = true;
                _settings.TranscriptionActiveStateChanged += OnTranscriptionActiveStateChanged;
                _settings.AudioSettingsChanged += OnExternalAudioSettingsChanged;
                _settings.CaiqelleBarSettingsChanged += OnExternalAudioSettingsChanged;
            }
            Services.Audio.JapaneseTextNormalizer.SetCustomReplacements(_settings.CustomTranscriptionDictionary);
            UpdateAudioRewindMemoryEstimateText();
            UpdateAudioRewindStatusCard();
            RefreshTranscriptionModelStatus();
        }

        partial void OnIsBackgroundTranscriptionEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsBackgroundTranscriptionEnabled = value;
            _settings.SaveSettings();
            _settings.NotifyBackgroundTranscriptionSettingChanged();
        }

        partial void OnIsAutoRecordTranscriptionEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsAutoRecordTranscriptionEnabled = value;
            _settings.SaveSettings();
        }

        partial void OnIsAutoExportTranscriptEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsAutoExportTranscriptEnabled = value;
            _settings.SaveSettings();
            _settings.NotifyAudioSettingsChanged();
        }

        partial void OnCustomTranscriptionDictionaryChanged(string value)
        {
            if (_isInitializing) return;
            _settings.CustomTranscriptionDictionary = value ?? string.Empty;
            _settings.SaveSettings();
            Services.Audio.JapaneseTextNormalizer.SetCustomReplacements(_settings.CustomTranscriptionDictionary);
            _settings.NotifyCustomTranscriptionDictionaryChanged();
        }

        partial void OnIsAutoTranscribeAfterSaveEnabledChanged(bool value)
        {
            OnPropertyChanged(nameof(IsTextExportOptionEnabled));
            if (_isInitializing) return;
            _settings.IsAutoTranscribeAfterSaveEnabled = value;
            if (!value)
            {
                _settings.RecorderAutoExportMode = RecorderAutoExportMode.AudioOnly;
                if (SelectedRecorderAutoExportModeIndex != (int)RecorderAutoExportMode.AudioOnly)
                {
                    SelectedRecorderAutoExportModeIndex = (int)RecorderAutoExportMode.AudioOnly;
                }
            }
            _settings.SaveSettings();
            _settings.NotifyAudioSettingsChanged();
        }

        partial void OnIsRemoveTranscriptionFillersEnabledChanged(bool value)
        {
            Services.Audio.JapaneseTextNormalizer.IsRemoveFillersEnabled = value;
            if (_isInitializing) return;
            _settings.IsRemoveTranscriptionFillersEnabled = value;
            _settings.SaveSettings();
        }

        partial void OnSelectedRecorderAutoExportModeIndexChanged(int value)
        {
            if (_isInitializing) return;
            if (!IsAutoTranscribeAfterSaveEnabled && value != (int)RecorderAutoExportMode.AudioOnly)
            {
                SelectedRecorderAutoExportModeIndex = (int)RecorderAutoExportMode.AudioOnly;
                return;
            }
            _settings.RecorderAutoExportMode = (RecorderAutoExportMode)Math.Clamp(value, 0, 2);
            _settings.SaveSettings();
            _settings.NotifyAudioSettingsChanged();
        }

        partial void OnIsRecorderCaiqelleBarEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsRecorderCaiqelleBarEnabled = value;
            _settings.SaveSettings();
            _settings.NotifyCaiqelleBarSettingsChanged();
        }

        partial void OnIsCaiqelleBarAlwaysVisibleChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsCaiqelleBarAlwaysVisible = value;
            _settings.SaveSettings();
            _settings.NotifyCaiqelleBarSettingsChanged();
        }

        partial void OnSelectedCaiqelleBarPositionIndexChanged(int value)
        {
            if (_isInitializing) return;
            _settings.CaiqelleBarPosition = (CaiqelleBarPosition)Math.Clamp(value, 0, 3);
            _settings.SaveSettings();
            _settings.NotifyCaiqelleBarSettingsChanged();
        }

        private void OnExternalAudioSettingsChanged()
        {
            void Reload()
            {
                _isInitializing = true;
                try
                {
                    LoadAudioRewindSettings();
                }
                finally
                {
                    _isInitializing = false;
                }
            }
            if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
            {
                _dispatcherQueue.TryEnqueue(Reload);
            }
            else
            {
                Reload();
            }
        }

        private void OnTranscriptionActiveStateChanged(bool isActive)
        {
            if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
            {
                _dispatcherQueue.TryEnqueue(() => CanChangeTranscriptionAccuracy = !isActive);
            }
            else
            {
                CanChangeTranscriptionAccuracy = !isActive;
            }
        }

        partial void OnSelectedLiveAccuracyIndexChanged(int value)
        {
            if (_isInitializing) return;
            if (_settings.IsTranscriptionActive)
            {
                SelectedLiveAccuracyIndex = (int)_settings.LiveTranscriptionAccuracyMode;
                return;
            }
            _settings.LiveTranscriptionAccuracyMode = (TranscriptionAccuracyMode)Math.Clamp(value, 0, 2);
            _settings.SaveSettings();
            _settings.NotifyTranscriptionAccuracySettingsChanged();
        }

        partial void OnSelectedPostRecordAccuracyIndexChanged(int value)
        {
            if (_isInitializing) return;
            if (_settings.IsTranscriptionActive)
            {
                SelectedPostRecordAccuracyIndex = (int)_settings.PostRecordTranscriptionAccuracyMode;
                return;
            }
            _settings.PostRecordTranscriptionAccuracyMode = (TranscriptionAccuracyMode)Math.Clamp(value, 0, 2);
            _settings.SaveSettings();
            _settings.NotifyTranscriptionAccuracySettingsChanged();
        }

        partial void OnSelectedFileAccuracyIndexChanged(int value)
        {
            if (_isInitializing) return;
            if (_settings.IsTranscriptionActive)
            {
                SelectedFileAccuracyIndex = (int)_settings.FileTranscriptionAccuracyMode;
                return;
            }
            _settings.FileTranscriptionAccuracyMode = (TranscriptionAccuracyMode)Math.Clamp(value, 0, 2);
            _settings.SaveSettings();
            _settings.NotifyTranscriptionAccuracySettingsChanged();
        }

        public void SetAutoExportTranscriptFolder(string folderPath)
        {
            _settings.AutoExportTranscriptFolderPath = folderPath ?? string.Empty;
            _settings.SaveSettings();
            AutoExportTranscriptFolderDisplay = string.IsNullOrWhiteSpace(_settings.AutoExportTranscriptFolderPath)
                ? "デフォルト(ドキュメント\\Caiqelle\\Transcripts)"
                : _settings.AutoExportTranscriptFolderPath;
        }

        private void UpdateAudioRewindMemoryEstimateText()
        {
            int seconds = _settings.AudioRewindDurationSeconds;
            int minutes = Math.Max(1, seconds / 60);
            var spec = Services.Audio.AudioQualitySpec.FromPreset(_settings.AudioRewindQuality);
            int mb = (int)Math.Ceiling(seconds * (double)spec.BytesPerSecond / (1024.0 * 1024.0));

            double totalMemoryGb = 16.0;
            try
            {
                var memStatus = new MEMORYSTATUSEX();
                if (GlobalMemoryStatusEx(memStatus))
                {
                    totalMemoryGb = memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                }
            }
            catch { }

            // 搭載メモリ 16GB 未満（実効 14GB 未満）かつ 300MB 以上の場合のみ注意表示（16GB 以上は警告なし）
            if (totalMemoryGb < 14.0 && mb >= 300)
            {
                AudioRewindMemoryInfoSeverity = InfoBarSeverity.Warning;
                AudioRewindMemoryInfoTitle = "メモリ消費量に注意 (試験機能)";
                AudioRewindMemoryEstimateText = $"{spec.SummaryLabel} • {minutes}分保持で約 {mb} MB を使用します。必要に応じて時間または音質を調整してください。";
            }
            else
            {
                AudioRewindMemoryInfoSeverity = InfoBarSeverity.Informational;
                AudioRewindMemoryInfoTitle = "音声リワインド (試験機能)";
                AudioRewindMemoryEstimateText = $"{spec.SummaryLabel} • {minutes}分保持で約 {mb} MB";
            }
        }

        private void UpdateAudioRewindStatusCard()
        {
            if (!_settings.IsAudioRewindEnabled)
            {
                IsAudioRewindStatusVisible = false;
                return;
            }

            IsAudioRewindStatusVisible = true;
            int minutes = Math.Max(1, _settings.AudioRewindDurationSeconds / 60);
            string sourceLabel = _settings.AudioRewindSource switch
            {
                Services.Audio.AudioCaptureSource.MicOnly => "マイク",
                Services.Audio.AudioCaptureSource.Both => "システム + マイク",
                _ => "システム音声"
            };
            bool isPausedState = _audioRewindService == null || !_audioRewindService.IsRunning || _audioRewindService.IsPaused;
            AudioRewindStatusText = isPausedState
                ? $"自動録音一時停止中 ({minutes}分 / {sourceLabel})"
                : $"自動録音中 ({minutes}分 / {sourceLabel})";
            AudioRewindPauseButtonText = isPausedState ? "再開" : "一時停止";
            AudioRewindPauseButtonGlyph = isPausedState ? "\uE768" : "\uE769";
        }

        partial void OnIsAudioRewindEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsAudioRewindEnabled = value;
            _settings.SaveSettings();
            _hookService.IsAudioRewindEnabled = value;
            if (value)
            {
                _audioRewindService?.Start(clearBuffer: false);
            }
            else
            {
                _audioRewindService?.Stop(clearBuffer: false);
            }
            _settings.NotifyAudioSettingsChanged();
            UpdateAudioRewindStatusCard();
        }

        partial void OnSelectedAudioRewindSourceIndexChanged(int value)
        {
            if (_isInitializing) return;
            var source = (Services.Audio.AudioCaptureSource)Math.Clamp(value, 0, 2);
            _settings.AudioRewindSource = source;
            _settings.SaveSettings();
            _audioRewindService?.SetSource(source);
            _settings.NotifyAudioRewindSourceChanged();
            UpdateAudioRewindStatusCard();
        }

        partial void OnSelectedAudioRewindDurationIndexChanged(int value)
        {
            if (_isInitializing) return;
            int seconds = value switch
            {
                0 => 60,
                1 => 180,
                2 => 300,
                3 => 600,
                4 => 900,
                5 => 1200,
                _ => 1800
            };
            _settings.AudioRewindDurationSeconds = seconds;
            _settings.SaveSettings();
            _audioRewindService?.UpdateDurationSeconds(seconds);
            UpdateAudioRewindMemoryEstimateText();
            _settings.NotifyAudioSettingsChanged();
            UpdateAudioRewindStatusCard();
        }

        partial void OnSelectedAudioRewindExportFormatIndexChanged(int value)
        {
            if (_isInitializing) return;
            _settings.AudioRewindExportFormat = (Services.Audio.AudioExportFormat)Math.Clamp(value, 0, 2);
            _settings.SaveSettings();
        }

        public void ApplyAudioRewindQualityIndex(int value)
        {
            int clamped = Math.Clamp(value, 0, 3);
            SelectedAudioRewindQualityIndex = clamped;
        }

        partial void OnSelectedAudioRewindQualityIndexChanged(int value)
        {
            if (_isInitializing) return;
            var preset = (Services.Audio.AudioQualityPreset)Math.Clamp(value, 0, 3);
            _settings.AudioRewindQuality = preset;
            _settings.SaveSettings();
            _audioRewindService?.SetQualityPreset(preset);
            UpdateAudioRewindMemoryEstimateText();
            UpdateAudioRewindStatusCard();
        }

        partial void OnSelectedAudioTranscriptionLanguageIndexChanged(int value)
        {
            if (_isInitializing) return;
            _settings.AudioTranscriptionLanguage = (AudioTranscriptionLanguage)Math.Clamp(value, 0, 2);
            _settings.SaveSettings();
        }

        public void RefreshTranscriptionModelStatus()
        {
            if (IsTranscriptionModelDownloading) return;

            if (_sherpaModelManager == null)
            {
                IsTranscriptionModelDownloaded = false;
                TranscriptionModelStatusText = "未ダウンロード（ReazonSpeech + 話者識別 / 約 198 MB / Apache 2.0）";
                return;
            }

            bool ready = _sherpaModelManager.IsModelDownloaded;
            bool anyFiles = _sherpaModelManager.HasAnyDownloadedModel();
            IsTranscriptionModelDownloaded = ready || anyFiles;

            if (ready)
            {
                long bytes = _sherpaModelManager.GetDownloadedModelSizeBytes();
                double mb = bytes / (1024.0 * 1024.0);
                TranscriptionModelStatusText = $"ダウンロード済み（ReazonSpeech 日本語高精度 + 話者識別 / 約 {mb:0} MB / Apache 2.0）";
            }
            else if (anyFiles)
            {
                TranscriptionModelStatusText = "一部または旧モデルが残っています（再ダウンロードまたは削除してください）";
            }
            else
            {
                TranscriptionModelStatusText = "未ダウンロード（ReazonSpeech + 話者識別 / 約 198 MB / Apache 2.0）";
            }
        }

        [RelayCommand]
        private async Task DownloadTranscriptionModelAsync()
        {
            if (_sherpaModelManager == null || IsTranscriptionModelDownloading || _sherpaModelManager.IsModelDownloaded) return;

            CancelTranscriptionModelDownload();
            _modelDownloadCts = new System.Threading.CancellationTokenSource();
            var ct = _modelDownloadCts.Token;

            IsTranscriptionModelDownloading = true;
            TranscriptionModelDownloadProgress = 0.0;
            TranscriptionModelStatusText = "ReazonSpeech 日本語モデル + 話者識別をダウンロード中... (0%)";

            try
            {
                var progress = new Progress<double>(p =>
                {
                    double pct = Math.Clamp(p * 100.0, 0.0, 100.0);
                    TranscriptionModelDownloadProgress = pct;
                    TranscriptionModelStatusText = $"ReazonSpeech 日本語モデル + 話者識別をダウンロード中... ({pct:0}%)";
                });

                await _sherpaModelManager.DownloadModelAsync(progress, ct);
                TranscriptionModelDownloadProgress = 100.0;
                _notificationService.ShowNotification("文字起こしモデルのダウンロードが完了しました", "\uE73E");
            }
            catch (OperationCanceledException)
            {
                _notificationService.ShowNotification("モデルのダウンロードをキャンセルしました", "\uE711");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainViewModel] Model download failed: {ex.Message}");
                _notificationService.ShowNotification("AIモデルのダウンロードに失敗しました。ネットワーク接続を確認して再度お試しください", "\uE7BA");
            }
            finally
            {
                IsTranscriptionModelDownloading = false;
                RefreshTranscriptionModelStatus();
            }
        }

        [RelayCommand]
        private void CancelTranscriptionModelDownload()
        {
            try
            {
                _modelDownloadCts?.Cancel();
                _modelDownloadCts?.Dispose();
            }
            catch { }
            _modelDownloadCts = null;
        }

        public void DeleteTranscriptionModel()
        {
            if (_sherpaModelManager == null || IsTranscriptionModelDownloading) return;
            if (_sherpaModelManager.DeleteModel())
            {
                _notificationService.ShowNotification("文字起こしモデルを削除しました", "\uE74D");
            }
            RefreshTranscriptionModelStatus();
        }

        [RelayCommand]
        private void ToggleAudioRewindPause()
        {
            if (!_settings.IsAudioRewindEnabled || _audioRewindService == null) return;

            if (_audioRewindService.IsRunning && !_audioRewindService.IsPaused)
            {
                _audioRewindService.Pause();
            }
            else if (_audioRewindService.IsRunning)
            {
                _audioRewindService.Resume();
            }
            else
            {
                _audioRewindService.Start(clearBuffer: false);
            }
            UpdateAudioRewindStatusCard();
        }

        [RelayCommand]
        private void OpenScreenRewindWindow()
        {
            if (Microsoft.UI.Xaml.Application.Current is App app)
            {
                app.OpenScreenRewindWindow();
            }
        }

        [RelayCommand]
        private void OpenAudioRewindWindow()
        {
            if (Microsoft.UI.Xaml.Application.Current is App app)
            {
                app.OpenAudioRewindWindow();
            }
        }

        /// <summary>
        /// 秒数を表示用文字列へ変換する（61秒以上は○分○秒表記）
        /// </summary>
        public static string FormatDuration(int seconds)
        {
            if (seconds <= 60) return $"{seconds}秒";
            int mins = seconds / 60;
            int secs = seconds % 60;
            return secs == 0 ? $"{mins}分" : $"{mins}分{secs}秒";
        }

        // --- ナビゲーションコマンド ---

        [RelayCommand]
        private void NavigateToHome() => SwitchTab(MainTab.Home);

        [RelayCommand]
        private void NavigateToFolder() => SwitchTab(MainTab.Folder);

        [RelayCommand]
        private void NavigateToAudio()
        {
            SwitchTab(MainTab.Audio);
            _isInitializing = true;
            try
            {
                LoadAudioRewindSettings();
            }
            finally
            {
                _isInitializing = false;
            }
        }

        [RelayCommand]
        private void NavigateToRewind()
        {
            SwitchTab(MainTab.Rewind);
            _isInitializing = true;
            try
            {
                LoadRewindSettings();
                LoadAudioRewindSettings();
                UpdateRewindUIConstraints();
            }
            finally
            {
                _isInitializing = false;
            }
        }

        [RelayCommand]
        private void NavigateToAction() => SwitchTab(MainTab.Action);

        [RelayCommand]
        private void NavigateToSettings() => SwitchTab(MainTab.Settings);

        // --- Action タブ設定・コマンド ---

        public ObservableCollection<ActionFieldMapping> ActionMappings { get; } = new();

        public string ActionMappingCountText => $"{ActionMappings.Count}/{SettingsManager.MaxActionMappingCount}";
        public bool CanAddActionMapping => ActionMappings.Count < SettingsManager.MaxActionMappingCount;
        public bool IsActionLimitReached => !CanAddActionMapping;

        [ObservableProperty]
        public partial bool IsActionAutoDetectEnabled { get; set; }

        [ObservableProperty]
        public partial bool IsActionOnlyOnBrowsers { get; set; } = true;

        [ObservableProperty]
        public partial bool ActionRestoreClipboardAfterFill { get; set; } = true;

        [ObservableProperty]
        public partial bool IsActionUrlWhitelistEnabled { get; set; }

        public ObservableCollection<string> ActionUrlWhitelist { get; } = new();

        [ObservableProperty]
        public partial string NewActionUrlPattern { get; set; } = string.Empty;

        partial void OnNewActionUrlPatternChanged(string value)
        {
            IsActionValidationErrorOpen = false;
        }

        public string RewindToggleShortcutText => _settings.RewindToggleShortcut.DisplayText;
        public string AudioRewindToggleShortcutText => _settings.AudioRewindToggleShortcut.DisplayText;
        public string CaiqelleBarToggleShortcutText => _settings.CaiqelleBarToggleShortcut.DisplayText;
        public string AutoCopyToggleShortcutText => _settings.AutoCopyToggleShortcut.DisplayText;

        partial void OnIsActionUrlWhitelistEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsActionUrlWhitelistEnabled = value;
            _settings.SaveSettings();
        }

        public void SyncAutoCopyFromSettings()
        {
            _dispatcherQueue?.TryEnqueue(() =>
            {
                _isInitializing = true;
                try
                {
                    IsAutoCopyToClipboard = _settings.IsAutoCopyToClipboard;
                IsAutoSaveAfterCopyEnabled = _settings.IsAutoSaveAfterCopyEnabled;
                RefreshAutoSaveFolderOptions();
                }
                finally
                {
                    _isInitializing = false;
                }
            });
        }

        private static bool TryValidateSitePattern(string pattern, string subjectLabel, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (pattern.Length > 2048 || System.Linq.Enumerable.Any(pattern, char.IsControl))
            {
                errorMessage = $"{subjectLabel}が長すぎるか、無効な制御文字が含まれています。";
                return false;
            }

            if (pattern.Contains("://", StringComparison.Ordinal))
            {
                if (!Uri.TryCreate(pattern, UriKind.Absolute, out var uri) ||
                    (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase)))
                {
                    errorMessage = $"{subjectLabel}は http://、https://、または file:// 形式で指定してください。";
                    return false;
                }
            }

            return true;
        }

        [RelayCommand]
        private void AddActionUrlWhitelist()
        {
            IsActionValidationErrorOpen = false;
            string pattern = NewActionUrlPattern?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(pattern)) return;

            if (!TryValidateSitePattern(pattern, "許可するURL", out string urlError))
            {
                ActionValidationErrorMessage = urlError;
                IsActionValidationErrorOpen = true;
                return;
            }

            foreach (var existing in ActionUrlWhitelist)
            {
                if (string.Equals(existing, pattern, StringComparison.OrdinalIgnoreCase))
                {
                    NewActionUrlPattern = string.Empty;
                    return;
                }
            }
            _settings.ActionUrlWhitelist.Add(pattern);
            _settings.SaveSettings();
            ActionUrlWhitelist.Add(pattern);
            NewActionUrlPattern = string.Empty;
        }

        [RelayCommand]
        private void RemoveActionUrlWhitelist(string? pattern)
        {
            if (string.IsNullOrEmpty(pattern)) return;
            _settings.ActionUrlWhitelist.Remove(pattern);
            _settings.SaveSettings();
            ActionUrlWhitelist.Remove(pattern);
        }

        public ShortcutBinding GetRewindToggleShortcut() => _settings.RewindToggleShortcut;
        public ShortcutBinding GetAutoCopyToggleShortcut() => _settings.AutoCopyToggleShortcut;

        public void SetRewindToggleShortcut(ShortcutBinding binding)
        {
            _settings.RewindToggleShortcut = binding.Clone();
            _hookService.RewindToggleShortcut = _settings.RewindToggleShortcut;
            _settings.SaveSettings();
            OnPropertyChanged(nameof(RewindToggleShortcutText));
            _settings.NotifyShortcutsChanged();
        }

        [RelayCommand]
        private void ResetRewindToggleShortcut()
        {
            SetRewindToggleShortcut(ShortcutBinding.CreateDefaultRewindToggle());
        }

        public ShortcutBinding GetAudioRewindToggleShortcut() => _settings.AudioRewindToggleShortcut.Clone();

        public void SetAudioRewindToggleShortcut(ShortcutBinding binding)
        {
            _settings.AudioRewindToggleShortcut = binding.Clone();
            _hookService.AudioRewindToggleShortcut = _settings.AudioRewindToggleShortcut;
            _settings.SaveSettings();
            OnPropertyChanged(nameof(AudioRewindToggleShortcutText));
            _settings.NotifyShortcutsChanged();
        }

        [RelayCommand]
        private void ResetAudioRewindToggleShortcut()
        {
            SetAudioRewindToggleShortcut(ShortcutBinding.CreateDefaultAudioRewindToggle());
        }

        public ShortcutBinding GetCaiqelleBarToggleShortcut() => _settings.CaiqelleBarToggleShortcut.Clone();

        public void SetCaiqelleBarToggleShortcut(ShortcutBinding binding)
        {
            _settings.CaiqelleBarToggleShortcut = binding.Clone();
            // Alt+PrtSc 一本化のため旧ショートカットフックは無効のまま維持
            _hookService.CaiqelleBarToggleShortcut = null;
            _settings.SaveSettings();
            OnPropertyChanged(nameof(CaiqelleBarToggleShortcutText));
        }

        [RelayCommand]
        private void ResetCaiqelleBarToggleShortcut()
        {
            SetCaiqelleBarToggleShortcut(ShortcutBinding.CreateDefaultCaiqelleBarToggle());
        }

        public void SetAutoCopyToggleShortcut(ShortcutBinding binding)
        {
            _settings.AutoCopyToggleShortcut = binding.Clone();
            _hookService.AutoCopyToggleShortcut = _settings.AutoCopyToggleShortcut;
            _settings.SaveSettings();
            OnPropertyChanged(nameof(AutoCopyToggleShortcutText));
            _settings.NotifyShortcutsChanged();
        }

        [RelayCommand]
        private void ResetAutoCopyToggleShortcut()
        {
            SetAutoCopyToggleShortcut(ShortcutBinding.CreateDefaultAutoCopyToggle());
        }

        [ObservableProperty]
        public partial string NewActionKeywords { get; set; } = string.Empty;

        partial void OnNewActionKeywordsChanged(string value)
        {
            IsActionValidationErrorOpen = false;
        }

        [ObservableProperty]
        public partial string NewActionValue { get; set; } = string.Empty;

        partial void OnNewActionValueChanged(string value)
        {
            IsActionValidationErrorOpen = false;
        }

        [ObservableProperty]
        public partial string NewActionSitePattern { get; set; } = string.Empty;

        partial void OnNewActionSitePatternChanged(string value)
        {
            IsActionValidationErrorOpen = false;
        }

        [ObservableProperty]
        public partial bool IsActionValidationErrorOpen { get; set; }

        [ObservableProperty]
        public partial string ActionValidationErrorMessage { get; set; } = string.Empty;

        partial void OnIsActionAutoDetectEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsActionAutoDetectEnabled = value;
            _settings.SaveSettings();
            if (value)
            {
                _actionService?.ClearCompletedHistory();
                _actionService?.StartMonitoring();
            }
        }

        partial void OnIsActionOnlyOnBrowsersChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsActionOnlyOnBrowsers = value;
            _settings.SaveSettings();
        }

        partial void OnActionRestoreClipboardAfterFillChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.ActionRestoreClipboardAfterFill = value;
            _settings.SaveSettings();
        }

        // --- Action サブタブ・新機能設定 ---

        [ObservableProperty]
        public partial int SelectedActionSubTabIndex { get; set; }

        public bool IsActionFormSubTabVisible => SelectedActionSubTabIndex == 0;
        public bool IsActionPromptSubTabVisible => SelectedActionSubTabIndex == 1;
        public bool IsActionErrorSubTabVisible => SelectedActionSubTabIndex == 2;

        partial void OnSelectedActionSubTabIndexChanged(int value)
        {
            OnPropertyChanged(nameof(IsActionFormSubTabVisible));
            OnPropertyChanged(nameof(IsActionPromptSubTabVisible));
            OnPropertyChanged(nameof(IsActionErrorSubTabVisible));
        }

        [ObservableProperty]
        public partial bool IsActionUiaHybridEnabled { get; set; } = true;

        partial void OnIsActionUiaHybridEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsActionUiaHybridEnabled = value;
            _settings.SaveSettings();
            _actionService?.ClearCompletedHistory();
        }

        [ObservableProperty]
        public partial bool IsActionPromptExpandEnabled { get; set; } = true;

        partial void OnIsActionPromptExpandEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsActionPromptExpandEnabled = value;
            _settings.SaveSettings();
            _actionService?.ClearCompletedHistory();
        }

        [ObservableProperty]
        public partial bool IsActionErrorAssistEnabled { get; set; } = true;

        partial void OnIsActionErrorAssistEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsActionErrorAssistEnabled = value;
            _settings.SaveSettings();
            _actionService?.ClearCompletedHistory();
        }

        public ObservableCollection<string> ActionErrorSearchEngineOptions { get; } = new()
        {
            "Google",
            "Bing",
            "DuckDuckGo"
        };

        [ObservableProperty]
        public partial int SelectedActionErrorSearchEngineIndex { get; set; }

        partial void OnSelectedActionErrorSearchEngineIndexChanged(int value)
        {
            if (_isInitializing) return;
            if (value >= 0 && value <= 2)
            {
                _settings.ActionErrorSearchEngine = (ActionErrorSearchEngine)value;
                _settings.SaveSettings();
            }
        }

        public ObservableCollection<ActionPromptSnippet> ActionPromptSnippets { get; } = new();

        public string ActionPromptCountText => $"{ActionPromptSnippets.Count}/{SettingsManager.MaxActionPromptCount}";
        public bool CanAddActionPromptSnippet => ActionPromptSnippets.Count < SettingsManager.MaxActionPromptCount;
        public bool IsActionPromptLimitReached => !CanAddActionPromptSnippet;

        [ObservableProperty]
        public partial string NewPromptTrigger { get; set; } = string.Empty;

        partial void OnNewPromptTriggerChanged(string value) => IsActionPromptValidationErrorOpen = false;

        [ObservableProperty]
        public partial string NewPromptTitle { get; set; } = string.Empty;

        partial void OnNewPromptTitleChanged(string value) => IsActionPromptValidationErrorOpen = false;

        [ObservableProperty]
        public partial string NewPromptBody { get; set; } = string.Empty;

        partial void OnNewPromptBodyChanged(string value) => IsActionPromptValidationErrorOpen = false;

        [ObservableProperty]
        public partial string NewPromptSitePattern { get; set; } = string.Empty;

        partial void OnNewPromptSitePatternChanged(string value) => IsActionPromptValidationErrorOpen = false;

        [ObservableProperty]
        public partial bool IsActionPromptValidationErrorOpen { get; set; }

        [ObservableProperty]
        public partial string ActionPromptValidationErrorMessage { get; set; } = string.Empty;

        [RelayCommand]
        private void AddActionPromptSnippet()
        {
            IsActionPromptValidationErrorOpen = false;
            if (!_settings.TryAddActionPromptSnippet(NewPromptTrigger, NewPromptTitle, NewPromptBody, NewPromptSitePattern, out string err))
            {
                ActionPromptValidationErrorMessage = err;
                IsActionPromptValidationErrorOpen = true;
                return;
            }

            ReloadActionPromptSnippets();
            NewPromptTrigger = string.Empty;
            NewPromptTitle = string.Empty;
            NewPromptBody = string.Empty;
            NewPromptSitePattern = string.Empty;
            _actionService?.ClearCompletedHistory();
        }

        [RelayCommand]
        private void DeleteActionPromptSnippet(ActionPromptSnippet? snippet)
        {
            if (snippet == null) return;
            if (_settings.RemoveActionPromptSnippet(snippet.Id))
            {
                ReloadActionPromptSnippets();
                _actionService?.ClearCompletedHistory();
            }
        }

        public bool TryUpdateActionPromptSnippetDirect(
            ActionPromptSnippet target,
            string triggerInput,
            string titleInput,
            string bodyInput,
            string sitePatternInput,
            out string errorMessage)
        {
            if (target == null)
            {
                errorMessage = "編集対象のプロンプトが見つかりません。";
                return false;
            }

            bool ok = _settings.TryUpdateActionPromptSnippet(target.Id, triggerInput, titleInput, bodyInput, sitePatternInput, out errorMessage);
            if (ok)
            {
                ReloadActionPromptSnippets();
                _actionService?.ClearCompletedHistory();
            }
            return ok;
        }

        private void ReloadActionPromptSnippets()
        {
            ActionPromptSnippets.Clear();
            foreach (var s in _settings.GetActionPromptSnippetsSnapshot())
            {
                ActionPromptSnippets.Add(s);
            }
        }

        [RelayCommand]
        private void AddActionMapping()
        {
            IsActionValidationErrorOpen = false;
            if (!CanAddActionMapping)
            {
                ActionValidationErrorMessage = $"登録上限（{SettingsManager.MaxActionMappingCount}件）に達しています。";
                IsActionValidationErrorOpen = true;
                return;
            }

            string keywords = NewActionKeywords?.Trim() ?? string.Empty;
            string value = NewActionValue?.Trim() ?? string.Empty;
            string sitePattern = NewActionSitePattern?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(keywords) || string.IsNullOrEmpty(value))
            {
                ActionValidationErrorMessage = "ラベルキーワードと入力値を両方入力してください。";
                IsActionValidationErrorOpen = true;
                return;
            }
            if (keywords.Length > SettingsManager.MaxActionKeywordsLength)
            {
                ActionValidationErrorMessage = $"ラベルキーワードは{SettingsManager.MaxActionKeywordsLength}文字以内で入力してください。";
                IsActionValidationErrorOpen = true;
                return;
            }
            if (value.Length > SettingsManager.MaxActionValueLength)
            {
                ActionValidationErrorMessage = $"入力値は{SettingsManager.MaxActionValueLength}文字以内で入力してください。";
                IsActionValidationErrorOpen = true;
                return;
            }
            if (!string.IsNullOrEmpty(sitePattern) && !TryValidateSitePattern(sitePattern, "対象サイトパターン", out string siteError))
            {
                ActionValidationErrorMessage = siteError;
                IsActionValidationErrorOpen = true;
                return;
            }

            if (ActionService.ParseNormalizedActionKeywords(keywords).Count == 0)
            {
                ActionValidationErrorMessage = "有効なラベルキーワードを入力してください。";
                IsActionValidationErrorOpen = true;
                return;
            }

            // 同一対象サイト内でのキーワード単位の重複をチェック（対象サイトが異なれば同一ラベルでも登録可能）
            if (ActionService.TryFindDuplicateActionKeyword(ActionMappings, null, keywords, sitePattern, out string dupKeyword))
            {
                ActionValidationErrorMessage = $"同じ対象サイトにラベルキーワード「{dupKeyword}」がすでに登録されています。";
                IsActionValidationErrorOpen = true;
                return;
            }

            var mapping = new ActionFieldMapping
            {
                Keywords = keywords,
                PlainValue = value,
                SitePattern = sitePattern
            };

            _settings.ActionMappings.Add(mapping);
            _settings.SaveSettings();
            ActionMappings.Add(mapping);

            NewActionKeywords = string.Empty;
            NewActionValue = string.Empty;
            NewActionSitePattern = string.Empty;
            _actionService?.ClearCompletedHistory();
        }

        [RelayCommand]
        private void DeleteActionMapping(ActionFieldMapping? mapping)
        {
            if (mapping == null) return;
            _settings.ActionMappings.Remove(mapping);
            _settings.SaveSettings();
            ActionMappings.Remove(mapping);
        }

        public bool TryUpdateActionMappingDirect(ActionFieldMapping target, string keywordsInput, string valueInput, string sitePatternInput, out string errorMessage)
        {
            errorMessage = string.Empty;
            string keywords = keywordsInput?.Trim() ?? string.Empty;
            string value = valueInput?.Trim() ?? string.Empty;
            string sitePattern = sitePatternInput?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(keywords) || string.IsNullOrEmpty(value))
            {
                errorMessage = "ラベルキーワードと入力値を両方入力してください。";
                return false;
            }
            if (keywords.Length > SettingsManager.MaxActionKeywordsLength)
            {
                errorMessage = $"ラベルキーワードは{SettingsManager.MaxActionKeywordsLength}文字以内で入力してください。";
                return false;
            }
            if (value.Length > SettingsManager.MaxActionValueLength)
            {
                errorMessage = $"入力値は{SettingsManager.MaxActionValueLength}文字以内で入力してください。";
                return false;
            }
            if (!string.IsNullOrEmpty(sitePattern) && !TryValidateSitePattern(sitePattern, "対象サイトパターン", out errorMessage))
            {
                return false;
            }

            if (ActionService.ParseNormalizedActionKeywords(keywords).Count == 0)
            {
                errorMessage = "有効なラベルキーワードを入力してください。";
                return false;
            }

            if (ActionService.TryFindDuplicateActionKeyword(ActionMappings, target, keywords, sitePattern, out string dupKeyword))
            {
                errorMessage = $"同じ対象サイトにラベルキーワード「{dupKeyword}」がすでに登録されています。";
                return false;
            }

            target.Keywords = keywords;
            target.PlainValue = value;
            target.SitePattern = sitePattern;
            int idx = ActionMappings.IndexOf(target);
            if (idx >= 0)
            {
                ActionMappings[idx] = target;
            }
            _settings.SaveSettings();
            _actionService?.ClearCompletedHistory();
            return true;
        }

        public bool TryUpdateFolderMappingDirect(FolderMapping target, string folderInput, string keyInput, out string errorMessage)
        {
            return SelectedFolderSubTabIndex == 1
                ? _settings.TryUpdateAudioFolderMapping(target, folderInput, keyInput, out errorMessage)
                : _settings.TryUpdateFolderMapping(target, folderInput, keyInput, out errorMessage);
        }

        [RelayCommand]
        private void ResetActionCompletedHistory()
        {
            _actionService?.ClearCompletedHistory();
            _notificationService.ShowNotification("入力済み履歴をリセットしました", "\uE72C");
        }

        private void SwitchTab(MainTab tab)
        {
            CurrentTab = tab;
            TabChanged?.Invoke(this, EventArgs.Empty);
        }

        // --- キャプチャコマンド ---

        [RelayCommand]
        private Task CaptureRegionAsync() => ExecuteCaptureAsync(CapturedKey.C);

        [RelayCommand]
        private Task CaptureWindowAsync() => ExecuteCaptureAsync(CapturedKey.W);

        [RelayCommand]
        private Task CaptureFullscreenAsync() => ExecuteCaptureAsync(CapturedKey.F);

        [RelayCommand]
        private Task CapturePinAsync() => ExecuteCaptureAsync(CapturedKey.P);

        [RelayCommand]
        private Task CaptureLivePinAsync() => ExecuteCaptureAsync(CapturedKey.L);

        [RelayCommand]
        private Task CaptureOcrAsync() => ExecuteCaptureAsync(CapturedKey.E);

        [RelayCommand]
        private void OpenTranslation()
        {
            _notificationService.ShowNotification("翻訳機能は現在準備中です", "\uE8C1");
        }

        [RelayCommand]
        private void OpenScreenRecording()
        {
            _notificationService.ShowNotification("画面録画機能は現在準備中です", "\uE714");
        }

        [RelayCommand]
        private void OpenStickyText()
        {
            RequestHideWindow?.Invoke();
            _stickyTextService.OpenStickyText();
        }

        [RelayCommand]
        private void OpenStickyTextList()
        {
            RequestHideWindow?.Invoke();
            _stickyTextService.OpenStickyTextList();
        }

        private async Task ExecuteCaptureAsync(CapturedKey key)
        {
            RequestHideWindow?.Invoke();
            var captureManager = GetCaptureManager?.Invoke();
            if (captureManager != null)
            {
                captureManager.ClearPrefrozenSnapshot();
                await captureManager.StartCaptureAsync(key);
            }
        }

        // --- フォルダマッピングコマンド ---

        [RelayCommand]
        private void AddMapping()
        {
            IsValidationErrorOpen = false;

            bool ok = SelectedFolderSubTabIndex == 1
                ? _settings.TryAddAudioFolderMapping(FolderNameInput, KeyInput, createDirectory: false, out string errorMessage)
                : _settings.TryAddFolderMapping(FolderNameInput, KeyInput, createDirectory: false, out errorMessage);
            if (!ok)
            {
                ShowValidationError(errorMessage);
                return;
            }

            FolderNameInput = string.Empty;
            KeyInput = string.Empty;
        }

        private void ShowValidationError(string message)
        {
            ValidationErrorMessage = message;
            IsValidationErrorOpen = true;
        }

        [RelayCommand]
        private void RemoveMapping(FolderMapping? mapping)
        {
            if (mapping == null) return;
            if (SelectedFolderSubTabIndex == 1)
            {
                _settings.RemoveAudioFolderMapping(mapping);
            }
            else
            {
                _settings.RemoveFolderMapping(mapping);
            }
        }

        // --- アップデート確認・What's New ---

        [RelayCommand]
        private async Task CheckUpdateAsync()
        {
            IsUpdateStatusVisible = true;
            UpdateStatusText = "更新を確認中...";

            if (_updateService != null)
            {
                try
                {
                    var (hasUpdate, message) = await _updateService.CheckAndDownloadManualAsync(progress =>
                    {
                        _dispatcherQueue?.TryEnqueue(() => UpdateStatusText = progress);
                    });

                    UpdateStatusText = message;
                    if (hasUpdate)
                    {
                        IsRestartToUpdateVisible = true;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[MainViewModel] CheckUpdateAsync error: {ex.Message}");
                    UpdateStatusText = "更新の確認中にエラーが発生しました。";
                }
                return;
            }

            UpdateStatusText = "最新バージョンです (開発環境)";
        }

        [RelayCommand]
        private void RestartToUpdate()
        {
            (Microsoft.UI.Xaml.Application.Current as App)?.CleanupBeforeExit();
            if (_updateService?.HasPendingUpdate == true)
            {
                _updateService.ApplyUpdateAndRestart();
            }
            else
            {
                _updateService?.RestartApplication();
            }
        }

        [RelayCommand]
        private async Task OpenReleaseNotesAsync()
        {
            string targetUrl = "https://github.com/WaterfallG1024/Caiqelle/releases";
            if (_latestRelease == null)
            {
                try
                {
                    var releaseService = new GitHubReleaseService();
                    _latestRelease = await releaseService.GetLatestReleaseAsync();
                }
                catch { }
            }

            if (_latestRelease != null &&
                Uri.TryCreate(_latestRelease.HtmlUrl, UriKind.Absolute, out var releaseUri) &&
                releaseUri.Scheme == Uri.UriSchemeHttps &&
                string.Equals(releaseUri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            {
                targetUrl = _latestRelease.HtmlUrl;
            }

            if (Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri))
            {
                try
                {
                    await Launcher.LaunchUriAsync(uri);
                }
                catch { }
            }
        }

        [RelayCommand]
        private async Task OpenWhatsNewDetailAsync() => await OpenReleaseNotesAsync();

        [RelayCommand]
        private void DismissWhatsNew()
        {
            IsWhatsNewVisible = false;
            if (_latestRelease != null && !string.IsNullOrEmpty(_latestRelease.TagName))
            {
                _settings.LastDismissedReleaseTag = _latestRelease.TagName;
                _settings.SaveSettings();
            }
        }

        private string GetCurrentVersionString()
        {
            try
            {
                var mgr = new Velopack.UpdateManager(new Velopack.Sources.GithubSource("https://github.com/WaterfallG1024/Caiqelle", null, false));
                if (mgr.IsInstalled && mgr.CurrentVersion != null)
                {
                    return mgr.CurrentVersion.ToString();
                }
            }
            catch { }

            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            return version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : "0.1.0";
        }

        private async Task CheckAndShowWhatsNewBannerAsync()
        {
            try
            {
                // リリースノートは通知バナーではなく設定タブの「リリースノートを見る」ボタンから参照するため、ここではURL情報のみ事前取得
                var releaseService = new GitHubReleaseService();
                _latestRelease = await releaseService.GetLatestReleaseAsync();
            }
            catch { }
        }

        // --- 設定変更フック（ObservableProperty の partial メソッド） ---

        partial void OnIsRewindEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsRewindEnabled = value;
            _settings.SaveSettings();
            _hookService.IsRewindEnabled = value;

            if (value)
            {
                _rewindService.Start();
            }
            else
            {
                _rewindService.Stop();
            }
            _settings.NotifyRewindSettingsChanged();
            UpdateRewindStatusCard();
        }

        partial void OnIsRewindTileCompressionEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsRewindTileCompressionEnabled = value;
            _settings.SaveSettings();
            if (_settings.IsRewindEnabled)
            {
                _rewindService.Restart(clearBuffer: false);
            }
        }

        partial void OnSelectedRewindDurationChanged(string value)
        {
            if (_isInitializing || _isUpdatingConstraints || string.IsNullOrEmpty(value)) return;
            if (int.TryParse(value, out int dur))
            {
                _settings.RewindDurationSeconds = dur;
            }
            ApplyRewindSelectionChange();
        }

        partial void OnSelectedRewindQualityChanged(string value)
        {
            if (_isInitializing || _isUpdatingConstraints || string.IsNullOrEmpty(value)) return;
            _settings.RewindQuality = value;
            ApplyRewindSelectionChange();
        }

        partial void OnSelectedRewindIntervalChanged(string value)
        {
            if (_isInitializing || _isUpdatingConstraints || string.IsNullOrEmpty(value)) return;
            if (int.TryParse(value, out int interval))
            {
                _settings.RewindCaptureIntervalSeconds = Math.Clamp(interval, 1, 5);
            }
            ApplyRewindSelectionChange();
        }

        private void ApplyRewindSelectionChange()
        {
            UpdateRewindUIConstraints();
            _settings.SaveSettings();
            if (_settings.IsRewindEnabled)
            {
                _rewindService.Restart(clearBuffer: false);
            }
            _settings.NotifyRewindSettingsChanged();
            UpdateRewindStatusCard();
        }

        partial void OnSelectedImageFormatChanged(string value)
        {
            if (_isInitializing || string.IsNullOrEmpty(value)) return;
            _settings.ImageFormat = value;
            _settings.SaveSettings();
        }

        partial void OnSelectedJpegQualityChanged(string value)
        {
            if (_isInitializing || string.IsNullOrEmpty(value)) return;
            if (int.TryParse(value, out int quality))
            {
                _settings.JpegQuality = quality;
                _settings.SaveSettings();
            }
        }

        partial void OnIsHijackPrintScreenChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsHijackPrintScreen = value;
            _settings.SaveSettings();
            _hookService.IsHijackPrintScreen = value;
        }

        partial void OnIsHijackWinShiftSChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsHijackWinShiftS = value;
            _settings.SaveSettings();
            _hookService.IsHijackWinShiftS = value;
        }

        partial void OnIsRunAtStartupChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsRunAtStartup = value;
            _settings.SaveSettings();
            _startupService.SetRunAtStartup(value);
        }

        partial void OnIsAutoCopyToClipboardChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsAutoCopyToClipboard = value;
            _settings.SaveSettings();
            _settings.NotifyAutoCopyChanged();
        }

        partial void OnIsAutoSaveAfterCopyEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsAutoSaveAfterCopyEnabled = value;
            _settings.SaveSettings();
        }

        partial void OnIsIgnoreOutsideSelectionClickChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsIgnoreOutsideSelectionClick = value;
            _settings.SaveSettings();
        }

        partial void OnIsStickyTextStealthModeChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsStickyTextStealthMode = value;
            _settings.SaveSettings();
            _stickyTextService.SetAllStealthMode(value);
        }

        partial void OnIsStickyTextSaveEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsStickyTextSaveEnabled = value;
            _settings.SaveSettings();
            _stickyTextService.SetSaveEnabled(value);
        }

        partial void OnIsStickyTextRestoreOnOpenChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsStickyTextRestoreOnOpen = value;
            _settings.SaveSettings();
        }

        partial void OnIsAutoUpdateEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsAutoUpdateEnabled = value;
            _settings.SaveSettings();
            if (value)
            {
                _updateService?.StartAutoUpdateLoop();
            }
            else
            {
                _updateService?.StopAutoUpdateLoop();
            }
        }

        partial void OnIsUpdateNotificationEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _settings.IsUpdateNotificationEnabled = value;
            _settings.SaveSettings();
        }

        partial void OnSelectedAccentThemeChanged(AccentTheme value)
        {
            OnPropertyChanged(nameof(SelectedAccentThemeIndex));
            if (_isInitializing) return;
            _settings.AccentTheme = value;
            _settings.SaveSettings();
            _themeService.ApplyTheme(value, SelectedAppTheme);
        }

        partial void OnSelectedAppThemeChanged(AppThemeMode value)
        {
            OnPropertyChanged(nameof(SelectedAppThemeIndex));
            if (_isInitializing) return;
            _settings.AppThemeMode = value;
            _settings.SaveSettings();
            _themeService.ApplyAppTheme(value);
        }

        partial void OnSelectedUiDesignStyleChanged(UiDesignStyle value)
        {
            OnPropertyChanged(nameof(SelectedUiDesignStyleIndex));
            if (_isInitializing) return;
            _settings.UiDesignStyle = value;
            _settings.SaveSettings();

            // ComboBox のドロップダウン閉鎖とバインディング確定が完了した直後のフレームで適用する
            if (_dispatcherQueue != null)
            {
                _dispatcherQueue.TryEnqueue(() => _themeService.ApplyUiDesignStyle(value));
            }
            else
            {
                _themeService.ApplyUiDesignStyle(value);
            }
        }

        partial void OnSelectedQuickAccessPositionChanged(QuickAccessWindowPosition value)
        {
            OnPropertyChanged(nameof(SelectedQuickAccessPositionIndex));
            if (_isInitializing) return;
            _settings.QuickAccessPosition = value;
            _settings.SaveSettings();
            if (Microsoft.UI.Xaml.Application.Current is App app)
            {
                app.RepositionMainWindow();
            }
        }

        // --- リワインド設定とハードウェア制約 ---

        private void LoadRewindSettings()
        {
            IsRewindEnabled = _settings.IsRewindEnabled;
            // メモリ制限チェック前に現在の値を反映しておく
            IsRewindTileCompressionEnabled = _settings.IsRewindTileCompressionEnabled;
            SelectedRewindInterval = _settings.RewindCaptureIntervalSeconds.ToString();
            SelectedRewindDuration = _settings.RewindDurationSeconds.ToString();
            SelectedRewindQuality = string.IsNullOrEmpty(_settings.RewindQuality) ? "FulHD" : _settings.RewindQuality;
        }

        /// <summary>
        /// 記録間隔（1〜5秒）に応じて実効的な最大保持秒数を算出する（最大20分）
        /// </summary>
        public static int CalculateScaledMaxDuration(int baseFrameLimit, int intervalSeconds)
        {
            int safeInterval = Math.Clamp(intervalSeconds, 1, 5);
            return Math.Min(1200, Math.Max(1, baseFrameLimit) * safeInterval);
        }

        private void UpdateRewindUIConstraints()
        {
            if (_isUpdatingConstraints) return;
            _isUpdatingConstraints = true;

            try
            {
                var memStatus = new MEMORYSTATUSEX();
                if (!GlobalMemoryStatusEx(memStatus)) return;

                double totalMemoryGB = memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);

                // メモリ帯ごとの許可画質と最大秒数マップ
                Dictionary<string, int> qualityMaxDurations;

                if (totalMemoryGB < 7.0)
                {
                    qualityMaxDurations = new Dictionary<string, int>
                    {
                        { "720p", 10 }
                    };
                    RewindMemoryInfoTitle = "メモリ8GB未満制限";
                    RewindMemoryInfoMessage = "メモリが8GB未満のため、720p・最大10秒に制限されています。";
                    RewindMemoryInfoSeverity = InfoBarSeverity.Warning;
                }
                else if (totalMemoryGB < 14.0)
                {
                    qualityMaxDurations = new Dictionary<string, int>
                    {
                        { "720p", 90 },
                        { "FulHD", 60 }
                    };
                    RewindMemoryInfoTitle = "メモリ16GB未満制限";
                    RewindMemoryInfoMessage = "メモリが16GB未満のため、720pは最大1分30秒、FullHDは最大60秒に制限されています。";
                    RewindMemoryInfoSeverity = InfoBarSeverity.Warning;
                }
                else if (totalMemoryGB < 28.0)
                {
                    qualityMaxDurations = new Dictionary<string, int>
                    {
                        { "720p", 300 },
                        { "FulHD", 180 }
                    };
                    RewindMemoryInfoTitle = "メモリ32GB未満制限";
                    RewindMemoryInfoMessage = "メモリが32GB未満のため、720pは最大5分、FullHDは最大3分に制限されています。";
                    RewindMemoryInfoSeverity = InfoBarSeverity.Informational;
                }
                else if (totalMemoryGB < 56.0)
                {
                    qualityMaxDurations = new Dictionary<string, int>
                    {
                        { "720p", 1200 },
                        { "FulHD", 1200 },
                        { "2K", 300 },
                        { "4K", 180 }
                    };
                    RewindMemoryInfoTitle = "メモリ64GB未満構成";
                    RewindMemoryInfoMessage = "720p/FullHDは最大20分、2Kは最大5分、4Kは最大3分まで設定可能です。";
                    RewindMemoryInfoSeverity = InfoBarSeverity.Informational;
                }
                else
                {
                    qualityMaxDurations = new Dictionary<string, int>
                    {
                        { "720p", 1200 },
                        { "FulHD", 1200 },
                        { "2K", 1200 },
                        { "4K", 300 }
                    };
                    RewindMemoryInfoTitle = "フルパフォーマンス構成";
                    RewindMemoryInfoMessage = "720p〜2Kは最大20分、4Kは最大5分まで設定可能です。";
                    RewindMemoryInfoSeverity = InfoBarSeverity.Success;
                }

                CanEnableRewind = true;

                int screenHeight = _screenshotService.GetVirtualScreenBounds().Height;
                foreach (var option in RewindQualityOptions)
                {
                    int requiredHeight = option.Value switch
                    {
                        "720p" => 720,
                        "FulHD" => 1080,
                        "2K" => 1440,
                        "4K" => 2160,
                        _ => 0
                    };

                    bool isResolutionAllowed = screenHeight >= requiredHeight;
                    bool isMemoryAllowed = qualityMaxDurations.ContainsKey(option.Value);
                    option.IsEnabled = isResolutionAllowed && isMemoryAllowed;

                    if (SelectedRewindQuality == option.Value && !option.IsEnabled)
                    {
                        string fallback = (screenHeight >= 1080 && qualityMaxDurations.ContainsKey("FulHD"))
                            ? "FulHD"
                            : "720p";
                        SelectedRewindQuality = fallback;
                        _settings.RewindQuality = fallback;
                    }
                }

                string currentQuality = string.IsNullOrEmpty(SelectedRewindQuality) ? "FulHD" : SelectedRewindQuality;
                int baseMaxDuration = qualityMaxDurations.TryGetValue(currentQuality, out int maxForQuality)
                    ? maxForQuality
                    : 10;
                int intervalSec = _settings.RewindCaptureIntervalSeconds;
                int currentMaxDuration = CalculateScaledMaxDuration(baseMaxDuration, intervalSec);
                if (intervalSec > 1)
                {
                    RewindMemoryInfoMessage = $"{RewindMemoryInfoMessage}（現在 {intervalSec}秒間隔: 上限 {FormatDuration(currentMaxDuration)}・保持フレーム約 1/{intervalSec}）";
                }

                foreach (var option in RewindDurationOptions)
                {
                    if (int.TryParse(option.Value, out int dur))
                    {
                        option.IsEnabled = dur <= currentMaxDuration;
                        if (SelectedRewindDuration == option.Value && !option.IsEnabled)
                        {
                            SelectedRewindDuration = currentMaxDuration.ToString();
                            _settings.RewindDurationSeconds = currentMaxDuration;
                        }
                    }
                }
            }
            finally
            {
                _isUpdatingConstraints = false;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;

            public MEMORYSTATUSEX()
            {
                dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        public void Dispose()
        {
            _rewindService.StateChanged -= RewindService_StateChanged;
            if (_audioRewindService != null)
            {
                _audioRewindService.StateChanged -= AudioRewindService_StateChanged;
            }
            _settings.MappingsChanged -= Settings_MappingsChanged;
            _settings.AudioMappingsChanged -= Settings_AudioMappingsChanged;
            _settings.AutoCopyChanged -= Settings_AutoCopyChanged;
            _settings.AudioRewindSourceChanged -= Settings_AudioRewindSourceChanged;
            _settings.TranscriptionActiveStateChanged -= OnTranscriptionActiveStateChanged;
            _settings.AudioSettingsChanged -= OnExternalAudioSettingsChanged;
            _settings.CaiqelleBarSettingsChanged -= OnExternalAudioSettingsChanged;
            try { _modelDownloadCts?.Cancel(); _modelDownloadCts?.Dispose(); } catch { }
            _modelDownloadCts = null;
            if (_updateService != null)
            {
                _updateService.UpdateDownloaded -= UpdateService_UpdateDownloaded;
            }
        }
    }
}
