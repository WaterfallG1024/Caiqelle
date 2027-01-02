using Caiqelle.Services;
using Caiqelle.Services.Rendering;
using Caiqelle.ViewModels;
using Caiqelle.Views;
using Caiqelle.Views.Controls;
using Caiqelle.Views.Motion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;
using WinUIEx;

namespace Caiqelle
{
    public enum MainHubMode
    {
        Launcher,
        Management,
        FolderSelection
    }

    public sealed partial class MainWindow : WindowEx
    {
        private const float LauncherWidthDip = 580f;
        private const float LauncherHeightDip = 412f;
        private const float LauncherOneStatusRowExtraDip = 64f;
        private const float LauncherTwoStatusRowsExtraDip = 116f;
        private const float ManagementWidthDip = 580f;
        private const float ManagementHeightDip = 670f;
        private const float FolderWidthDip = 406f;
        private const float FolderHeightDip = 472f;
        private const float DefaultCornerRadiusDip = 18f;

        public FloatingViewModel ViewModel { get; }
        public MainHubMode CurrentMode { get; private set; } = MainHubMode.Launcher;

        private readonly IntPtr _hwnd;
        private readonly AppWindow _appWindow;
        private readonly MorphShellController _morphController;
        private readonly ThemeService? _themeService;
        private readonly FrostBackdropService? _frostBackdropService;
        private Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap? _frostBitmap;
        private long _frostBitmapVersion = -1;

        private FolderSelectionControl? _hubFolderSelector;
        private ManagementHubControl? _hubManagementView;

        private bool _isSyncingTabBar = false;
        private bool _isSwitchingMode = false;
        private bool _isHidingAnimated = false;
        private int _folderSelectionGeneration = 0;
        private double _currentDpiScale = 1.0;

        public bool IsWindowVisible => _appWindow.IsVisible && !_isHidingAnimated;

        public MainWindow()
        {
            var app = (App)Application.Current;
            ViewModel = app.Services.GetRequiredService<FloatingViewModel>();
            ViewModel.RequestHideWindow = HideWindow;
            ViewModel.GetCaptureManager = () => ((App)Application.Current).CaptureManager;

            this.InitializeComponent();
            this.SystemBackdrop = new WinUIEx.TransparentTintBackdrop(Colors.Transparent);

            if (app.Services.GetService(typeof(ThemeService)) is ThemeService themeService)
            {
                _themeService = themeService;
                themeService.RegisterWindow(this, RootGrid);
            }
            _frostBackdropService = app.Services.GetService(typeof(FrostBackdropService)) as FrostBackdropService;

            _hwnd = WindowNative.GetWindowHandle(this);
            WindowId windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);
            _appWindow.IsShownInSwitchers = false;

            string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Caiqelle.ico");
            if (System.IO.File.Exists(iconPath))
            {
                try { _appWindow.SetIcon(iconPath); } catch { }
            }

            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsResizable = false;
                presenter.IsAlwaysOnTop = true;
            }
            this.IsAlwaysOnTop = true;

            ConfigureFramelessTransparentHost();

            _morphController = new MorphShellController(ShellRoot, NotchBackdropHost, ContentClipHost);
            _morphController.GeometrySettled += (rect, cornerRadius) => ApplyWindowRegion(rect, cornerRadius);

            var pos = app.Services.GetRequiredService<SettingsManager>().QuickAccessPosition;
            _morphController.SetTheme(
                _themeService?.IsDarkActive ?? true,
                _themeService != null ? ThemeService.GetAccentColor(_themeService.CurrentTheme) : null);
            ApplyUiDesignStyleVisuals();
            _morphController.SetPosition(pos, immediate: true);
            _morphController.ApplyGeometryImmediate(LauncherWidthDip, GetLauncherTargetHeight(), DefaultCornerRadiusDip);

            if (_themeService != null)
            {
                _themeService.AppThemeChanged += OnAppThemeChanged;
                _themeService.ThemeChanged += OnAccentThemeChanged;
                _themeService.UiDesignStyleChanged += OnUiDesignStyleChanged;
            }
            if (_frostBackdropService != null)
            {
                _frostBackdropService.BackdropChanged += OnFrostBackdropChanged;
            }
            ViewModel.StatusLayoutChanged += OnLauncherStatusLayoutChanged;
            this.Closed += MainWindow_Closed;
            this.Activated += MainWindow_Activated;

            PositionHostWindow(useCursorMonitor: true);
        }

        private void ConfigureFramelessTransparentHost()
        {
            // 外側の透明ウィンドウ枠・影・DWM非クライアント領域を完全に除去
            int DWMWA_NCRENDERING_POLICY = 2;
            int DWMNCRP_DISABLED = 1;
            NativeMethods.DwmSetWindowAttribute(_hwnd, DWMWA_NCRENDERING_POLICY, ref DWMNCRP_DISABLED, sizeof(int));

            int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
            int DWMWCP_DONOTROUND = 1;
            NativeMethods.DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref DWMWCP_DONOTROUND, sizeof(int));

            int DWMWA_BORDER_COLOR = 34;
            int DWM_BORDER_COLOR_NONE = -2;
            NativeMethods.DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref DWM_BORDER_COLOR_NONE, sizeof(int));

            NativeMethods.RemoveWindowBorder(_hwnd);

            const int GWL_EXSTYLE = -20;
            const long WS_EX_TOOLWINDOW = 0x00000080L;
            IntPtr exStyle = NativeMethods.GetWindowLongPtr(_hwnd, GWL_EXSTYLE);
            NativeMethods.SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(exStyle.ToInt64() | WS_EX_TOOLWINDOW));

            // OS レベルでキャプチャ対象から除外
            const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
            SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE);
        }

        private void PositionHostWindow(bool useCursorMonitor)
        {
            DisplayArea? displayArea;
            if (useCursorMonitor)
            {
                NativeMethods.GetCursorPos(out var cursorPos);
                _currentDpiScale = NativeMethods.GetDpiScaleForPoint(cursorPos.X, cursorPos.Y, _hwnd);
                displayArea = DisplayArea.GetFromPoint(
                    new PointInt32(cursorPos.X, cursorPos.Y),
                    DisplayAreaFallback.Primary);
            }
            else
            {
                uint dpi = NativeMethods.GetDpiForWindow(_hwnd);
                _currentDpiScale = dpi > 0 ? dpi / 96.0 : 1.0;
                displayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
            }

            displayArea ??= DisplayArea.Primary;
            if (displayArea == null) return;

            var workArea = displayArea.WorkArea;
            int physW = (int)Math.Round(MorphShellController.HostWidthDip * _currentDpiScale);
            int physH = (int)Math.Round(MorphShellController.HostHeightDip * _currentDpiScale);

            var pos = ((App)Application.Current).Services.GetRequiredService<SettingsManager>().QuickAccessPosition;
            _morphController.SetPosition(pos, immediate: true);

            int centerX = workArea.X + (workArea.Width - physW) / 2;
            int centerY = workArea.Y + (workArea.Height - physH) / 2;

            (int x, int y) = pos switch
            {
                QuickAccessWindowPosition.Top => (centerX, workArea.Y),
                QuickAccessWindowPosition.Bottom => (centerX, workArea.Y + workArea.Height - physH),
                QuickAccessWindowPosition.Left => (workArea.X, centerY),
                QuickAccessWindowPosition.Right => (workArea.X + workArea.Width - physW, centerY),
                _ => (centerX, centerY)
            };

            SetWindowRgn(_hwnd, IntPtr.Zero, false);
            _appWindow.MoveAndResize(new RectInt32(x, y, physW, physH));
            // 移動先モニターの確定後 DPI を再取得し、異種 DPI 移動直後のリージョン見切れを防止する
            uint actualDpi = NativeMethods.GetDpiForWindow(_hwnd);
            if (actualDpi > 0)
            {
                _currentDpiScale = actualDpi / 96.0;
            }
        }

        private void ApplyWindowRegion(Rect localRect, double cornerRadiusDip)
        {
            try
            {
                uint actualDpi = NativeMethods.GetDpiForWindow(_hwnd);
                if (actualDpi > 0)
                {
                    _currentDpiScale = actualDpi / 96.0;
                }
                double scale = _currentDpiScale > 0 ? _currentDpiScale : 1.0;
                int left = Math.Max(0, (int)Math.Floor(localRect.X * scale) - 1);
                int top = Math.Max(0, (int)Math.Floor(localRect.Y * scale) - 1);
                int right = (int)Math.Ceiling((localRect.X + localRect.Width) * scale) + 1;
                int bottom = (int)Math.Ceiling((localRect.Y + localRect.Height) * scale) + 1;
                int diameter = Math.Max(2, (int)Math.Round(cornerRadiusDip * 2.0 * scale));

                IntPtr rgn = CreateRoundRectRgn(left, top, right, bottom, diameter, diameter);
                if (rgn != IntPtr.Zero)
                {
                    if (SetWindowRgn(_hwnd, rgn, true) == 0)
                    {
                        DeleteObject(rgn);
                    }
                }
            }
            catch { }
        }

        private void ClearWindowRegionForAnimation()
        {
            try { SetWindowRgn(_hwnd, IntPtr.Zero, false); } catch { }
        }

        private FolderSelectionControl EnsureFolderSelectorRealized()
        {
            if (_hubFolderSelector == null)
            {
                _hubFolderSelector = new FolderSelectionControl();
                FolderSelectionLayer.Content = _hubFolderSelector;
            }
            return _hubFolderSelector;
        }

        private ManagementHubControl EnsureManagementViewRealized()
        {
            if (_hubManagementView == null)
            {
                _hubManagementView = new ManagementHubControl
                {
                    GetHostHwnd = () => _hwnd,
                    RequestHideHost = CloseWithAnimation,
                    RequestActivateHost = () =>
                    {
                        ForceForegroundWindow();
                        this.Activate();
                    }
                };
                _hubManagementView.TabSynchronized += OnManagementTabSynchronized;
                ManagementLayer.Content = _hubManagementView;
            }
            return _hubManagementView;
        }

        private void OnManagementTabSynchronized(MainTab tab)
        {
            if (CurrentMode != MainHubMode.Management) return;
            SyncTabBarSelection(MainHubMode.Management, tab);
        }

        private void SyncTabBarSelection(MainHubMode mode, MainTab? tab = null)
        {
            if (MainTabBar == null) return;
            _isSyncingTabBar = true;
            try
            {
                if (mode == MainHubMode.Launcher)
                {
                    MainTabBar.SelectedItem = TabLauncher;
                }
                else if (mode == MainHubMode.Management)
                {
                    MainTab effectiveTab = tab ?? _hubManagementView?.ViewModel.CurrentTab ?? MainTab.Folder;
                    MainTabBar.SelectedItem = effectiveTab switch
                    {
                        MainTab.Folder => TabFolder,
                        MainTab.Rewind => TabRewind,
                        MainTab.Audio => TabAudio,
                        MainTab.Action => TabAction,
                        MainTab.Settings => TabSettings,
                        _ => TabFolder
                    };
                }
            }
            finally
            {
                _isSyncingTabBar = false;
            }
        }

        private void SwitchVisualLayers(MainHubMode mode, bool immediate)
        {
            CurrentMode = mode;
            TopTabBarGrid.Visibility = mode == MainHubMode.FolderSelection ? Visibility.Collapsed : Visibility.Visible;

            _morphController.AnimateLayerVisibility(LauncherLayer, mode == MainHubMode.Launcher, immediate);
            _morphController.AnimateLayerVisibility(ManagementLayer, mode == MainHubMode.Management, immediate);
            _morphController.AnimateLayerVisibility(FolderSelectionLayer, mode == MainHubMode.FolderSelection, immediate);

            var hook = ((App)Application.Current).Services.GetRequiredService<HookService>();
            hook.IsFloatingUiActive = _appWindow.IsVisible && mode == MainHubMode.Launcher;
        }

        private void MainTabBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (_isSyncingTabBar || sender.SelectedItem is not SelectorBarItem item || item.Tag is not string tag) return;

            ((App)Application.Current).CaptureManager?.ClearPrefrozenSnapshot();

            if (tag == "Launcher")
            {
                TransitionToLauncherInPlace();
                return;
            }

            MainTab targetTab = tag switch
            {
                "Folder" => MainTab.Folder,
                "Rewind" => MainTab.Rewind,
                "Audio" => MainTab.Audio,
                "Action" => MainTab.Action,
                "Settings" => MainTab.Settings,
                _ => MainTab.Folder
            };
            TransitionToManagementInPlace(targetTab);
        }

        private float GetLauncherTargetHeight()
        {
            return ViewModel.VisibleStatusRowCount switch
            {
                >= 2 => LauncherHeightDip + LauncherTwoStatusRowsExtraDip,
                1 => LauncherHeightDip + LauncherOneStatusRowExtraDip,
                _ => LauncherHeightDip
            };
        }

        private void OnLauncherStatusLayoutChanged(int rowCount)
        {
            if (CurrentMode == MainHubMode.Launcher && _appWindow.IsVisible)
            {
                ClearWindowRegionForAnimation();
                _morphController.TransitionTo(LauncherWidthDip, GetLauncherTargetHeight(), DefaultCornerRadiusDip, immediate: false);
            }
        }

        private void TransitionToLauncherInPlace()
        {
            _isHidingAnimated = false;
            _morphController.CancelAppearHide();
            _hubFolderSelector?.CancelActiveSelection();
            ViewModel.RefreshStatusCards();
            ClearWindowRegionForAnimation();
            SwitchVisualLayers(MainHubMode.Launcher, immediate: false);
            _morphController.TransitionTo(LauncherWidthDip, GetLauncherTargetHeight(), DefaultCornerRadiusDip, immediate: false);
            RootGrid.Focus(FocusState.Programmatic);
        }

        private void TransitionToManagementInPlace(MainTab tab)
        {
            _isHidingAnimated = false;
            _morphController.CancelAppearHide();
            _hubFolderSelector?.CancelActiveSelection();
            var mgmt = EnsureManagementViewRealized();
            mgmt.NavigateToTab(tab);

            ClearWindowRegionForAnimation();
            SwitchVisualLayers(MainHubMode.Management, immediate: false);
            _morphController.TransitionTo(ManagementWidthDip, ManagementHeightDip, DefaultCornerRadiusDip, immediate: false);
            mgmt.FocusRoot();
        }

        public void ShowLauncherAnimated()
        {
            _isHidingAnimated = false;
            _morphController.CancelAppearHide();
            _hubFolderSelector?.CancelActiveSelection();
            if (_themeService?.IsFrostActive == true)
            {
                _frostBackdropService?.CheckWallpaperChangedAsync();
            }

            if (_appWindow.IsVisible && CurrentMode == MainHubMode.Launcher)
            {
                ForceForegroundWindow();
                this.Activate();
                return;
            }

            if (_appWindow.IsVisible)
            {
                SyncTabBarSelection(MainHubMode.Launcher);
                TransitionToLauncherInPlace();
                ForceForegroundWindow();
                this.Activate();
                return;
            }

            _isSwitchingMode = true;
            try
            {
                PositionHostWindow(useCursorMonitor: true);
                SyncTabBarSelection(MainHubMode.Launcher);
                ViewModel.RefreshStatusCards();
                ViewModel.RefreshShortcutTexts();
                _morphController.ApplyGeometryImmediate(LauncherWidthDip, GetLauncherTargetHeight(), DefaultCornerRadiusDip);
                ApplyWindowRegion(_morphController.CurrentVisualLocalRect, _morphController.CurrentCornerRadius);

                ShellRoot.Opacity = 1;
                _appWindow.Show();
                SwitchVisualLayers(MainHubMode.Launcher, immediate: true);
                ForceForegroundWindow();
                this.Activate();
                RootGrid.Focus(FocusState.Programmatic);
            }
            finally
            {
                _isSwitchingMode = false;
            }

            _morphController.PlayAppear(() =>
            {
                if (_appWindow.IsVisible)
                {
                    ApplyWindowRegion(_morphController.CurrentVisualLocalRect, _morphController.CurrentCornerRadius);
                }
            });
        }

        public void ShowManagementTab(MainTab? tab = null)
        {
            _isHidingAnimated = false;
            _morphController.CancelAppearHide();
            _hubFolderSelector?.CancelActiveSelection();
            if (_themeService?.IsFrostActive == true)
            {
                _frostBackdropService?.CheckWallpaperChangedAsync();
            }
            var mgmt = EnsureManagementViewRealized();

            MainTab targetTab = (tab == null || tab == MainTab.Home) ? MainTab.Folder : tab.Value;
            mgmt.NavigateToTab(targetTab);
            SyncTabBarSelection(MainHubMode.Management, targetTab);

            // すでに管理モードで表示中の場合は再配置・再アニメーションせず前面化とタブ切替のみ行う
            if (_appWindow.IsVisible && CurrentMode == MainHubMode.Management)
            {
                ForceForegroundWindow();
                this.Activate();
                mgmt.FocusRoot();
                return;
            }

            if (_appWindow.IsVisible)
            {
                TransitionToManagementInPlace(targetTab);
                ForceForegroundWindow();
                this.Activate();
                return;
            }

            _isSwitchingMode = true;
            try
            {
                PositionHostWindow(useCursorMonitor: true);
                _morphController.ApplyGeometryImmediate(ManagementWidthDip, ManagementHeightDip, DefaultCornerRadiusDip);
                ApplyWindowRegion(_morphController.CurrentVisualLocalRect, _morphController.CurrentCornerRadius);

                ShellRoot.Opacity = 1;
                _appWindow.Show();
                SwitchVisualLayers(MainHubMode.Management, immediate: true);
                ForceForegroundWindow();
                this.Activate();
                mgmt.FocusRoot();
            }
            finally
            {
                _isSwitchingMode = false;
            }

            _morphController.PlayAppear(() =>
            {
                if (_appWindow.IsVisible)
                {
                    ApplyWindowRegion(_morphController.CurrentVisualLocalRect, _morphController.CurrentCornerRadius);
                }
            });
        }

        public async Task<bool> ShowImageFolderSelectionAsync(byte[] imageBytes)
        {
            _morphController.CancelAppearHide();
            var selector = EnsureFolderSelectorRealized();
            selector.ReloadMappings();

            bool wasVisible = _appWindow.IsVisible;
            _isSwitchingMode = true;
            try
            {
                if (!wasVisible)
                {
                    PositionHostWindow(useCursorMonitor: true);
                    _morphController.ApplyGeometryImmediate(FolderWidthDip, FolderHeightDip, DefaultCornerRadiusDip);
                    ApplyWindowRegion(_morphController.CurrentVisualLocalRect, _morphController.CurrentCornerRadius);
                    ShellRoot.Opacity = 1;
                    _appWindow.Show();
                    SwitchVisualLayers(MainHubMode.FolderSelection, immediate: true);
                }
                else
                {
                    ClearWindowRegionForAnimation();
                    SwitchVisualLayers(MainHubMode.FolderSelection, immediate: false);
                    _morphController.TransitionTo(FolderWidthDip, FolderHeightDip, DefaultCornerRadiusDip, immediate: false);
                }

                ForceForegroundWindow();
                this.Activate();
                RootGrid.Focus(FocusState.Programmatic);
            }
            finally
            {
                _isSwitchingMode = false;
            }

            if (!wasVisible)
            {
                _morphController.PlayAppear(() =>
                {
                    if (_appWindow.IsVisible)
                    {
                        ApplyWindowRegion(_morphController.CurrentVisualLocalRect, _morphController.CurrentCornerRadius);
                    }
                });
            }

            int selectionGen = ++_folderSelectionGeneration;
            try
            {
                return await selector.BeginImageSelectionAsync(imageBytes);
            }
            finally
            {
                if (selectionGen == _folderSelectionGeneration && CurrentMode == MainHubMode.FolderSelection)
                {
                    HideWindow();
                }
            }
        }

        public void ApplyPositionSetting()
        {
            PositionHostWindow(useCursorMonitor: false);
            if (_appWindow.IsVisible)
            {
                ApplyWindowRegion(_morphController.CurrentVisualLocalRect, _morphController.CurrentCornerRadius);
            }
        }

        public void CloseWithAnimation()
        {
            if (!_appWindow.IsVisible) return;
            _isHidingAnimated = true;
            _hubFolderSelector?.CancelActiveSelection();
            _morphController.PlayHide(HideWindow);
        }

        public void HideInstantlyAndClose()
        {
            _isHidingAnimated = false;
            _morphController.CancelAppearHide();
            HideWindow();
        }

        public void HideWindow()
        {
            _isHidingAnimated = false;
            _morphController.StopMorphLoop();
            _hubFolderSelector?.CancelActiveSelection();
            _appWindow.Hide();

            var hook = ((App)Application.Current).Services.GetRequiredService<HookService>();
            hook.IsFloatingUiActive = false;
        }

        private void RootGrid_Loaded(object sender, RoutedEventArgs e)
        {
            ShellRoot.Opacity = 1;
        }

        private void OnAppThemeChanged(ElementTheme theme)
        {
            _morphController.SetTheme(
                _themeService?.IsDarkActive ?? true,
                _themeService != null ? ThemeService.GetAccentColor(_themeService.CurrentTheme) : null);
        }

        private void OnAccentThemeChanged(AccentTheme accent)
        {
            _morphController.SetTheme(
                _themeService?.IsDarkActive ?? true,
                ThemeService.GetAccentColor(accent));
        }

        private void OnUiDesignStyleChanged(UiDesignStyle style)
        {
            ApplyUiDesignStyleVisuals();
        }

        private void OnFrostBackdropChanged()
        {
            if (_themeService?.IsFrostActive != true) return;
            try { DispatcherQueue?.TryEnqueue(ApplyUiDesignStyleVisuals); } catch { }
        }

        private void ApplyUiDesignStyleVisuals()
        {
            var style = _themeService?.CurrentUiDesignStyle ?? UiDesignStyle.Default;
            if (style == UiDesignStyle.Frost && _frostBackdropService != null && !_frostBackdropService.IsHighContrastActive)
            {
                if (_frostBackdropService.TryGetCachedSnapshot(out var snapshot))
                {
                    var wb = FrostBackdropService.CreateOrReuseBitmap(snapshot, ref _frostBitmap, ref _frostBitmapVersion);
                    _morphController.SetUiDesignStyle(style, wb, snapshot.AdaptiveTint);
                }
                else
                {
                    // バックグラウンド生成中: UI スレッドを止めず待機し、完了通知で即時反映
                    _morphController.SetUiDesignStyle(style, null, null);
                }
            }
            else
            {
                _morphController.SetUiDesignStyle(UiDesignStyle.Default, null, null);
            }
        }

        private void MainWindow_Closed(object sender, WindowEventArgs args)
        {
            if (((App)Application.Current).IsShuttingDown)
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
                ViewModel.StatusLayoutChanged -= OnLauncherStatusLayoutChanged;
                ViewModel.Dispose();
                return;
            }
            args.Handled = true;
            HideWindow();
        }

        private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
        {
            if (_isSwitchingMode) return;
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                if (CurrentMode == MainHubMode.Launcher)
                {
                    ((App)Application.Current).CaptureManager?.ClearPrefrozenSnapshot();
                    CloseWithAnimation();
                }
                else if (CurrentMode == MainHubMode.Management)
                {
                    if (_hubManagementView == null || !_hubManagementView.IsModalDialogOpen)
                    {
                        CloseWithAnimation();
                    }
                }
            }
        }

        private void CloseWindowButton_Click(object sender, RoutedEventArgs e)
        {
            ((App)Application.Current).CaptureManager?.ClearPrefrozenSnapshot();
            CloseWithAnimation();
        }

        private void ForceForegroundWindow()
        {
            IntPtr fgHwnd = GetForegroundWindow();
            uint curThreadId = GetCurrentThreadId();
            uint fgThreadId = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, IntPtr.Zero) : 0;

            bool attached = false;
            if (fgThreadId != 0 && fgThreadId != curThreadId && !IsHungAppWindow(fgHwnd))
            {
                attached = AttachThreadInput(curThreadId, fgThreadId, true);
            }

            try
            {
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

        private void RootGrid_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (CurrentMode == MainHubMode.FolderSelection)
            {
                if (_hubFolderSelector != null && _hubFolderSelector.HandleHostKeyDown(e.Key, e.OriginalSource))
                {
                    e.Handled = true;
                }
                return;
            }

            if (CurrentMode != MainHubMode.Launcher) return;

            bool hasModifier =
                IsVirtualKeyDown(Windows.System.VirtualKey.Control) ||
                IsVirtualKeyDown(Windows.System.VirtualKey.Shift) ||
                IsVirtualKeyDown(Windows.System.VirtualKey.Menu) ||
                IsVirtualKeyDown(Windows.System.VirtualKey.LeftWindows) ||
                IsVirtualKeyDown(Windows.System.VirtualKey.RightWindows);
            if (hasModifier) return;

            switch (e.Key)
            {
                case Windows.System.VirtualKey.Tab:
                    ((App)Application.Current).CaptureManager?.ClearPrefrozenSnapshot();
                    SyncTabBarSelection(MainHubMode.Management, MainTab.Settings);
                    TransitionToManagementInPlace(MainTab.Settings);
                    e.Handled = true;
                    break;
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
                    CloseWithAnimation();
                    e.Handled = true;
                    break;
            }
        }

        private void RootGrid_CharacterReceived(UIElement sender, Microsoft.UI.Xaml.Input.CharacterReceivedRoutedEventArgs e)
        {
            if (CurrentMode == MainHubMode.FolderSelection && _hubFolderSelector != null)
            {
                if (_hubFolderSelector.HandleHostCharacterReceived((char)e.Character, e.OriginalSource))
                {
                    e.Handled = true;
                }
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

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsHungAppWindow(IntPtr hWnd);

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
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
    }
}
