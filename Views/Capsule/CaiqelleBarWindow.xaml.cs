using Caiqelle.Services;
using Caiqelle.Services.Rendering;
using Caiqelle.Views.Rendering;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage;
using Windows.UI;
using WinRT.Interop;
using WinUIEx;

namespace Caiqelle.Views.Capsule
{
    /// <summary>
    /// 将来の他機能へも転用可能な汎用カプセル型ステータスUIウィンドウ（CaiqelleBar）。
    /// 上下配置時は横型カプセル＋横長展開、左右配置時は縦型カプセル＋縦長展開へ自動切替し、
    /// 表示中のリアルタイム配置変更やクリック透過領域制御を行う。
    /// </summary>
    public sealed partial class CaiqelleBarWindow : WindowEx
    {
        private const int HorizontalModeWindowWidthDip = 672;
        private const int HorizontalModeWindowHeightDip = 554;
        private const int VerticalModeWindowWidthDip = 584;
        private const int VerticalModeWindowHeightDip = 592;

        private const double CapsuleLongDip = 210;
        private const double CapsuleShortDip = 52;

        private const double HorizontalExpandedWidthDip = 640;
        private const double HorizontalExpandedHeightDip = 470;
        private const double VerticalExpandedWidthDip = 500;
        private const double VerticalExpandedHeightDip = 560;

        private const double EdgeGapDip = 0;
        private const double PanelGapDip = 6;
        private const double NotchRadiusDip = 20;
        private const double NotchEarRadiusDip = 14;

        private readonly IntPtr _hwnd;
        private readonly AppWindow _appWindow;
        private readonly DispatcherQueueTimer _actionAutoHideTimer;
        private readonly DispatcherQueueTimer _cursorMonitorFollowTimer;
        private readonly NotchShapeRenderer _notchRenderer;
        private ThemeService? _themeService;
        private FrostBackdropService? _frostBackdropService;
        private Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap? _barNotchFrostBitmap;
        private long _barNotchFrostBitmapVersion = -1;
        private Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap? _barExpandedFrostBitmap;
        private long _barExpandedFrostBitmapVersion = -1;
        private CaiqelleBarPosition _position = CaiqelleBarPosition.Top;
        private ulong _currentDisplayId;
        private bool _isExpanded;
        private bool _isBarVisible;
        private bool _isHiding;
        private bool _isClosed;
        private bool _isPointerInsideCapsule;
        private bool _isActionOverlayVisible;
        private ActionDetectionContext? _currentActionContext;
        private ActionService? _actionService;
        private HookService? _actionHookService;
        private Func<bool>? _hasPrimaryOwnerFunc;

        public IntPtr WindowHandle => _hwnd;
        public bool IsExpanded => _isExpanded;
        public bool IsBarVisible => _isBarVisible && !_isHiding && !_isClosed;
        public bool IsVerticalLayout => _position == CaiqelleBarPosition.Left || _position == CaiqelleBarPosition.Right;
        public bool IsActionOverlayVisible => _isActionOverlayVisible && !_isClosed;
        public bool IsInlineFolderSelectionActive => !_isClosed && InlineFolderSelector.IsSelectionActive;

        public void BringToForegroundForPicker()
        {
            if (_isClosed) return;
            EnsureTopMost();
            NativeMethods.SetForegroundWindow(_hwnd);
        }

        public void ActivateForTextInput()
        {
            if (_isClosed) return;
            SetActivateable(true);
            EnsureTopMost();
            NativeMethods.SetForegroundWindow(_hwnd);
            try { this.Activate(); } catch { }
        }

        private void SetActivateable(bool canActivate)
        {
            if (_isClosed) return;
            const int GWL_EXSTYLE = -20;
            const int WS_EX_NOACTIVATE = 0x08000000;
            const uint SWP_NOMOVE = 0x0002;
            const uint SWP_NOSIZE = 0x0001;
            const uint SWP_NOZORDER = 0x0004;
            const uint SWP_NOACTIVATE = 0x0010;
            const uint SWP_FRAMECHANGED = 0x0020;

            int exStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
            int newExStyle = canActivate
                ? (exStyle & ~WS_EX_NOACTIVATE)
                : (exStyle | WS_EX_NOACTIVATE);

            if (newExStyle != exStyle)
            {
                SetWindowLong(_hwnd, GWL_EXSTYLE, newExStyle);
                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
        }

        private void OnAppThemeChanged(ElementTheme theme)
        {
            ApplyBarThemeAndFrostVisuals();
        }

        private void OnAccentThemeChanged(AccentTheme accentTheme)
        {
            ApplyBarThemeAndFrostVisuals();
        }

        private void OnUiDesignStyleChanged(UiDesignStyle style)
        {
            ApplyBarThemeAndFrostVisuals();
        }

        private void OnFrostBackdropChanged()
        {
            if (_isClosed || _themeService?.IsFrostActive != true) return;
            try { DispatcherQueue?.TryEnqueue(ApplyBarThemeAndFrostVisuals); } catch { }
        }

        private void ApplyBarThemeAndFrostVisuals()
        {
            if (_isClosed) return;
            bool isDark = _themeService?.IsDarkActive ?? true;
            var accent = _themeService != null
                ? ThemeService.GetAccentColor(_themeService.CurrentTheme)
                : Color.FromArgb(0xFF, 0xE1, 0x1D, 0x48);
            var style = _themeService?.CurrentUiDesignStyle ?? UiDesignStyle.Default;

            _notchRenderer.SetTheme(isDark, accent);

            if (style == UiDesignStyle.Frost && _frostBackdropService != null && !_frostBackdropService.IsHighContrastActive)
            {
                if (_frostBackdropService.TryGetCachedSnapshot(out var snapshot))
                {
                    var notchWb = FrostBackdropService.CreateOrReuseBitmap(snapshot, ref _barNotchFrostBitmap, ref _barNotchFrostBitmapVersion);
                    var expandedWb = FrostBackdropService.CreateOrReuseBitmap(snapshot, ref _barExpandedFrostBitmap, ref _barExpandedFrostBitmapVersion);
                    bool hasImg = notchWb != null && expandedWb != null;

                    _notchRenderer.SetUiDesignStyle(style, notchWb, snapshot.AdaptiveTint);
                    if (!ReferenceEquals(ExpandedFrostImage.Source, expandedWb))
                    {
                        ExpandedFrostImage.Source = expandedWb;
                    }
                    ExpandedFrostImage.Opacity = isDark ? 0.94 : 0.88;
                    ExpandedFrostBackdropLayer.Visibility = hasImg ? Visibility.Visible : Visibility.Collapsed;
                    ApplyExpandedPanelTheme(isDark, accent, isFrost: hasImg);
                }
                else
                {
                    // バックグラウンド生成中: UI スレッドをブロックせず、完了通知後にフロストへ切替
                    _notchRenderer.SetUiDesignStyle(UiDesignStyle.Default, null, null);
                    ExpandedFrostImage.Source = null;
                    ExpandedFrostBackdropLayer.Visibility = Visibility.Collapsed;
                    ApplyExpandedPanelTheme(isDark, accent, isFrost: false);
                }
            }
            else
            {
                _notchRenderer.SetUiDesignStyle(UiDesignStyle.Default, null, null);
                ExpandedFrostImage.Source = null;
                ExpandedFrostBackdropLayer.Visibility = Visibility.Collapsed;
                ApplyExpandedPanelTheme(isDark, accent, isFrost: false);
            }
        }

        private static Color BlendAccent(Color baseColor, Color accent, double ratio, byte alpha)
        {
            byte r = (byte)Math.Clamp(baseColor.R * (1.0 - ratio) + accent.R * ratio, 0, 255);
            byte g = (byte)Math.Clamp(baseColor.G * (1.0 - ratio) + accent.G * ratio, 0, 255);
            byte b = (byte)Math.Clamp(baseColor.B * (1.0 - ratio) + accent.B * ratio, 0, 255);
            return Color.FromArgb(alpha, r, g, b);
        }

        private void ApplyExpandedPanelTheme(bool isDark, Color accent, bool isFrost)
        {
            var border = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };

            if (isFrost)
            {
                ExpandedBorder.Background = new SolidColorBrush(Colors.Transparent);
                ExpandedBorder.BorderThickness = new Thickness(1);
                if (isDark)
                {
                    border.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF) });
                    border.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF) });
                }
                else
                {
                    border.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(0x64, 0xFF, 0xFF, 0xFF) });
                    border.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(0x2E, 0x0F, 0x17, 0x2A) });
                }
                ExpandedBorder.BorderBrush = border;
                return;
            }

            var bg = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };

            if (isDark)
            {
                bg.GradientStops.Add(new GradientStop { Offset = 0.0, Color = BlendAccent(Color.FromArgb(0xFF, 0x0E, 0x0E, 0x12), accent, 0.08, 0xF6) });
                bg.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(0xF5, 0x14, 0x14, 0x19) });
                border.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF) });
                border.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF) });
            }
            else
            {
                bg.GradientStops.Add(new GradientStop { Offset = 0.0, Color = BlendAccent(Color.FromArgb(0xFF, 0xFC, 0xFC, 0xFE), accent, 0.07, 0xFC) });
                bg.GradientStops.Add(new GradientStop { Offset = 1.0, Color = BlendAccent(Color.FromArgb(0xFF, 0xF3, 0xF4, 0xF7), accent, 0.03, 0xFA) });
                border.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(0x1E, 0x00, 0x00, 0x00) });
                border.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(0x24, 0x00, 0x00, 0x00) });
            }

            ExpandedBorder.BorderThickness = new Thickness(0);
            ExpandedBorder.Background = bg;
            ExpandedBorder.BorderBrush = border;
        }

        public event Action<bool>? ExpandedStateChanged;
        public event Action<bool>? OrientationChanged;
        public event Action<string[]>? FilesDropped;

        public CaiqelleBarWindow()
        {
            this.InitializeComponent();
            this.SystemBackdrop = new WinUIEx.TransparentTintBackdrop(Colors.Transparent);

            _hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);
            _appWindow.IsShownInSwitchers = false;

            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsAlwaysOnTop = true;
            }
            this.IsAlwaysOnTop = true;

            ConfigureFramelessWindow();

            _notchRenderer = new NotchShapeRenderer(NotchBackdropHost);

            if (Application.Current is App app)
            {
                _frostBackdropService = app.Services.GetService(typeof(FrostBackdropService)) as FrostBackdropService;
                if (app.Services.GetService(typeof(ThemeService)) is ThemeService themeService)
                {
                    _themeService = themeService;
                    themeService.RegisterWindow(this, RootGrid);
                    ApplyBarThemeAndFrostVisuals();
                    themeService.AppThemeChanged += OnAppThemeChanged;
                    themeService.ThemeChanged += OnAccentThemeChanged;
                    themeService.UiDesignStyleChanged += OnUiDesignStyleChanged;
                }
                if (_frostBackdropService != null)
                {
                    _frostBackdropService.BackdropChanged += OnFrostBackdropChanged;
                }
                this.Closed += (_, _) =>
                {
                    if (_themeService != null)
                    {
                        _themeService.AppThemeChanged -= OnAppThemeChanged;
                        _themeService.ThemeChanged -= OnAccentThemeChanged;
                        _themeService.UiDesignStyleChanged -= OnUiDesignStyleChanged;
                    }
                    if (_frostBackdropService != null)
                    {
                        _frostBackdropService.BackdropChanged -= OnFrostBackdropChanged;
                    }
                };
            }

            ExpandStoryboard.Completed += (_, _) =>
            {
                if (_isExpanded && !_isClosed)
                {
                    UpdateWindowRegion();
                }
            };

            CollapseStoryboard.Completed += (_, _) =>
            {
                if (!_isExpanded && !_isClosed)
                {
                    ExpandedBorder.IsHitTestVisible = false;
                    ExpandedBorder.Visibility = Visibility.Collapsed;
                    UpdateWindowRegion();
                }
            };

            HideCapsuleStoryboard.Completed += (_, _) =>
            {
                if (_isHiding && !_isClosed)
                {
                    _isHiding = false;
                    _isBarVisible = false;
                    _cursorMonitorFollowTimer?.Stop();
                    CapsuleBorder.Opacity = 0;
                    CapsuleTranslate.X = 0;
                    CapsuleTranslate.Y = 0;
                    CapsuleScale.ScaleX = 1.0;
                    CapsuleScale.ScaleY = 1.0;
                    _appWindow.Hide();
                    // 退場アニメーション完了後にのみ Action オーバーレイと通常カプセル表示を切り戻し、消去中の録音UIチラつきを防ぐ
                    if (!_isActionOverlayVisible)
                    {
                        ActionOverlayRoot.Visibility = Visibility.Collapsed;
                        CapsuleHost.Visibility = Visibility.Visible;
                    }
                }
            };

            ShowCapsuleStoryboard.Completed += (_, _) =>
            {
                if (!_isClosed && !_isHiding)
                {
                    CapsuleTranslate.X = 0;
                    CapsuleTranslate.Y = 0;
                    CapsuleScale.ScaleX = 1.0;
                    CapsuleScale.ScaleY = 1.0;
                    CapsuleBorder.Opacity = 1.0;
                    UpdateWindowRegion();
                    EnsureTopMost();
                }
            };

            this.Closed += (_, _) =>
            {
                _isClosed = true;
                _isBarVisible = false;
                _isActionOverlayVisible = false;
                _actionAutoHideTimer?.Stop();
                _cursorMonitorFollowTimer?.Stop();
                InlineFolderSelector.CancelActiveSelection();
            };

            _actionAutoHideTimer = DispatcherQueue.CreateTimer();
            _actionAutoHideTimer.Interval = TimeSpan.FromSeconds(5);
            _actionAutoHideTimer.Tick += (_, _) =>
            {
                _actionAutoHideTimer.Stop();
                if (!_isPointerInsideCapsule && _isActionOverlayVisible)
                {
                    _actionService?.NotifyPillTimedOut();
                    HideActionOverlay(immediate: false, _hasPrimaryOwnerFunc?.Invoke() == true);
                }
            };

            _cursorMonitorFollowTimer = DispatcherQueue.CreateTimer();
            _cursorMonitorFollowTimer.Interval = TimeSpan.FromMilliseconds(350);
            _cursorMonitorFollowTimer.Tick += (_, _) => FollowCursorMonitorIfNeeded();

            ApplyPosition(_position);
            _appWindow.Hide();
        }

        /// <summary>
        /// カプセル本体と展開パネルのコンテンツを差し替える
        /// </summary>
        public void SetContent(UIElement? capsuleContent, UIElement? expandedContent)
        {
            if (_isClosed) return;
            CapsuleHost.Content = capsuleContent;
            ExpandedHost.Content = expandedContent;
        }

        /// <summary>
        /// カプセルの配置場所を更新し、縦横レイアウト・展開方向・ウィンドウ座標・リージョンを即時再計算する
        /// </summary>
        public void ApplyPosition(CaiqelleBarPosition position)
        {
            if (_isClosed) return;
            _position = position;
            bool isVertical = IsVerticalLayout;

            // アニメーション競合を防ぐため一時停止
            ExpandStoryboard.Stop();
            CollapseStoryboard.Stop();
            ShowCapsuleStoryboard.Stop();
            HideCapsuleStoryboard.Stop();
            CapsuleTranslate.X = 0;
            CapsuleTranslate.Y = 0;
            CapsuleScale.ScaleX = 1.0;
            CapsuleScale.ScaleY = 1.0;

            double scale = GetDpiScale();
            int winW = isVertical ? VerticalModeWindowWidthDip : HorizontalModeWindowWidthDip;
            int winH = isVertical ? VerticalModeWindowHeightDip : HorizontalModeWindowHeightDip;

            // ノッチ本体の縦横サイズ切替（両端の凹カーブ耳分を含めた外形サイズ）
            double outerW = isVertical ? CapsuleShortDip : (CapsuleLongDip + NotchEarRadiusDip * 2.0);
            double outerH = isVertical ? (CapsuleLongDip + NotchEarRadiusDip * 2.0) : CapsuleShortDip;
            CapsuleBorder.Width = outerW;
            CapsuleBorder.Height = outerH;
            CapsuleInnerContent.Width = isVertical ? CapsuleShortDip : CapsuleLongDip;
            CapsuleInnerContent.Height = isVertical ? CapsuleLongDip : CapsuleShortDip;

            var notchPos = position switch
            {
                CaiqelleBarPosition.Bottom => QuickAccessWindowPosition.Bottom,
                CaiqelleBarPosition.Left => QuickAccessWindowPosition.Left,
                CaiqelleBarPosition.Right => QuickAccessWindowPosition.Right,
                _ => QuickAccessWindowPosition.Top
            };
            _notchRenderer.SetHostSize(outerW, outerH);
            _notchRenderer.UpdateOrientation(notchPos, isNotch: true);
            _notchRenderer.UpdateGeometry(
                notchPos,
                isNotch: true,
                offsetX: isVertical ? 0.0 : NotchEarRadiusDip,
                offsetY: isVertical ? NotchEarRadiusDip : 0.0,
                width: isVertical ? CapsuleShortDip : CapsuleLongDip,
                height: isVertical ? CapsuleLongDip : CapsuleShortDip,
                cornerRadius: NotchRadiusDip,
                earRadius: NotchEarRadiusDip);

            double targetExpW = isVertical ? VerticalExpandedWidthDip : HorizontalExpandedWidthDip;
            double targetExpH = isVertical ? VerticalExpandedHeightDip : HorizontalExpandedHeightDip;

            switch (position)
            {
                case CaiqelleBarPosition.Top:
                    CapsuleBorder.HorizontalAlignment = HorizontalAlignment.Center;
                    CapsuleBorder.VerticalAlignment = VerticalAlignment.Top;
                    CapsuleBorder.Margin = new Thickness(0, EdgeGapDip, 0, 0);
                    CapsuleBorder.RenderTransformOrigin = new Point(0.5, 0.0);

                    ExpandedBorder.HorizontalAlignment = HorizontalAlignment.Center;
                    ExpandedBorder.VerticalAlignment = VerticalAlignment.Top;
                    ExpandedBorder.Margin = new Thickness(0, EdgeGapDip + CapsuleShortDip + PanelGapDip, 0, 0);

                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(ShowTranslateAnim, "Y");
                    ShowTranslateAnim.From = -60;
                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(HideTranslateAnim, "Y");
                    HideTranslateAnim.To = -60;
                    break;

                case CaiqelleBarPosition.Bottom:
                    CapsuleBorder.HorizontalAlignment = HorizontalAlignment.Center;
                    CapsuleBorder.VerticalAlignment = VerticalAlignment.Bottom;
                    CapsuleBorder.Margin = new Thickness(0, 0, 0, EdgeGapDip);
                    CapsuleBorder.RenderTransformOrigin = new Point(0.5, 1.0);

                    ExpandedBorder.HorizontalAlignment = HorizontalAlignment.Center;
                    ExpandedBorder.VerticalAlignment = VerticalAlignment.Bottom;
                    ExpandedBorder.Margin = new Thickness(0, 0, 0, EdgeGapDip + CapsuleShortDip + PanelGapDip);

                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(ShowTranslateAnim, "Y");
                    ShowTranslateAnim.From = 60;
                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(HideTranslateAnim, "Y");
                    HideTranslateAnim.To = 60;
                    break;

                case CaiqelleBarPosition.Left:
                    CapsuleBorder.HorizontalAlignment = HorizontalAlignment.Left;
                    CapsuleBorder.VerticalAlignment = VerticalAlignment.Center;
                    CapsuleBorder.Margin = new Thickness(EdgeGapDip, 0, 0, 0);
                    CapsuleBorder.RenderTransformOrigin = new Point(0.0, 0.5);

                    ExpandedBorder.HorizontalAlignment = HorizontalAlignment.Left;
                    ExpandedBorder.VerticalAlignment = VerticalAlignment.Center;
                    ExpandedBorder.Margin = new Thickness(EdgeGapDip + CapsuleShortDip + PanelGapDip, 0, 0, 0);

                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(ShowTranslateAnim, "X");
                    ShowTranslateAnim.From = -60;
                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(HideTranslateAnim, "X");
                    HideTranslateAnim.To = -60;
                    break;

                case CaiqelleBarPosition.Right:
                    CapsuleBorder.HorizontalAlignment = HorizontalAlignment.Right;
                    CapsuleBorder.VerticalAlignment = VerticalAlignment.Center;
                    CapsuleBorder.Margin = new Thickness(0, 0, EdgeGapDip, 0);
                    CapsuleBorder.RenderTransformOrigin = new Point(1.0, 0.5);

                    ExpandedBorder.HorizontalAlignment = HorizontalAlignment.Right;
                    ExpandedBorder.VerticalAlignment = VerticalAlignment.Center;
                    ExpandedBorder.Margin = new Thickness(0, 0, EdgeGapDip + CapsuleShortDip + PanelGapDip, 0);

                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(ShowTranslateAnim, "X");
                    ShowTranslateAnim.From = 60;
                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(HideTranslateAnim, "X");
                    HideTranslateAnim.To = 60;
                    break;
            }

            ActionHorizontalGrid.Visibility = isVertical ? Visibility.Collapsed : Visibility.Visible;
            ActionVerticalGrid.Visibility = isVertical ? Visibility.Visible : Visibility.Collapsed;

            // 縦横配置に応じた異方性スケール比率を設定
            double animScaleX = isVertical ? 0.05 : 0.3;
            double animScaleY = isVertical ? 0.4 : 0.1;
            ShowScaleXAnim.From = animScaleX;
            ShowScaleYAnim.From = animScaleY;
            HideScaleXAnim.To = animScaleX;
            HideScaleYAnim.To = animScaleY;

            // 展開中・折りたたみ中の現在サイズを新しい向きへ即時反映
            if (_isExpanded)
            {
                ExpandedBorder.Visibility = Visibility.Visible;
                ExpandedBorder.Width = targetExpW;
                ExpandedBorder.Height = targetExpH;
                ExpandedBorder.Opacity = 1;
                ExpandedHost.Opacity = 1;
                ExpandedBorder.IsHitTestVisible = true;
            }
            else
            {
                ExpandedBorder.Width = isVertical ? 0 : CapsuleLongDip;
                ExpandedBorder.Height = isVertical ? CapsuleLongDip : 0;
                ExpandedBorder.Opacity = 0;
                ExpandedHost.Opacity = 0;
                ExpandedBorder.IsHitTestVisible = false;
                ExpandedBorder.Visibility = Visibility.Collapsed;
            }

            // リージョンを一旦解除してからウィンドウを移動・リサイズ（古いリージョンによる欠け・ズレを防止）
            SetWindowRgn(_hwnd, IntPtr.Zero, false);

            var targetDisplay = ResolveCursorDisplayArea(out double targetScale);
            if (targetDisplay == null) return;

            MoveWindowToDisplayArea(targetDisplay, position, winW, winH, targetScale);

            OrientationChanged?.Invoke(isVertical);

            // レイアウト確定後にリージョンを再適用
            RootGrid.UpdateLayout();
            UpdateWindowRegion();
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!_isClosed)
                {
                    RootGrid.UpdateLayout();
                    UpdateWindowRegion();
                }
            });
        }

        private DisplayArea? ResolveCursorDisplayArea(out double dpiScale)
        {
            if (NativeMethods.GetCursorPos(out var cursorPos))
            {
                dpiScale = NativeMethods.GetDpiScaleForPoint(cursorPos.X, cursorPos.Y, _hwnd);
                var area = DisplayArea.GetFromPoint(
                    new PointInt32(cursorPos.X, cursorPos.Y),
                    DisplayAreaFallback.Primary);
                if (area != null)
                {
                    return area;
                }
            }

            dpiScale = GetDpiScale();
            return DisplayArea.Primary;
        }

        private void MoveWindowToDisplayArea(DisplayArea displayArea, CaiqelleBarPosition position, int winW, int winH, double scale)
        {
            var workArea = displayArea.WorkArea;
            int physW = (int)Math.Round(winW * scale);
            int physH = (int)Math.Round(winH * scale);
            (int x, int y) = ComputeAlignedWindowOrigin(workArea, position, physW, physH);

            _appWindow.MoveAndResize(new RectInt32(x, y, physW, physH));
            _currentDisplayId = displayArea.DisplayId.Value;

            // 異種 DPI モニター間移動後に確定した DPI スケールを再検証し、サイズと端揃えを補正する
            double actualScale = GetDpiScale();
            if (Math.Abs(actualScale - scale) > 0.01)
            {
                physW = (int)Math.Round(winW * actualScale);
                physH = (int)Math.Round(winH * actualScale);
                (x, y) = ComputeAlignedWindowOrigin(workArea, position, physW, physH);
                _appWindow.MoveAndResize(new RectInt32(x, y, physW, physH));
            }
        }

        private static (int X, int Y) ComputeAlignedWindowOrigin(RectInt32 workArea, CaiqelleBarPosition position, int physW, int physH)
        {
            int x = workArea.X + (workArea.Width - physW) / 2;
            int y = workArea.Y + (workArea.Height - physH) / 2;

            switch (position)
            {
                case CaiqelleBarPosition.Top:
                    y = workArea.Y;
                    break;
                case CaiqelleBarPosition.Bottom:
                    y = workArea.Y + workArea.Height - physH;
                    break;
                case CaiqelleBarPosition.Left:
                    x = workArea.X;
                    break;
                case CaiqelleBarPosition.Right:
                    x = workArea.X + workArea.Width - physW;
                    break;
            }

            return (x, y);
        }

        private void FollowCursorMonitorIfNeeded()
        {
            if (_isClosed || !_isBarVisible || _isHiding || _isPointerInsideCapsule || IsInlineFolderSelectionActive)
            {
                return;
            }

            var targetDisplay = ResolveCursorDisplayArea(out double targetScale);
            if (targetDisplay == null || targetDisplay.DisplayId.Value == _currentDisplayId)
            {
                return;
            }

            bool isVertical = IsVerticalLayout;
            int winW = isVertical ? VerticalModeWindowWidthDip : HorizontalModeWindowWidthDip;
            int winH = isVertical ? VerticalModeWindowHeightDip : HorizontalModeWindowHeightDip;

            SetWindowRgn(_hwnd, IntPtr.Zero, false);
            MoveWindowToDisplayArea(targetDisplay, _position, winW, winH, targetScale);
            EnsureTopMost();
            RootGrid.UpdateLayout();
            UpdateWindowRegion();
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!_isClosed && _isBarVisible && !_isHiding)
                {
                    RootGrid.UpdateLayout();
                    UpdateWindowRegion();
                }
            });
        }

        public void ShowBar()
        {
            if (_isClosed) return;
            _isHiding = false;
            if (_themeService?.IsFrostActive == true)
            {
                _frostBackdropService?.CheckWallpaperChangedAsync();
            }
            ApplyPosition(_position);

            // スライド・バウンド中のクリップ欠けを防ぐため、アニメーション完了までリージョンを一時解除する
            SetWindowRgn(_hwnd, IntPtr.Zero, false);

            if (!_isBarVisible)
            {
                _isBarVisible = true;
                _appWindow.Show(false);
                EnsureTopMost();
                HideCapsuleStoryboard.Stop();
                ShowCapsuleStoryboard.Stop();
                ShowCapsuleStoryboard.Begin();
            }
            else
            {
                EnsureTopMost();
                HideCapsuleStoryboard.Stop();
                ShowCapsuleStoryboard.Stop();
                ShowCapsuleStoryboard.Begin();
            }

            _cursorMonitorFollowTimer.Start();
        }

        public void HideBar()
        {
            if (_isClosed || !_isBarVisible) return;
            _cursorMonitorFollowTimer.Stop();

            if (_isExpanded)
            {
                _isExpanded = false;
                SetActivateable(false);
                ExpandStoryboard.Stop();
                CollapseStoryboard.Stop();
                ExpandedBorder.Opacity = 0;
                ExpandedHost.Opacity = 0;
                ExpandedBorder.IsHitTestVisible = false;
                ExpandedBorder.Visibility = Visibility.Collapsed;
                ExpandedStateChanged?.Invoke(false);
            }

            // 画面端への吸い込みアニメーションがクリップされないようリージョンを解除する
            SetWindowRgn(_hwnd, IntPtr.Zero, false);

            _isHiding = true;
            ShowCapsuleStoryboard.Stop();
            HideCapsuleStoryboard.Stop();
            HideCapsuleStoryboard.Begin();
        }

        public void ToggleExpand()
        {
            SetExpanded(!_isExpanded);
        }

        public void SetExpanded(bool expanded)
        {
            if (_isClosed || _isExpanded == expanded) return;
            _isExpanded = expanded;

            SetActivateable(_isExpanded);

            bool isVertical = IsVerticalLayout;

            if (_isExpanded)
            {
                ExpandedBorder.Visibility = Visibility.Visible;
                ExpandedBorder.IsHitTestVisible = true;
                CollapseStoryboard.Stop();
                ExpandWidthAnim.To = isVertical ? VerticalExpandedWidthDip : HorizontalExpandedWidthDip;
                ExpandHeightAnim.To = isVertical ? VerticalExpandedHeightDip : HorizontalExpandedHeightDip;
                ExpandStoryboard.Begin();
            }
            else
            {
                ExpandStoryboard.Stop();
                CollapseWidthAnim.To = isVertical ? 0 : CapsuleLongDip;
                CollapseHeightAnim.To = isVertical ? CapsuleLongDip : 0;
                CollapseStoryboard.Begin();
            }

            UpdateWindowRegion();
            ExpandedStateChanged?.Invoke(_isExpanded);
        }

        /// <summary>
        /// ノッチ展開パネル内で音声保存先フォルダ選択をインライン実行する
        /// </summary>
        private int _inlineFolderGeneration;

        public async Task<(bool Confirmed, string FolderPath, string BaseName)> ShowInlineAudioFolderSelectionAsync(Func<bool> hasPrimaryOwnerFunc)
        {
            if (_isClosed) return (false, string.Empty, string.Empty);

            int gen = ++_inlineFolderGeneration;
            bool wasVisible = _isBarVisible && !_isHiding;
            bool wasExpanded = _isExpanded;

            if (!wasVisible)
            {
                ShowBar();
            }

            InlineFolderSelector.ReloadMappings();
            ExpandedHost.Visibility = Visibility.Collapsed;
            InlineFolderSelector.Visibility = Visibility.Visible;

            if (!_isExpanded)
            {
                SetExpanded(true);
            }

            ActivateForTextInput();
            RootGrid.Focus(FocusState.Programmatic);
            InlineFolderSelector.FocusInitial();
            // 展開レイアウト確定後にも再度ウィンドウアクティブ化とフォーカス定着を行う
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!_isClosed && gen == _inlineFolderGeneration && InlineFolderSelector.IsSelectionActive)
                {
                    ActivateForTextInput();
                    InlineFolderSelector.FocusInitial();
                }
            });

            try
            {
                return await InlineFolderSelector.BeginAudioSelectionAsync();
            }
            finally
            {
                if (!_isClosed && gen == _inlineFolderGeneration)
                {
                    InlineFolderSelector.Visibility = Visibility.Collapsed;
                    ExpandedHost.Visibility = Visibility.Visible;

                    bool stillHasOwner = hasPrimaryOwnerFunc();
                    if (!stillHasOwner && !_isActionOverlayVisible)
                    {
                        HideBar();
                    }
                    else if (!wasExpanded)
                    {
                        SetExpanded(false);
                    }
                }
            }
        }

        public bool CancelInlineFolderSelection()
        {
            if (_isClosed || !InlineFolderSelector.IsSelectionActive) return false;
            InlineFolderSelector.CancelActiveSelection();
            return true;
        }

        /// <summary>
        /// Action 自動入力の確認オーバーレイをノッチ上に表示する（対象アプリのフォーカスは奪わない）
        /// </summary>
        public void ShowActionOverlay(
            ActionDetectionContext context,
            ActionService actionService,
            HookService? hookService,
            Func<bool> hasPrimaryOwnerFunc)
        {
            if (_isClosed) return;

            _currentActionContext = context;
            _actionService = actionService;
            _actionHookService = hookService;
            _hasPrimaryOwnerFunc = hasPrimaryOwnerFunc;

            ActionSummaryTextH.Text = context.EffectiveSummaryTextH;
            ActionSummaryTextV.Text = context.EffectiveSummaryTextV;

            string primaryText = context.EffectivePrimaryButtonText;
            ActionPrimaryButtonH.Content = primaryText;
            ActionPrimaryButtonV.Content = primaryText.Length > 0 ? primaryText[..1] : "実";
            Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(ActionPrimaryButtonV, primaryText);

            string? secondaryText = context.EffectiveSecondaryButtonText;
            bool hasSecondary = !string.IsNullOrWhiteSpace(secondaryText);
            ActionSecondaryButtonH.Visibility = hasSecondary ? Visibility.Visible : Visibility.Collapsed;
            ActionSecondaryButtonV.Visibility = hasSecondary ? Visibility.Visible : Visibility.Collapsed;
            if (hasSecondary)
            {
                ActionSecondaryButtonH.Content = secondaryText;
                ActionSecondaryButtonV.Content = secondaryText![..1];
                Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(ActionSecondaryButtonV, secondaryText);
            }

            _isActionOverlayVisible = true;
            CapsuleHost.Visibility = Visibility.Collapsed;
            ActionOverlayRoot.Visibility = Visibility.Visible;

            if (_actionHookService != null) _actionHookService.IsActionPillActive = true;

            if (!_isExpanded)
            {
                SetActivateable(false);
            }

            if (!_isBarVisible || _isHiding)
            {
                ShowBar();
            }
            else
            {
                FollowCursorMonitorIfNeeded();
                EnsureTopMost();
                UpdateWindowRegion();
                _cursorMonitorFollowTimer.Start();
            }

            _actionAutoHideTimer.Stop();
            _actionAutoHideTimer.Start();
        }

        public void HideActionOverlay(bool immediate, bool hasPrimaryOwner)
        {
            if (_isClosed) return;
            if (_actionHookService != null) _actionHookService.IsActionPillActive = false;
            _actionAutoHideTimer.Stop();

            if (!_isActionOverlayVisible) return;
            _isActionOverlayVisible = false;
            _currentActionContext = null;

            if (!hasPrimaryOwner && !IsInlineFolderSelectionActive)
            {
                if (immediate)
                {
                    _isHiding = false;
                    _isBarVisible = false;
                    _cursorMonitorFollowTimer.Stop();
                    ShowCapsuleStoryboard.Stop();
                    HideCapsuleStoryboard.Stop();
                    _appWindow.Hide();
                    ActionOverlayRoot.Visibility = Visibility.Collapsed;
                    CapsuleHost.Visibility = Visibility.Visible;
                }
                else
                {
                    // 退場アニメーション完了後に切り戻すため、ここでは ActionOverlayRoot を表示したまま HideBar() する
                    HideBar();
                }
            }
            else
            {
                ActionOverlayRoot.Visibility = Visibility.Collapsed;
                CapsuleHost.Visibility = Visibility.Visible;
                UpdateWindowRegion();
            }
        }

        public void TriggerActionApply()
        {
            if (_isClosed || !_isActionOverlayVisible || _currentActionContext == null) return;
            ActionApplyButton_Click(this, new RoutedEventArgs());
        }

        public void TriggerActionDismiss()
        {
            if (_isClosed || !_isActionOverlayVisible) return;
            ActionDismissButton_Click(this, new RoutedEventArgs());
        }

        private async void ActionApplyButton_Click(object sender, RoutedEventArgs e)
        {
            await ExecuteCurrentActionAsync(isSecondary: false);
        }

        private async void ActionSecondaryButton_Click(object sender, RoutedEventArgs e)
        {
            await ExecuteCurrentActionAsync(isSecondary: true);
        }

        private async Task ExecuteCurrentActionAsync(bool isSecondary)
        {
            try
            {
                var ctx = _currentActionContext;
                var svc = _actionService;
                bool hasOwner = _hasPrimaryOwnerFunc?.Invoke() == true;
                HideActionOverlay(immediate: true, hasPrimaryOwner: hasOwner);
                if (ctx != null && svc != null)
                {
                    await svc.ExecuteActionAsync(ctx, isSecondary);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[CaiqelleBarWindow] ActionExecute error: {ex.Message}");
            }
        }

        private void ActionDismissButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentActionContext != null)
            {
                _actionService?.MarkContextCompleted(_currentActionContext.WindowHwnd, _currentActionContext.WindowTitle);
            }
            bool hasOwner = _hasPrimaryOwnerFunc?.Invoke() == true;
            HideActionOverlay(immediate: false, hasPrimaryOwner: hasOwner);
        }

        private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (InlineFolderSelector.IsSelectionActive && InlineFolderSelector.HandleHostKeyDown(e.Key, e.OriginalSource))
            {
                e.Handled = true;
            }
        }

        private void RootGrid_CharacterReceived(UIElement sender, CharacterReceivedRoutedEventArgs e)
        {
            if (InlineFolderSelector.IsSelectionActive && InlineFolderSelector.HandleHostCharacterReceived((char)e.Character, e.OriginalSource))
            {
                e.Handled = true;
            }
        }

        private void CapsuleBorder_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _isPointerInsideCapsule = true;
            if (_isActionOverlayVisible)
            {
                _actionAutoHideTimer.Stop();
            }
            HoverOffStoryboard.Stop();
            HoverOnStoryboard.Begin();
        }

        private void CapsuleBorder_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            _isPointerInsideCapsule = false;
            if (_isActionOverlayVisible && _isBarVisible && !_isHiding)
            {
                _actionAutoHideTimer.Start();
            }
            HoverOnStoryboard.Stop();
            HoverOffStoryboard.Begin();
        }

        private void OnLayoutRegionChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateWindowRegion();
        }

        private void OnSurfaceDragOver(object sender, DragEventArgs e)
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
                e.DragUIOverride.Caption = "ドロップして処理";
                e.DragUIOverride.IsCaptionVisible = true;
            }
            else
            {
                e.AcceptedOperation = DataPackageOperation.None;
            }
        }

        private async void OnSurfaceDrop(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            try
            {
                var items = await e.DataView.GetStorageItemsAsync();
                var paths = new List<string>();
                foreach (var item in items)
                {
                    if (item is StorageFile file && !string.IsNullOrWhiteSpace(file.Path))
                    {
                        paths.Add(file.Path);
                    }
                }

                if (paths.Count > 0)
                {
                    FilesDropped?.Invoke(paths.ToArray());
                }
            }
            catch
            {
            }
        }

        private void ConfigureFramelessWindow()
        {
            int dwnNcrpDisabled = 1;
            DwmSetWindowAttribute(_hwnd, 2, ref dwnNcrpDisabled, sizeof(int));

            int doNotRound = 1;
            DwmSetWindowAttribute(_hwnd, 33, ref doNotRound, sizeof(int));

            int borderNone = -2;
            DwmSetWindowAttribute(_hwnd, 34, ref borderNone, sizeof(int));

            const int GWL_EXSTYLE = -20;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            const int WS_EX_NOACTIVATE = 0x08000000;
            const int WS_EX_TOPMOST = 0x00000008;

            int exStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST);

            NativeMethods.RemoveWindowBorder(_hwnd);
            const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
            SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE);
        }

        private void EnsureTopMost()
        {
            const uint SWP_NOMOVE = 0x0002;
            const uint SWP_NOSIZE = 0x0001;
            const uint SWP_NOACTIVATE = 0x0010;
            SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        private void UpdateWindowRegion()
        {
            if (_isClosed || RootGrid == null) return;
            try
            {
                double scale = GetDpiScale();
                int pad = (int)Math.Ceiling(4 * scale);
                IntPtr combinedRgn = IntPtr.Zero;

                if (CapsuleBorder.ActualWidth > 1 && CapsuleBorder.ActualHeight > 1)
                {
                    var pt = CapsuleBorder.TransformToVisual(RootGrid).TransformPoint(new Point(0, 0));
                    int left = Math.Max(0, (int)Math.Floor(pt.X * scale) - pad);
                    int top = Math.Max(0, (int)Math.Floor(pt.Y * scale) - pad);
                    int right = (int)Math.Ceiling((pt.X + CapsuleBorder.ActualWidth) * scale) + pad;
                    int bottom = (int)Math.Ceiling((pt.Y + CapsuleBorder.ActualHeight) * scale) + pad;
                    combinedRgn = CreateRectRgn(left, top, right, bottom);
                }

                if (_isExpanded && ExpandedBorder.ActualWidth > 1 && ExpandedBorder.ActualHeight > 1)
                {
                    var pt = ExpandedBorder.TransformToVisual(RootGrid).TransformPoint(new Point(0, 0));
                    int left = Math.Max(0, (int)Math.Floor(pt.X * scale) - pad);
                    int top = Math.Max(0, (int)Math.Floor(pt.Y * scale) - pad);
                    int right = (int)Math.Ceiling((pt.X + ExpandedBorder.ActualWidth) * scale) + pad;
                    int bottom = (int)Math.Ceiling((pt.Y + ExpandedBorder.ActualHeight) * scale) + pad;
                    IntPtr expRgn = CreateRectRgn(left, top, right, bottom);

                    if (combinedRgn != IntPtr.Zero)
                    {
                        CombineRgn(combinedRgn, combinedRgn, expRgn, 2); // RGN_OR
                        DeleteObject(expRgn);
                    }
                    else
                    {
                        combinedRgn = expRgn;
                    }
                }

                if (combinedRgn != IntPtr.Zero)
                {
                    if (SetWindowRgn(_hwnd, combinedRgn, true) == 0)
                    {
                        DeleteObject(combinedRgn);
                    }
                }
            }
            catch
            {
            }
        }

        private double GetDpiScale()
        {
            uint dpi = GetDpiForWindow(_hwnd);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint dwAffinity);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);

        [DllImport("gdi32.dll")]
        private static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
    }
}