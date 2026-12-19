using Caiqelle.Services;
using Caiqelle.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Caiqelle.Views
{
    public sealed partial class FloatingWindow : Window
    {
        public FloatingViewModel ViewModel { get; }

        private readonly IntPtr _hwnd;
        private readonly AppWindow _appWindow;
        private readonly Microsoft.UI.Composition.Compositor _compositor;
        private readonly Microsoft.UI.Composition.Visual _contentVisual;
        private readonly Microsoft.UI.Composition.SpringVector3NaturalMotionAnimation _showScaleAnim;
        private readonly Microsoft.UI.Composition.Vector3KeyFrameAnimation _showTranslationAnim;
        private readonly Microsoft.UI.Composition.ScalarKeyFrameAnimation _showOpacityAnim;
        private readonly Microsoft.UI.Composition.Vector3KeyFrameAnimation _hideScaleAnim;
        private readonly Microsoft.UI.Composition.Vector3KeyFrameAnimation _hideTranslationAnim;
        private readonly Microsoft.UI.Composition.ScalarKeyFrameAnimation _hideOpacityAnim;

        private int _lastTargetWidth = -1;
        private int _lastTargetHeight = -1;
        private int _lastX = int.MinValue;
        private int _lastY = int.MinValue;
        private bool _isLoaded = false;
        private int _animGeneration = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        public FloatingWindow()
        {
            var app = (App)Application.Current;
            ViewModel = app.Services.GetRequiredService<FloatingViewModel>();
            ViewModel.RequestHideWindow = HideWindow;
            ViewModel.GetCaptureManager = () => ((App)Application.Current).CaptureManager;

            this.InitializeComponent();

            // Fluent 2 準拠の DesktopAcrylicBackdrop を適用しテーマに同期
            this.SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
            if (((App)Application.Current).Services.GetService(typeof(Services.ThemeService)) is Services.ThemeService themeService)
            {
                themeService.RegisterWindow(this, RootGrid);
            }

            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            Microsoft.UI.WindowId windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);
            _appWindow.IsShownInSwitchers = false;

            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsResizable = false;
                presenter.IsAlwaysOnTop = true;
            }

            // Windows 11 標準の角丸を適用し Acrylic ウィンドウとして表示
            int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
            int DWMWCP_ROUND = 2;
            NativeMethods.DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref DWMWCP_ROUND, sizeof(int));

            // フレームをクライアント領域に拡張して AcrylicBackdrop を全面表示
            var margins = new NativeMethods.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            NativeMethods.DwmExtendFrameIntoClientArea(_hwnd, ref margins);

            NativeMethods.RemoveWindowBorder(_hwnd);

            // OS レベルでキャプチャ対象から除外し、非表示待機なしでの即時キャプチャを可能にする
            const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
            SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE);

            // Composition アニメーションを事前構築してキャッシュ（バウンド出現＋加速縮小非表示）
            ElementCompositionPreview.SetIsTranslationEnabled(ContentBorder, true);
            _compositor = ElementCompositionPreview.GetElementVisual(this.RootGrid).Compositor;
            _contentVisual = ElementCompositionPreview.GetElementVisual(ContentBorder);
            _contentVisual.CenterPoint = new Vector3(290, 184, 0);

            var appearEase = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var hideEase = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.55f, 0.0f), new Vector2(1.0f, 0.45f));

            _showScaleAnim = _compositor.CreateSpringVector3Animation();
            _showScaleAnim.Target = "Scale";
            _showScaleAnim.InitialValue = new Vector3(0.90f, 0.90f, 1.0f);
            _showScaleAnim.FinalValue = new Vector3(1.0f, 1.0f, 1.0f);
            _showScaleAnim.DampingRatio = 0.82f;
            _showScaleAnim.Period = TimeSpan.FromMilliseconds(30);

            _showTranslationAnim = _compositor.CreateVector3KeyFrameAnimation();
            _showTranslationAnim.Target = "Translation";
            _showTranslationAnim.InsertKeyFrame(0.0f, new Vector3(0.0f, 12.0f, 0.0f));
            _showTranslationAnim.InsertKeyFrame(1.0f, Vector3.Zero, appearEase);
            _showTranslationAnim.Duration = TimeSpan.FromMilliseconds(240);

            _showOpacityAnim = _compositor.CreateScalarKeyFrameAnimation();
            _showOpacityAnim.Target = "Opacity";
            _showOpacityAnim.InsertKeyFrame(0.0f, 0.0f);
            _showOpacityAnim.InsertKeyFrame(1.0f, 1.0f);
            _showOpacityAnim.Duration = TimeSpan.FromMilliseconds(140);

            _hideScaleAnim = _compositor.CreateVector3KeyFrameAnimation();
            _hideScaleAnim.Target = "Scale";
            _hideScaleAnim.InsertKeyFrame(1.0f, new Vector3(0.90f, 0.90f, 1.0f), hideEase);
            _hideScaleAnim.Duration = TimeSpan.FromMilliseconds(180);

            _hideTranslationAnim = _compositor.CreateVector3KeyFrameAnimation();
            _hideTranslationAnim.Target = "Translation";
            _hideTranslationAnim.InsertKeyFrame(1.0f, new Vector3(0.0f, 10.0f, 0.0f), hideEase);
            _hideTranslationAnim.Duration = TimeSpan.FromMilliseconds(180);

            _hideOpacityAnim = _compositor.CreateScalarKeyFrameAnimation();
            _hideOpacityAnim.Target = "Opacity";
            _hideOpacityAnim.InsertKeyFrame(1.0f, 0.0f, hideEase);
            _hideOpacityAnim.Duration = TimeSpan.FromMilliseconds(150);

            UpdatePositionAndSize();
        }

        private void UpdatePositionAndSize()
        {
            GetCursorPos(out POINT cursorPos);
            double dpiScale = NativeMethods.GetDpiScaleForPoint(cursorPos.X, cursorPos.Y, _hwnd);
            int targetWidth = (int)Math.Round(580 * dpiScale);
            int targetHeight = (int)Math.Round(368 * dpiScale);
            if (targetWidth != _lastTargetWidth || targetHeight != _lastTargetHeight)
            {
                _appWindow.Resize(new Windows.Graphics.SizeInt32(targetWidth, targetHeight));
                _lastTargetWidth = targetWidth;
                _lastTargetHeight = targetHeight;
            }

            var displayArea = DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32(cursorPos.X, cursorPos.Y), DisplayAreaFallback.Primary);
            if (displayArea != null)
            {
                var workArea = displayArea.WorkArea;
                int x = workArea.X + (workArea.Width - targetWidth) / 2;
                int y = workArea.Y + (workArea.Height - targetHeight) / 2;
                if (x != _lastX || y != _lastY)
                {
                    _appWindow.Move(new Windows.Graphics.PointInt32(x, y));
                    _lastX = x;
                    _lastY = y;
                }
            }
        }

        private void RootGrid_Loaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = true;
            ContentBorder.Opacity = 1;
        }

        public void CloseWithAnimation()
        {
            if (!_appWindow.IsVisible) return;
            int gen = ++_animGeneration;
            var batch = _compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            _contentVisual.StartAnimation("Scale", _hideScaleAnim);
            _contentVisual.StartAnimation("Translation", _hideTranslationAnim);
            _contentVisual.StartAnimation("Opacity", _hideOpacityAnim);
            batch.End();

            batch.Completed += (s, e) =>
            {
                if (_animGeneration == gen)
                {
                    HideWindow();
                }
            };
        }

        public void HideInstantlyAndClose()
        {
            _animGeneration++;
            HideWindow();
        }

        public void HideWindow()
        {
            _appWindow.Hide();

            var app = (App)Application.Current;
            var hook = app.Services.GetRequiredService<HookService>();
            hook.IsFloatingUiActive = false;
        }

        public bool IsWindowVisible => _appWindow.IsVisible;

        private void ForceForegroundWindow()
        {
            IntPtr fgHwnd = GetForegroundWindow();
            uint curThreadId = GetCurrentThreadId();
            uint fgThreadId = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, IntPtr.Zero) : 0;

            bool attached = false;
            if (fgThreadId != 0 && fgThreadId != curThreadId)
            {
                attached = AttachThreadInput(curThreadId, fgThreadId, true);
            }

            try
            {
                // 最前面 Z オーダーを強制再適用し、バックグラウンドからの起動でも確実に前面表示・フォーカス取得させる
                ShowWindow(_hwnd, 5 /* SW_SHOW */);
                SetWindowPos(_hwnd, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0,
                    0x0001 /* SWP_NOMOVE */ | 0x0002 /* SWP_NOSIZE */ | 0x0040 /* SWP_SHOWWINDOW */);
                BringWindowToTop(_hwnd);
                SetForegroundWindow(_hwnd);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(curThreadId, fgThreadId, false);
                }
            }
        }

        public void ShowAnimated()
        {
            _animGeneration++;
            if (_appWindow.IsVisible)
            {
                // 既に表示中の場合は連打による再アニメーション・再表示を防ぐ
                ForceForegroundWindow();
                this.Activate();
                return;
            }

            UpdatePositionAndSize();

            // 前回のフェードアウトで Visual.Opacity が 0 のままの場合に備えて即時リセット＆アニメーション開始
            ContentBorder.Opacity = 1;
            _appWindow.Show();
            ForceForegroundWindow();
            this.Activate();

            if (!_isLoaded) _isLoaded = true;
            _contentVisual.StartAnimation("Scale", _showScaleAnim);
            _contentVisual.StartAnimation("Translation", _showTranslationAnim);
            _contentVisual.StartAnimation("Opacity", _showOpacityAnim);
        }

        private void RootGrid_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            // Win+Shift+S 等の修飾キー付きショートカットで 1 キーアクセラレータ（S＝Sticky Text 等）が誤発火しないよう除外する
            bool hasModifier =
                IsVirtualKeyDown(Windows.System.VirtualKey.Control) ||
                IsVirtualKeyDown(Windows.System.VirtualKey.Shift) ||
                IsVirtualKeyDown(Windows.System.VirtualKey.Menu) ||
                IsVirtualKeyDown(Windows.System.VirtualKey.LeftWindows) ||
                IsVirtualKeyDown(Windows.System.VirtualKey.RightWindows);
            if (hasModifier) return;

            switch (e.Key)
            {
                case Windows.System.VirtualKey.C:
                    ViewModel.CaptureRegionCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.W:
                    ViewModel.CaptureWindowCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.F:
                    ViewModel.CaptureFullscreenCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.P:
                    ViewModel.CapturePinCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.L:
                    ViewModel.CaptureLivePinCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.E:
                    ViewModel.CaptureOcrCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.R:
                    ViewModel.OpenRewindCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.A:
                    ViewModel.OpenAudioRewindCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.T:
                    ViewModel.OpenTranslationCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.V:
                    ViewModel.OpenScreenRecordingCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.Escape:
                    ViewModel.HideCommand.Execute(null);
                    e.Handled = true;
                    break;
            }
        }

        private static bool IsVirtualKeyDown(Windows.System.VirtualKey key)
        {
            var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key);
            return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
        }

        private void Card_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerEnteredScale(sender, e);

        private void Card_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerExitedScale(sender, e);

        private void Card_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerPressedScale(sender, e);

        private void Card_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerReleasedScale(sender, e);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    }
}
