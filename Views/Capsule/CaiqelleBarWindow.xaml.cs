using Caiqelle.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage;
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

        private const double EdgeGapDip = 8;
        private const double PanelGapDip = 8;

        private readonly IntPtr _hwnd;
        private readonly AppWindow _appWindow;
        private CaiqelleBarPosition _position = CaiqelleBarPosition.Top;
        private bool _isExpanded;
        private bool _isBarVisible;
        private bool _isHiding;
        private bool _isClosed;

        public IntPtr WindowHandle => _hwnd;
        public bool IsExpanded => _isExpanded;
        public bool IsBarVisible => _isBarVisible && !_isClosed;
        public bool IsVerticalLayout => _position == CaiqelleBarPosition.Left || _position == CaiqelleBarPosition.Right;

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
                    CapsuleBorder.Opacity = 0;
                    CapsuleTranslate.X = 0;
                    CapsuleTranslate.Y = 0;
                    CapsuleScale.ScaleX = 1.0;
                    CapsuleScale.ScaleY = 1.0;
                    _appWindow.Hide();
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
            };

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

            // カプセル本体の縦横サイズ切替
            CapsuleBorder.Width = isVertical ? CapsuleShortDip : CapsuleLongDip;
            CapsuleBorder.Height = isVertical ? CapsuleLongDip : CapsuleShortDip;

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
                    ShowTranslateAnim.From = -75;
                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(HideTranslateAnim, "Y");
                    HideTranslateAnim.To = -75;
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
                    ShowTranslateAnim.From = 75;
                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(HideTranslateAnim, "Y");
                    HideTranslateAnim.To = 75;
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
                    ShowTranslateAnim.From = -75;
                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(HideTranslateAnim, "X");
                    HideTranslateAnim.To = -75;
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
                    ShowTranslateAnim.From = 75;
                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(HideTranslateAnim, "X");
                    HideTranslateAnim.To = 75;
                    break;
            }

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

            int physW = (int)Math.Round(winW * scale);
            int physH = (int)Math.Round(winH * scale);

            var workArea = DisplayArea.Primary.WorkArea;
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

            _appWindow.MoveAndResize(new RectInt32(x, y, physW, physH));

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

        public void ShowBar()
        {
            if (_isClosed) return;
            _isHiding = false;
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
        }

        public void HideBar()
        {
            if (_isClosed || !_isBarVisible) return;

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

        private void CapsuleBorder_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            HoverOffStoryboard.Stop();
            HoverOnStoryboard.Begin();
        }

        private void CapsuleBorder_PointerExited(object sender, PointerRoutedEventArgs e)
        {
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