using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace Caiqelle.Services
{
    public enum AccentTheme
    {
        /// <summary>視認性改善のため候補から削除済み（既存設定互換のため数値のみ維持）</summary>
        Emerald = 0,
        Cyan = 1,
        Purple = 2,
        Orange = 3,
        Pink = 4,
        Red = 5,
        /// <summary>視認性改善のため候補から削除済み（既存設定互換のため数値のみ維持）</summary>
        Gold = 6,
        /// <summary>視認性改善のため候補から削除済み（既存設定互換のため数値のみ維持）</summary>
        Lime = 7,
        Blue = 8,
        /// <summary>視認性改善のため候補から削除済み（既存設定互換のため数値のみ維持）</summary>
        White = 9,
        System = 10,
        Indigo = 11,
        Teal = 12,
        Sakura = 13,
        Coral = 14,
        Slate = 15
    }

    public enum AppThemeMode
    {
        System = 0,
        Light = 1,
        Dark = 2
    }

    /// <summary>
    /// アプリ全体の UI デザインスタイル（デフォルト / フロスト）
    /// </summary>
    public enum UiDesignStyle
    {
        Default = 0,
        Frost = 1
    }

    public record AccentThemeInfo(AccentTheme Theme, string DisplayName, string Hex, Color Color);

    public class ThemeService
    {
        private readonly List<(Window Window, FrameworkElement Root)> _trackedWindows = new();
        private readonly object _windowsLock = new();
        private readonly UISettings _uiSettings = new();

        public static Color GetSystemAccentColor()
        {
            try
            {
                return new UISettings().GetColorValue(UIColorType.Accent);
            }
            catch
            {
                return Color.FromArgb(255, 0, 120, 212);
            }
        }

        public static IReadOnlyList<AccentThemeInfo> AvailableThemes { get; } = new List<AccentThemeInfo>
        {
            // システム既定
            new(AccentTheme.System,  "システム既定",       "",        GetSystemAccentColor()),
            // 赤・ピンク系
            new(AccentTheme.Red,     "クリムゾンレッド",   "#E11D48", Color.FromArgb(255, 225, 29, 72)),
            new(AccentTheme.Coral,   "コーラル",           "#F46B5E", Color.FromArgb(255, 244, 107, 94)),
            new(AccentTheme.Pink,    "ホットピンク",       "#FF1493", Color.FromArgb(255, 255, 20, 147)),
            new(AccentTheme.Sakura,  "サクラ",             "#F472B6", Color.FromArgb(255, 244, 114, 182)),
            // 橙系
            new(AccentTheme.Orange,  "サンセットオレンジ", "#FF8C00", Color.FromArgb(255, 255, 140, 0)),
            // 青緑系
            new(AccentTheme.Teal,    "ティール",           "#0D9488", Color.FromArgb(255, 13, 148, 136)),
            // 青・紫系
            new(AccentTheme.Cyan,    "シアンブルー",       "#00BFFF", Color.FromArgb(255, 0, 191, 255)),
            new(AccentTheme.Blue,    "ディープアズール",   "#3B82F6", Color.FromArgb(255, 59, 130, 246)),
            new(AccentTheme.Indigo,  "インディゴ",         "#6366F1", Color.FromArgb(255, 99, 102, 241)),
            new(AccentTheme.Purple,  "バイオレットパープル", "#A855F7", Color.FromArgb(255, 168, 85, 247)),
            // モノトーン系
            new(AccentTheme.Slate,   "スレート",           "#64748B", Color.FromArgb(255, 100, 116, 139))
        };

        /// <summary>
        /// 廃止済みまたは未定義のテーマ値を既定のクリムゾンレッドへ正規化する
        /// </summary>
        public static AccentTheme NormalizeTheme(AccentTheme theme) => theme switch
        {
            AccentTheme.Emerald or AccentTheme.Gold or AccentTheme.Lime or AccentTheme.White => AccentTheme.Red,
            _ when Enum.IsDefined(typeof(AccentTheme), theme) => theme,
            _ => AccentTheme.Red
        };

        public static Color GetAccentColor(AccentTheme theme) => NormalizeTheme(theme) switch
        {
            AccentTheme.System => GetSystemAccentColor(),
            AccentTheme.Cyan   => Color.FromArgb(255, 0, 191, 255),
            AccentTheme.Purple => Color.FromArgb(255, 168, 85, 247),
            AccentTheme.Orange => Color.FromArgb(255, 255, 140, 0),
            AccentTheme.Pink   => Color.FromArgb(255, 255, 20, 147),
            AccentTheme.Red    => Color.FromArgb(255, 225, 29, 72),
            AccentTheme.Blue   => Color.FromArgb(255, 59, 130, 246),
            AccentTheme.Indigo => Color.FromArgb(255, 99, 102, 241),
            AccentTheme.Teal   => Color.FromArgb(255, 13, 148, 136),
            AccentTheme.Sakura => Color.FromArgb(255, 244, 114, 182),
            AccentTheme.Coral  => Color.FromArgb(255, 244, 107, 94),
            AccentTheme.Slate  => Color.FromArgb(255, 100, 116, 139),
            _                  => Color.FromArgb(255, 225, 29, 72)
        };

        public event Action<AccentTheme>? ThemeChanged;
        public event Action<ElementTheme>? AppThemeChanged;
        public event Action<UiDesignStyle>? UiDesignStyleChanged;

        public AccentTheme CurrentTheme { get; private set; } = AccentTheme.Red;
        public AppThemeMode CurrentAppTheme { get; private set; } = AppThemeMode.System;
        public UiDesignStyle CurrentUiDesignStyle { get; private set; } = UiDesignStyle.Default;
        public bool IsFrostActive => CurrentUiDesignStyle == UiDesignStyle.Frost;

        public ElementTheme EffectiveElementTheme => CurrentAppTheme switch
        {
            AppThemeMode.Light => ElementTheme.Light,
            AppThemeMode.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        public bool IsDarkActive
        {
            get
            {
                if (CurrentAppTheme == AppThemeMode.Dark) return true;
                if (CurrentAppTheme == AppThemeMode.Light) return false;
                try
                {
                    var bg = _uiSettings.GetColorValue(UIColorType.Background);
                    return (0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B) < 128.0;
                }
                catch
                {
                    return true;
                }
            }
        }

        private Microsoft.UI.Dispatching.DispatcherQueue? _uiDispatcher;

        public ThemeService()
        {
            _uiSettings.ColorValuesChanged += (s, e) =>
            {
                if (CurrentAppTheme == AppThemeMode.System || CurrentTheme == AccentTheme.System)
                {
                    // バックグラウンドスレッドから Window.DispatcherQueue に直接アクセスすると RPC_E_WRONG_THREAD となるためキャッシュのみ参照
                    var dq = _uiDispatcher;
                    dq?.TryEnqueue(() => ApplyTheme(CurrentTheme, CurrentAppTheme));
                }
            };
        }

        /// <summary>
        /// ウィンドウを登録し、テーマ（ライト/ダーク）変更時に自動で同期させる
        /// </summary>
        public void RegisterWindow(Window window, FrameworkElement rootElement)
        {
            _uiDispatcher ??= window.DispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            lock (_windowsLock)
            {
                _trackedWindows.RemoveAll(x => x.Window == window);
                _trackedWindows.Add((window, rootElement));
            }
            window.Closed += (s, e) =>
            {
                lock (_windowsLock)
                {
                    _trackedWindows.RemoveAll(x => x.Window == window);
                }
            };
            ApplyElementThemeToWindow(window, rootElement);
        }

        public void ApplyAppTheme(AppThemeMode appTheme)
        {
            ApplyTheme(CurrentTheme, appTheme, CurrentUiDesignStyle);
        }

        public void ApplyUiDesignStyle(UiDesignStyle uiDesignStyle)
        {
            ApplyTheme(CurrentTheme, CurrentAppTheme, uiDesignStyle);
        }

        /// <summary>
        /// アプリ全体のリソースブラシを更新し、全ウィンドウにテーマと UI デザインを適用する
        /// </summary>
        public void ApplyTheme(AccentTheme theme, AppThemeMode? appTheme = null, UiDesignStyle? uiDesignStyle = null)
        {
            theme = NormalizeTheme(theme);
            CurrentTheme = theme;
            if (appTheme.HasValue)
            {
                CurrentAppTheme = appTheme.Value;
            }
            if (uiDesignStyle.HasValue)
            {
                CurrentUiDesignStyle = Enum.IsDefined(typeof(UiDesignStyle), uiDesignStyle.Value)
                    ? uiDesignStyle.Value
                    : UiDesignStyle.Default;
            }

            var resources = Application.Current?.Resources;
            if (resources == null) return;

            bool isDark = IsDarkActive;
            bool isFrost = CurrentUiDesignStyle == UiDesignStyle.Frost;
            Color rawPrimary = GetAccentColor(theme);

            // ライトモードでは白背景上での視認性（WCAG AA コントラスト比）を確保するため深みのあるクリムゾンへ調整
            Color effectivePrimary = isDark
                ? rawPrimary
                : (theme == AccentTheme.Red
                    ? Color.FromArgb(255, 190, 18, 60)
                    : ScaleColor(rawPrimary, 0.56, 255));

            Color secondary = isDark
                ? BlendWithWhite(rawPrimary, 0.28)
                : ScaleColor(rawPrimary, 0.44, 255);

            Color container = isDark
                ? ScaleColor(rawPrimary, 0.28, 255)
                : BlendWithWhite(effectivePrimary, 0.84);
            Color containerGlass = isDark
                ? Color.FromArgb(0x44, rawPrimary.R, rawPrimary.G, rawPrimary.B)
                : Color.FromArgb(0x28, effectivePrimary.R, effectivePrimary.G, effectivePrimary.B);

            Color secondaryContainer = isDark
                ? ScaleColor(secondary, 0.24, 255)
                : BlendWithWhite(secondary, 0.86);
            Color secondaryContainerGlass = isDark
                ? Color.FromArgb(0x40, secondary.R, secondary.G, secondary.B)
                : Color.FromArgb(0x24, secondary.R, secondary.G, secondary.B);

            // 背景の輝度に応じてボタン上の文字色（白/黒）を自動調整
            double luminance = 0.299 * effectivePrimary.R + 0.587 * effectivePrimary.G + 0.114 * effectivePrimary.B;
            Color onPrimary = luminance >= 150.0
                ? Color.FromArgb(255, 17, 17, 22)
                : Color.FromArgb(255, 255, 255, 255);

            Color onPrimaryContainer = isDark ? BlendWithWhite(rawPrimary, 0.78) : ScaleColor(effectivePrimary, 0.45, 255);
            Color onSecondaryContainer = isDark ? BlendWithWhite(secondary, 0.80) : ScaleColor(secondary, 0.45, 255);

            SetOrUpdateBrush(resources, "FluentPrimaryBrush", effectivePrimary);
            SetOrUpdateBrush(resources, "FluentPrimaryContainerBrush", container);
            SetOrUpdateBrush(resources, "FluentPrimaryContainerGlassBrush", containerGlass);
            SetOrUpdateBrush(resources, "FluentOnPrimaryBrush", onPrimary);
            SetOrUpdateBrush(resources, "FluentOnPrimaryContainerBrush", onPrimaryContainer);

            SetOrUpdateBrush(resources, "FluentSecondaryBrush", secondary);
            SetOrUpdateBrush(resources, "FluentSecondaryContainerBrush", secondaryContainer);
            SetOrUpdateBrush(resources, "FluentSecondaryContainerGlassBrush", secondaryContainerGlass);
            SetOrUpdateBrush(resources, "FluentOnSecondaryContainerBrush", onSecondaryContainer);
            SetOrUpdateBrush(resources, "AfterGlowAccentBrush", effectivePrimary);

            // Fluent 2 / フロスト UI ライト・ダーク対応 共通サーフェス＆テキストブラシ
            if (isDark)
            {
                if (isFrost)
                {
                    SetOrUpdateBrush(resources, "FluentSurfaceBrush", Color.FromArgb(0x66, 0x0F, 0x12, 0x1D));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerLowestBrush", Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerLowBrush", Color.FromArgb(0x1B, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerBrush", Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerHighBrush", Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerHighestBrush", Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));

                    SetOrUpdateBrush(resources, "SettingsCardBackgroundBrush", Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "SettingsCardBorderBrush", Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "GroupContainerBackgroundBrush", Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "ToastSurfaceBackgroundBrush", Color.FromArgb(0xA4, 0x12, 0x15, 0x20));
                    SetOrUpdateBrush(resources, "ToastSurfaceBorderBrush", Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "ToolbarSurfaceBackgroundBrush", Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "ToolbarSurfaceBorderBrush", Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FrostWindowVeilBrush", BlendDarkWithAccent(Color.FromArgb(255, 16, 19, 30), rawPrimary, 0.05, 0x62));
                }
                else
                {
                    SetOrUpdateBrush(resources, "FluentSurfaceBrush", Color.FromArgb(0x9E, 0x0A, 0x0A, 0x0A));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerLowestBrush", Color.FromArgb(0x99, 0x16, 0x16, 0x18));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerLowBrush", Color.FromArgb(0xA8, 0x20, 0x20, 0x24));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerBrush", Color.FromArgb(0xBA, 0x2B, 0x2B, 0x30));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerHighBrush", Color.FromArgb(0xCC, 0x34, 0x34, 0x3A));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerHighestBrush", Color.FromArgb(0xDD, 0x3E, 0x3E, 0x45));

                    SetOrUpdateBrush(resources, "SettingsCardBackgroundBrush", Color.FromArgb(0x11, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "SettingsCardBorderBrush", Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "GroupContainerBackgroundBrush", Color.FromArgb(0x0B, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "ToastSurfaceBackgroundBrush", Color.FromArgb(0xF6, 0x1E, 0x1E, 0x22));
                    SetOrUpdateBrush(resources, "ToastSurfaceBorderBrush", Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "ToolbarSurfaceBackgroundBrush", Color.FromArgb(0xF4, 0x20, 0x20, 0x24));
                    SetOrUpdateBrush(resources, "ToolbarSurfaceBorderBrush", Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FrostWindowVeilBrush", Color.FromArgb(0x00, 0, 0, 0));
                }

                SetOrUpdateBrush(resources, "AfterGlowTextPrimaryBrush", Color.FromArgb(255, 255, 255, 255));
                SetOrUpdateBrush(resources, "AfterGlowTextSecondaryBrush", Color.FromArgb(255, 198, 198, 204));
                SetOrUpdateBrush(resources, "AfterGlowTextTertiaryBrush", Color.FromArgb(255, 146, 146, 154));
                SetOrUpdateBrush(resources, "FluentCardStrokeBrush", Color.FromArgb(isFrost ? (byte)0x30 : (byte)0x18, 255, 255, 255));
                SetOrUpdateBrush(resources, "FluentSurfaceStrokeBrush", Color.FromArgb(isFrost ? (byte)0x38 : (byte)0x28, 255, 255, 255));

                // 削除・解除等の危険操作・機能別カラー（ダーク背景で高コントラスト）
                SetOrUpdateBrush(resources, "FuncPinkBrush", Color.FromArgb(255, 255, 117, 138));
                SetOrUpdateBrush(resources, "FuncPinkBgBrush", Color.FromArgb(0x28, 255, 92, 130));
                SetOrUpdateBrush(resources, "FuncGreenBrush", Color.FromArgb(255, 0, 242, 133));
                SetOrUpdateBrush(resources, "FuncGreenBgBrush", Color.FromArgb(0x2E, 0, 242, 133));
                SetOrUpdateBrush(resources, "FuncBlueBrush", Color.FromArgb(255, 94, 162, 255));
                SetOrUpdateBrush(resources, "FuncBlueBgBrush", Color.FromArgb(0x2E, 94, 162, 255));
                SetOrUpdateBrush(resources, "FuncOrangeBrush", Color.FromArgb(255, 255, 162, 36));
                SetOrUpdateBrush(resources, "FuncOrangeBgBrush", Color.FromArgb(0x2E, 255, 162, 36));

                // カプセル／ノッチ UI ダークモード専用ブラシ
                SetOrUpdateBrush(resources, "CapsuleTextPrimaryBrush", Color.FromArgb(255, 255, 255, 255));
                SetOrUpdateBrush(resources, "CapsuleTextSecondaryBrush", Color.FromArgb(0xCC, 255, 255, 255));
                SetOrUpdateBrush(resources, "CapsuleTextTertiaryBrush", Color.FromArgb(0xA8, 255, 255, 255));
                SetOrUpdateBrush(resources, "CapsuleSurfaceBgBrush", Color.FromArgb(isFrost ? (byte)0x24 : (byte)0x1F, 255, 255, 255));
                SetOrUpdateBrush(resources, "CapsuleSurfaceSubtleBgBrush", Color.FromArgb(isFrost ? (byte)0x18 : (byte)0x14, 255, 255, 255));
                SetOrUpdateBrush(resources, "CapsuleButtonBgBrush", Color.FromArgb(isFrost ? (byte)0x2A : (byte)0x24, 255, 255, 255));
                SetOrUpdateBrush(resources, "CapsuleButtonStrongBgBrush", Color.FromArgb(isFrost ? (byte)0x36 : (byte)0x2E, 255, 255, 255));
                SetOrUpdateBrush(resources, "CapsuleButtonBorderBrush", Color.FromArgb(isFrost ? (byte)0x38 : (byte)0x28, 255, 255, 255));
                SetOrUpdateBrush(resources, "CapsuleAccentTextBrush", BlendWithWhite(rawPrimary, 0.35));
                SetOrUpdateBrush(resources, "CapsuleStopButtonBgBrush", Color.FromArgb(0xE6, 0xFF, 0x3B, 0x30));

                // Bento UI ダークモード専用ブラシ（UI デザイン設定に同期）
                SetOrUpdateBrush(resources, "HeroCardBorderBrush", isFrost ? Color.FromArgb(0x38, 255, 255, 255) : Color.FromArgb(0x00, 0, 0, 0));
                SetOrUpdateBrush(resources, "HeroCardForegroundBrush", onPrimary);
                SetOrUpdateBrush(resources, "HeroCardPlayBackgroundBrush", effectivePrimary);
                SetOrUpdateBrush(resources, "HeroKeycapBackgroundBrush", luminance >= 150.0 ? Color.FromArgb(0x20, 0, 0, 0) : Color.FromArgb(0x28, 255, 255, 255));
                SetOrUpdateBrush(resources, "HeroKeycapBorderBrush", luminance >= 150.0 ? Color.FromArgb(0x30, 0, 0, 0) : Color.FromArgb(0x38, 255, 255, 255));
                SetOrUpdateBrush(resources, "BentoCardBackgroundBrush", isFrost ? Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xB8, 0x1A, 0x1B, 0x1F));
                SetOrUpdateBrush(resources, "BentoCardBorderBrush", Color.FromArgb(isFrost ? (byte)0x34 : (byte)0x1E, 255, 255, 255));
                SetOrUpdateBrush(resources, "BentoDividerBrush", Color.FromArgb(isFrost ? (byte)0x24 : (byte)0x18, 255, 255, 255));
                SetOrUpdateBrush(resources, "BentoHoverOverlayBrush", Color.FromArgb(isFrost ? (byte)0x1C : (byte)0x14, 255, 255, 255));
                SetOrUpdateBrush(resources, "BentoPressedOverlayBrush", Color.FromArgb(0x08, 255, 255, 255));
                SetOrUpdateBrush(resources, "KeycapBackgroundBrush", Color.FromArgb(isFrost ? (byte)0x28 : (byte)0x22, 255, 255, 255));
                SetOrUpdateBrush(resources, "KeycapBorderBrush", Color.FromArgb(isFrost ? (byte)0x36 : (byte)0x1F, 255, 255, 255));
                SetOrUpdateBrush(resources, "KeycapForegroundBrush", Color.FromArgb(255, 224, 224, 232));
                SetOrUpdateBrush(resources, "BentoWindowSurfaceBrush", isFrost ? Color.FromArgb(0x88, 0x10, 0x13, 0x1E) : Color.FromArgb(0xE8, 0x12, 0x13, 0x17));
            }
            else
            {
                if (isFrost)
                {
                    SetOrUpdateBrush(resources, "FluentSurfaceBrush", Color.FromArgb(0x70, 0xF4, 0xF7, 0xFC));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerLowestBrush", Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerLowBrush", Color.FromArgb(0x76, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerBrush", Color.FromArgb(0x84, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerHighBrush", Color.FromArgb(0x94, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerHighestBrush", Color.FromArgb(0xA8, 0xFF, 0xFF, 0xFF));

                    SetOrUpdateBrush(resources, "SettingsCardBackgroundBrush", Color.FromArgb(0x82, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "SettingsCardBorderBrush", Color.FromArgb(0x26, 0x0F, 0x17, 0x2A));
                    SetOrUpdateBrush(resources, "GroupContainerBackgroundBrush", Color.FromArgb(0x5E, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "ToastSurfaceBackgroundBrush", Color.FromArgb(0xB4, 0xF6, 0xF8, 0xFC));
                    SetOrUpdateBrush(resources, "ToastSurfaceBorderBrush", Color.FromArgb(0x2C, 0x0F, 0x17, 0x2A));
                    SetOrUpdateBrush(resources, "ToolbarSurfaceBackgroundBrush", Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "ToolbarSurfaceBorderBrush", Color.FromArgb(0x26, 0x0F, 0x17, 0x2A));
                    SetOrUpdateBrush(resources, "FrostWindowVeilBrush", BlendWithAccent(Color.FromArgb(255, 244, 247, 252), rawPrimary, 0.04, 0x5E));
                }
                else
                {
                    SetOrUpdateBrush(resources, "FluentSurfaceBrush", Color.FromArgb(0xE8, 0xF3, 0xF3, 0xF3));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerLowestBrush", Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerLowBrush", Color.FromArgb(0xCC, 0xF7, 0xF7, 0xF9));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerBrush", Color.FromArgb(0xEC, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerHighBrush", Color.FromArgb(0xF5, 0xF0, 0xF2, 0xF5));
                    SetOrUpdateBrush(resources, "FluentSurfaceContainerHighestBrush", Color.FromArgb(0xFF, 0xE5, 0xE7, 0xEB));

                    SetOrUpdateBrush(resources, "SettingsCardBackgroundBrush", Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "SettingsCardBorderBrush", Color.FromArgb(0x14, 0x00, 0x00, 0x00));
                    SetOrUpdateBrush(resources, "GroupContainerBackgroundBrush", Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "ToastSurfaceBackgroundBrush", Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "ToastSurfaceBorderBrush", Color.FromArgb(0x1A, 0x00, 0x00, 0x00));
                    SetOrUpdateBrush(resources, "ToolbarSurfaceBackgroundBrush", Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF));
                    SetOrUpdateBrush(resources, "ToolbarSurfaceBorderBrush", Color.FromArgb(0x14, 0x00, 0x00, 0x00));
                    SetOrUpdateBrush(resources, "FrostWindowVeilBrush", Color.FromArgb(0x00, 0, 0, 0));
                }

                SetOrUpdateBrush(resources, "AfterGlowTextPrimaryBrush", Color.FromArgb(255, 24, 24, 27));
                SetOrUpdateBrush(resources, "AfterGlowTextSecondaryBrush", Color.FromArgb(255, 82, 82, 91));
                SetOrUpdateBrush(resources, "AfterGlowTextTertiaryBrush", Color.FromArgb(255, 113, 113, 122));
                SetOrUpdateBrush(resources, "FluentCardStrokeBrush", Color.FromArgb(isFrost ? (byte)0x24 : (byte)0x14, 15, 23, 42));
                SetOrUpdateBrush(resources, "FluentSurfaceStrokeBrush", Color.FromArgb(isFrost ? (byte)0x2E : (byte)0x22, 15, 23, 42));

                // 削除・解除等の危険操作・機能別カラー（ライト背景で落ち着いた高コントラスト）
                SetOrUpdateBrush(resources, "FuncPinkBrush", Color.FromArgb(255, 190, 18, 60));
                SetOrUpdateBrush(resources, "FuncPinkBgBrush", Color.FromArgb(0x18, 190, 18, 60));
                SetOrUpdateBrush(resources, "FuncGreenBrush", Color.FromArgb(255, 21, 128, 61));
                SetOrUpdateBrush(resources, "FuncGreenBgBrush", Color.FromArgb(0x1A, 21, 128, 61));
                SetOrUpdateBrush(resources, "FuncBlueBrush", Color.FromArgb(255, 29, 78, 216));
                SetOrUpdateBrush(resources, "FuncBlueBgBrush", Color.FromArgb(0x18, 29, 78, 216));
                SetOrUpdateBrush(resources, "FuncOrangeBrush", Color.FromArgb(255, 180, 83, 9));
                SetOrUpdateBrush(resources, "FuncOrangeBgBrush", Color.FromArgb(0x1A, 180, 83, 9));

                // カプセル／ノッチ UI ライトモード専用ブラシ
                SetOrUpdateBrush(resources, "CapsuleTextPrimaryBrush", Color.FromArgb(255, 24, 24, 27));
                SetOrUpdateBrush(resources, "CapsuleTextSecondaryBrush", Color.FromArgb(255, 82, 82, 91));
                SetOrUpdateBrush(resources, "CapsuleTextTertiaryBrush", Color.FromArgb(255, 113, 113, 122));
                SetOrUpdateBrush(resources, "CapsuleSurfaceBgBrush", isFrost ? Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0F, 0, 0, 0));
                SetOrUpdateBrush(resources, "CapsuleSurfaceSubtleBgBrush", isFrost ? Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0A, 0, 0, 0));
                SetOrUpdateBrush(resources, "CapsuleButtonBgBrush", isFrost ? Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x12, 0, 0, 0));
                SetOrUpdateBrush(resources, "CapsuleButtonStrongBgBrush", isFrost ? Color.FromArgb(0x94, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1C, 0, 0, 0));
                SetOrUpdateBrush(resources, "CapsuleButtonBorderBrush", Color.FromArgb(isFrost ? (byte)0x26 : (byte)0x18, 15, 23, 42));
                SetOrUpdateBrush(resources, "CapsuleAccentTextBrush", effectivePrimary);
                SetOrUpdateBrush(resources, "CapsuleStopButtonBgBrush", Color.FromArgb(255, 220, 38, 38));

                // Bento UI ライトモード専用ブラシ（UI デザイン設定に同期）
                SetOrUpdateBrush(resources, "HeroCardBorderBrush", isFrost ? Color.FromArgb(0x24, 0x0F, 0x17, 0x2A) : Color.FromArgb(0x00, 0, 0, 0));
                SetOrUpdateBrush(resources, "HeroCardForegroundBrush", onPrimary);
                SetOrUpdateBrush(resources, "HeroCardPlayBackgroundBrush", effectivePrimary);
                SetOrUpdateBrush(resources, "HeroKeycapBackgroundBrush", luminance >= 150.0 ? Color.FromArgb(0x18, 0, 0, 0) : Color.FromArgb(0x30, 255, 255, 255));
                SetOrUpdateBrush(resources, "HeroKeycapBorderBrush", luminance >= 150.0 ? Color.FromArgb(0x28, 0, 0, 0) : Color.FromArgb(0x48, 255, 255, 255));
                SetOrUpdateBrush(resources, "BentoCardBackgroundBrush", isFrost ? Color.FromArgb(0x82, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF8, 0xFF, 0xFF, 0xFF));
                SetOrUpdateBrush(resources, "BentoCardBorderBrush", Color.FromArgb(isFrost ? (byte)0x26 : (byte)0x18, 15, 23, 42));
                SetOrUpdateBrush(resources, "BentoDividerBrush", Color.FromArgb(isFrost ? (byte)0x1C : (byte)0x14, 15, 23, 42));
                SetOrUpdateBrush(resources, "BentoHoverOverlayBrush", Color.FromArgb(0x0D, 0x00, 0x00, 0x00));
                SetOrUpdateBrush(resources, "BentoPressedOverlayBrush", Color.FromArgb(0x18, 0x00, 0x00, 0x00));
                SetOrUpdateBrush(resources, "KeycapBackgroundBrush", isFrost ? Color.FromArgb(0x6E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0xF3, 0xF4, 0xF6));
                SetOrUpdateBrush(resources, "KeycapBorderBrush", isFrost ? Color.FromArgb(0x24, 0x0F, 0x17, 0x2A) : Color.FromArgb(0xFF, 0xDC, 0xE0, 0xE6));
                SetOrUpdateBrush(resources, "KeycapForegroundBrush", Color.FromArgb(255, 0x3F, 0x3F, 0x46));
                SetOrUpdateBrush(resources, "BentoWindowSurfaceBrush", isFrost ? Color.FromArgb(0x90, 0xF4, 0xF7, 0xFC) : Color.FromArgb(0xF5, 0xF6, 0xF7, 0xF9));
            }

            // フロスト用ガラス光沢シマーブラシ更新
            if (resources.TryGetValue("FrostWindowSheenBrush", out var sheenObj) && sheenObj is LinearGradientBrush sheenGrad && sheenGrad.GradientStops.Count >= 3)
            {
                if (isDark)
                {
                    sheenGrad.GradientStops[0].Color = Color.FromArgb(0x22, 255, 255, 255);
                    sheenGrad.GradientStops[1].Color = Color.FromArgb(0x06, 255, 255, 255);
                    sheenGrad.GradientStops[2].Color = Color.FromArgb(0x12, 255, 255, 255);
                }
                else
                {
                    sheenGrad.GradientStops[0].Color = Color.FromArgb(0x5C, 255, 255, 255);
                    sheenGrad.GradientStops[1].Color = Color.FromArgb(0x20, 255, 255, 255);
                    sheenGrad.GradientStops[2].Color = Color.FromArgb(0x36, 255, 255, 255);
                }
            }

            if (resources.TryGetValue("HeroCardGradientBrush", out var heroGradObj) && heroGradObj is LinearGradientBrush heroGrad && heroGrad.GradientStops.Count >= 3)
            {
                if (isDark)
                {
                    heroGrad.GradientStops[0].Color = ScaleColor(rawPrimary, 0.56, 0xFF);
                    heroGrad.GradientStops[1].Color = BlendDarkWithAccent(Color.FromArgb(255, 24, 24, 28), rawPrimary, 0.28, 0xFF);
                    heroGrad.GradientStops[2].Color = BlendDarkWithAccent(Color.FromArgb(255, 20, 20, 24), rawPrimary, 0.08, 0xFF);
                }
                else
                {
                    heroGrad.GradientStops[0].Color = BlendWithWhite(effectivePrimary, 0.10);
                    heroGrad.GradientStops[1].Color = effectivePrimary;
                    heroGrad.GradientStops[2].Color = ScaleColor(effectivePrimary, 0.80, 0xFF);
                }
            }

            if (resources.TryGetValue("WindowTopGlowBrush", out var glowGradObj) && glowGradObj is LinearGradientBrush glowGrad && glowGrad.GradientStops.Count >= 2)
            {
                glowGrad.GradientStops[0].Color = Color.FromArgb(0x00, 0, 0, 0);
                glowGrad.GradientStops[1].Color = Color.FromArgb(0x00, 0, 0, 0);
            }

            if (resources.TryGetValue("RewindActiveBannerBrush", out var rwGradObj) && rwGradObj is LinearGradientBrush rwGrad && rwGrad.GradientStops.Count >= 2)
            {
                if (isDark)
                {
                    Color c0 = isFrost ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0x1A, 0x1B, 0x1F);
                    Color c1 = isFrost ? Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0x1A, 0x1B, 0x1F);
                    rwGrad.GradientStops[0].Color = c0;
                    rwGrad.GradientStops[1].Color = c1;
                }
                else
                {
                    Color c0 = isFrost ? Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF);
                    Color c1 = isFrost ? Color.FromArgb(0x74, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF);
                    rwGrad.GradientStops[0].Color = c0;
                    rwGrad.GradientStops[1].Color = c1;
                }
            }

            if (resources.TryGetValue("AfterGlowAccentGradientBrush", out var gradObj) && gradObj is LinearGradientBrush gradBrush && gradBrush.GradientStops.Count >= 2)
            {
                gradBrush.GradientStops[0].Color = effectivePrimary;
                gradBrush.GradientStops[1].Color = secondary;
            }

            // オーバーレイ等のグラデーション背景もライト/ダークに対応
            if (resources.TryGetValue("ThemeWindowBackgroundGradientBrush", out var bgGradObj) && bgGradObj is LinearGradientBrush bgGrad && bgGrad.GradientStops.Count >= 3)
            {
                if (isDark)
                {
                    var darkBase = Color.FromArgb(255, 18, 18, 22);
                    bgGrad.GradientStops[0].Color = BlendDarkWithAccent(darkBase, rawPrimary, 0.14, 0xD8);
                    bgGrad.GradientStops[1].Color = BlendDarkWithAccent(darkBase, rawPrimary, 0.04, 0xD0);
                    bgGrad.GradientStops[2].Color = BlendDarkWithAccent(darkBase, secondary, 0.10, 0xDA);
                }
                else
                {
                    var lightBase = Color.FromArgb(255, 248, 249, 251);
                    bgGrad.GradientStops[0].Color = BlendWithAccent(lightBase, rawPrimary, 0.08, 0xEB);
                    bgGrad.GradientStops[1].Color = BlendWithAccent(lightBase, rawPrimary, 0.02, 0xE6);
                    bgGrad.GradientStops[2].Color = BlendWithAccent(lightBase, secondary, 0.06, 0xEE);
                }
            }

            // WinUI 標準コントロール（ToggleSwitch / ComboBox / Slider / NavigationView 等）にもテーマカラーを適用
            resources["SystemAccentColor"] = effectivePrimary;
            resources["SystemAccentColorLight1"] = BlendWithWhite(effectivePrimary, 0.20);
            resources["SystemAccentColorLight2"] = BlendWithWhite(effectivePrimary, 0.40);
            resources["SystemAccentColorLight3"] = BlendWithWhite(effectivePrimary, 0.60);
            resources["SystemAccentColorDark1"] = ScaleColor(effectivePrimary, 0.80, 255);
            resources["SystemAccentColorDark2"] = ScaleColor(effectivePrimary, 0.60, 255);
            resources["SystemAccentColorDark3"] = ScaleColor(effectivePrimary, 0.40, 255);

            SetOrUpdateBrush(resources, "ToggleSwitchFillOn", effectivePrimary);
            SetOrUpdateBrush(resources, "ToggleSwitchFillOnPointerOver", BlendWithWhite(effectivePrimary, 0.15));
            SetOrUpdateBrush(resources, "ToggleSwitchFillOnPressed", ScaleColor(effectivePrimary, 0.85, 255));
            SetOrUpdateBrush(resources, "ToggleSwitchKnobFillOn", onPrimary);
            SetOrUpdateBrush(resources, "ToggleSwitchKnobFillOnPointerOver", onPrimary);
            SetOrUpdateBrush(resources, "ToggleSwitchKnobFillOnPressed", onPrimary);
            SetOrUpdateBrush(resources, "ToggleButtonBackgroundChecked", effectivePrimary);
            SetOrUpdateBrush(resources, "ToggleButtonBackgroundCheckedPointerOver", BlendWithWhite(effectivePrimary, 0.12));
            SetOrUpdateBrush(resources, "ToggleButtonBackgroundCheckedPressed", ScaleColor(effectivePrimary, 0.85, 255));
            SetOrUpdateBrush(resources, "NavigationViewSelectionIndicatorForeground", effectivePrimary);
            SetOrUpdateBrush(resources, "ToggleButtonForegroundChecked", onPrimary);
            SetOrUpdateBrush(resources, "ToggleButtonForegroundCheckedPointerOver", onPrimary);
            SetOrUpdateBrush(resources, "ToggleButtonForegroundCheckedPressed", onPrimary);
            SetOrUpdateBrush(resources, "TextControlBorderBrushFocused", effectivePrimary);
            SetOrUpdateBrush(resources, "SliderTrackValueFill", effectivePrimary);
            SetOrUpdateBrush(resources, "SliderThumbBackground", effectivePrimary);

            // 登録済み全ウィンドウへ ElementTheme / ImmersiveDarkMode を反映
            (Window Window, FrameworkElement Root)[] windowsSnapshot;
            lock (_windowsLock)
            {
                windowsSnapshot = _trackedWindows.ToArray();
            }
            foreach (var (win, root) in windowsSnapshot)
            {
                ApplyElementThemeToWindow(win, root);
            }

            ThemeChanged?.Invoke(theme);
            AppThemeChanged?.Invoke(EffectiveElementTheme);
            UiDesignStyleChanged?.Invoke(CurrentUiDesignStyle);
        }

        private void ApplyElementThemeToWindow(Window window, FrameworkElement root)
        {
            try
            {
                bool isDark = IsDarkActive;
                var targetTheme = EffectiveElementTheme;
                if (root.RequestedTheme != targetTheme)
                {
                    root.RequestedTheme = targetTheme;
                }
                IntPtr hwnd = WindowNative.GetWindowHandle(window);
                int useDark = isDark ? 1 : 0;
                const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));

                // タイトルバーの最小化・最大化・閉じるボタン色をテーマに同期（ライト時は黒色）
                if (window.AppWindow?.TitleBar is { } titleBar)
                {
                    titleBar.ButtonBackgroundColor = Colors.Transparent;
                    titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

                    if (isDark)
                    {
                        titleBar.ButtonForegroundColor = Colors.White;
                        titleBar.ButtonHoverForegroundColor = Colors.White;
                        titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x1F, 255, 255, 255);
                        titleBar.ButtonPressedForegroundColor = Colors.White;
                        titleBar.ButtonPressedBackgroundColor = Color.FromArgb(0x30, 255, 255, 255);
                        titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 161, 161, 170);
                    }
                    else
                    {
                        titleBar.ButtonForegroundColor = Colors.Black;
                        titleBar.ButtonHoverForegroundColor = Colors.Black;
                        titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x14, 0, 0, 0);
                        titleBar.ButtonPressedForegroundColor = Colors.Black;
                        titleBar.ButtonPressedBackgroundColor = Color.FromArgb(0x22, 0, 0, 0);
                        titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 82, 82, 91);
                    }
                }
            }
            catch { }
        }

        private static void SetOrUpdateBrush(ResourceDictionary resources, string key, Color color)
        {
            if (resources.TryGetValue(key, out var obj) && obj is SolidColorBrush brush)
            {
                brush.Color = color;
            }
            else
            {
                resources[key] = new SolidColorBrush(color);
            }
        }

        private static Color BlendWithWhite(Color c, double ratio)
        {
            byte r = (byte)Math.Clamp(c.R + (255 - c.R) * ratio, 0, 255);
            byte g = (byte)Math.Clamp(c.G + (255 - c.G) * ratio, 0, 255);
            byte b = (byte)Math.Clamp(c.B + (255 - c.B) * ratio, 0, 255);
            return Color.FromArgb(255, r, g, b);
        }

        private static Color ScaleColor(Color c, double factor, byte alpha)
        {
            byte r = (byte)Math.Clamp(c.R * factor, 0, 255);
            byte g = (byte)Math.Clamp(c.G * factor, 0, 255);
            byte b = (byte)Math.Clamp(c.B * factor, 0, 255);
            return Color.FromArgb(alpha, r, g, b);
        }

        private static Color BlendDarkWithAccent(Color darkBase, Color accent, double ratio, byte alpha)
        {
            byte r = (byte)Math.Clamp(darkBase.R * (1 - ratio) + accent.R * ratio, 0, 255);
            byte g = (byte)Math.Clamp(darkBase.G * (1 - ratio) + accent.G * ratio, 0, 255);
            byte b = (byte)Math.Clamp(darkBase.B * (1 - ratio) + accent.B * ratio, 0, 255);
            return Color.FromArgb(alpha, r, g, b);
        }

        private static Color BlendWithAccent(Color baseColor, Color accent, double ratio, byte alpha)
        {
            byte r = (byte)Math.Clamp(baseColor.R * (1 - ratio) + accent.R * ratio, 0, 255);
            byte g = (byte)Math.Clamp(baseColor.G * (1 - ratio) + accent.G * ratio, 0, 255);
            byte b = (byte)Math.Clamp(baseColor.B * (1 - ratio) + accent.B * ratio, 0, 255);
            return Color.FromArgb(alpha, r, g, b);
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    }
}
