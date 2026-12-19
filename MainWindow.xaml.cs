using Caiqelle.Services;
using Caiqelle.ViewModels;
using Caiqelle.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Numerics;
using Windows.System;

namespace Caiqelle
{
    public sealed partial class MainWindow : Window
    {
        public MainViewModel ViewModel { get; }
        private bool _isSyncingNav = false;
        private bool _isModalDialogOpen = false;

        public MainWindow()
        {
            var app = (App)Application.Current;
            ViewModel = app.Services.GetRequiredService<MainViewModel>();
            ViewModel.RequestHideWindow = () => this.Hide();
            ViewModel.GetCaptureManager = () => ((App)Application.Current).CaptureManager;
            ViewModel.TabChanged += ViewModel_TabChanged;

            this.InitializeComponent();

            // Fluent 2 準拠の Mica Backdrop（BaseAlt）を適用
            this.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
            app.Services.GetRequiredService<ThemeService>().RegisterWindow(this, RootGrid);

            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            ConfigureWindowChrome();

            this.Closed += MainWindow_Closed;
            this.Activated += MainWindow_Activated;

            SyncTopNavSelection();
        }

        private void ConfigureWindowChrome()
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
            string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Caiqelle.ico");
            if (System.IO.File.Exists(iconPath))
            {
                try { appWindow.SetIcon(iconPath); } catch { }
            }

            if (appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsResizable = false;
                presenter.IsAlwaysOnTop = true;
                presenter.SetBorderAndTitleBar(false, false);
            }
            Views.NativeMethods.GetCursorPos(out var cursorPos);
            double dpiScale = Views.NativeMethods.GetDpiScaleForPoint(cursorPos.X, cursorPos.Y, hwnd);
            var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
                windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
            int targetW = (int)Math.Round(840 * dpiScale);
            int targetH = (int)Math.Round(640 * dpiScale);
            if (displayArea != null)
            {
                targetW = Math.Min(targetW, (int)(displayArea.WorkArea.Width * 0.90));
                targetH = Math.Min(targetH, (int)(displayArea.WorkArea.Height * 0.85));
            }
            appWindow.Resize(new Windows.Graphics.SizeInt32(targetW, targetH));

            // Windows 11 標準の角丸を適用
            int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
            int DWMWCP_ROUND = 2;
            Views.NativeMethods.DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref DWMWCP_ROUND, sizeof(int));

            // フレームをクライアント領域に拡張して MicaBackdrop をウィンドウ全面へ表示
            var margins = new Views.NativeMethods.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            Views.NativeMethods.DwmExtendFrameIntoClientArea(hwnd, ref margins);
            Views.NativeMethods.RemoveWindowBorder(hwnd);
        }

        private void ViewModel_TabChanged(object? sender, EventArgs e)
        {
            SyncTopNavSelection();
            if (ViewModel.CurrentTab == MainTab.Rewind || ViewModel.CurrentTab == MainTab.Audio)
            {
                ViewModel.RefreshTranscriptionModelStatus();
            }
            ContentScrollViewer?.ChangeView(null, 0, null, true);
        }

        private void SyncTopNavSelection()
        {
            if (TopNavView == null) return;
            _isSyncingNav = true;
            try
            {
                TopNavView.SelectedItem = ViewModel.CurrentTab switch
                {
                    MainTab.Home => NavHomeItem,
                    MainTab.Folder => NavFolderItem,
                    MainTab.Rewind => NavRewindItem,
                    MainTab.Audio => NavAudioItem,
                    MainTab.Action => NavActionItem,
                    MainTab.Settings => NavSettingsItem,
                    _ => NavHomeItem
                };
            }
            finally
            {
                _isSyncingNav = false;
            }
        }

        private void TopNavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (_isSyncingNav) return;
            if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
            {
                switch (tag)
                {
                    case "Home":
                        ViewModel.NavigateToHomeCommand.Execute(null);
                        break;
                    case "Folder":
                        ViewModel.NavigateToFolderCommand.Execute(null);
                        break;
                    case "Rewind":
                        ViewModel.NavigateToRewindCommand.Execute(null);
                        break;
                    case "Audio":
                        ViewModel.NavigateToAudioCommand.Execute(null);
                        break;
                    case "Action":
                        ViewModel.NavigateToActionCommand.Execute(null);
                        break;
                    case "Settings":
                        ViewModel.NavigateToSettingsCommand.Execute(null);
                        break;
                }
            }
        }

        private void MainWindow_Closed(object sender, WindowEventArgs args)
        {
            args.Handled = true;
            this.Hide();
        }

        private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                if (!_isModalDialogOpen)
                {
                    this.Hide();
                }
            }
            else
            {
                // ナビゲーションタブへの白枠フォーカスを防ぎ、ショートカットキーを即座に有効化する
                RootGrid.Focus(FocusState.Programmatic);
            }
        }

        private void FolderInput_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter && ViewModel.CanAddFolderMapping)
            {
                ViewModel.AddMappingCommand.Execute(null);
                e.Handled = true;
            }
        }

        private void ActionInput_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter && ViewModel.CanAddActionMapping)
            {
                ViewModel.AddActionMappingCommand.Execute(null);
                e.Handled = true;
            }
        }

        private void ActionUrlInput_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter && ViewModel.IsActionUrlWhitelistEnabled)
            {
                ViewModel.AddActionUrlWhitelistCommand.Execute(null);
                e.Handled = true;
            }
        }

        private void RemoveActionUrlWhitelistBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string pattern)
            {
                ViewModel.RemoveActionUrlWhitelistCommand.Execute(pattern);
            }
        }

        private async void PickAutoSaveFolderBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_isModalDialogOpen) return;
            _isModalDialogOpen = true;
            try
            {
                if (sender is not FrameworkElement fe || fe.Tag is not string kind) return;
                var picker = new Windows.Storage.Pickers.FolderPicker
                {
                    SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary
                };
                picker.FileTypeFilter.Add("*");

                IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

                var folder = await picker.PickSingleFolderAsync();
                if (folder != null)
                {
                    ViewModel.SetAutoSaveFolder(kind, folder.Path);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] PickAutoSaveFolder error: {ex.Message}");
            }
            finally
            {
                _isModalDialogOpen = false;
                this.Activate();
            }
        }

        private void ClearAutoSaveFolderBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string kind)
            {
                ViewModel.SetAutoSaveFolder(kind, string.Empty);
            }
        }

        private async void EditRewindShortcutBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var captured = await ShowShortcutCaptureDialogAsync(
                    "リワインド停止 / 再開のショートカット変更",
                    ViewModel.GetAutoCopyToggleShortcut());
                if (captured != null)
                {
                    ViewModel.SetRewindToggleShortcut(captured);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] EditRewindShortcut error: {ex.Message}");
            }
        }

        private async void EditAudioRewindShortcutBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var captured = await ShowShortcutCaptureDialogAsync(
                    "音声リワインド停止 / 再開のショートカット変更",
                    ViewModel.GetRewindToggleShortcut());
                if (captured != null)
                {
                    ViewModel.SetAudioRewindToggleShortcut(captured);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] EditAudioRewindShortcut error: {ex.Message}");
            }
        }

        private async void EditCaiqelleBarShortcutBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var captured = await ShowShortcutCaptureDialogAsync(
                    "CaiqelleBar を開く / 閉じるのショートカット変更",
                    ViewModel.GetCaiqelleBarToggleShortcut());
                if (captured != null)
                {
                    ViewModel.SetCaiqelleBarToggleShortcut(captured);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] EditCaiqelleBarShortcut error: {ex.Message}");
            }
        }

        private async void EditAutoCopyShortcutBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var captured = await ShowShortcutCaptureDialogAsync(
                    "自動クリップボードコピー切替のショートカット変更",
                    ViewModel.GetRewindToggleShortcut());
                if (captured != null)
                {
                    ViewModel.SetAutoCopyToggleShortcut(captured);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] EditAutoCopyShortcut error: {ex.Message}");
            }
        }

        private async System.Threading.Tasks.Task<ShortcutBinding?> ShowShortcutCaptureDialogAsync(string title, ShortcutBinding? otherShortcut = null)
        {
            if (_isModalDialogOpen || RootGrid.XamlRoot == null) return null;
            _isModalDialogOpen = true;
            try
            {
                ShortcutBinding? captured = null;

                var previewText = new TextBlock
                {
                    Text = "キーを押してください (1〜3キー)",
                    FontSize = 16,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                var errorText = new TextBlock
                {
                    Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Visibility = Visibility.Collapsed
                };

                var captureBorder = new Border
                {
                    Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(16, 20, 16, 20),
                    Child = previewText
                };

                var panel = new StackPanel { Spacing = 12, MinWidth = 320 };
                panel.Children.Add(new TextBlock
                {
                    Text = "割り当てたいキー（1キー、または Ctrl/Shift/Alt/Win を含む 2〜3キー）を押してから「保存」をクリックしてください。",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                });
                panel.Children.Add(captureBorder);
                panel.Children.Add(errorText);

                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = panel,
                    PrimaryButtonText = "保存",
                    CloseButtonText = "キャンセル",
                    DefaultButton = ContentDialogButton.None,
                    IsPrimaryButtonEnabled = false,
                    XamlRoot = RootGrid.XamlRoot,
                    RequestedTheme = RootGrid.ActualTheme
                };

                var hookService = ((App)Application.Current).Services.GetRequiredService<HookService>();

                void HandleCapturedKey(bool isCtrl, bool isShift, bool isAlt, bool isWin, int vk)
                {
                    var key = (VirtualKey)vk;
                    var candidate = new ShortcutBinding
                    {
                        Ctrl = isCtrl,
                        Shift = isShift,
                        Alt = isAlt,
                        Win = isWin,
                        VirtualKey = vk
                    };

                    bool isModifierKey = vk is 0x10 or 0xA0 or 0xA1 // Shift
                                            or 0x11 or 0xA2 or 0xA3 // Ctrl
                                            or 0x12 or 0xA4 or 0xA5 // Alt
                                            or 0x5B or 0x5C;        // Win
                    bool hasModifier = isCtrl || isShift || isAlt || isWin;
                    bool isTypingOrNavSingleKey =
                        isModifierKey
                        || (vk >= 0x30 && vk <= 0x39) // 0-9
                        || (vk >= 0x41 && vk <= 0x5A) // A-Z
                        || (vk >= 0x60 && vk <= 0x6F) // Numpad
                        || (vk >= 0xBA && vk <= 0xE2) // OEM 記号
                        || key is VirtualKey.Space or VirtualKey.Enter or VirtualKey.Tab
                            or VirtualKey.Back or VirtualKey.Delete or VirtualKey.Escape
                            or VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down
                            or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown;
                    bool isSafeSingleKey = !isTypingOrNavSingleKey;

                    if (candidate.KeyCount > 3)
                    {
                        errorText.Text = "ショートカットは 1〜3 キーの組み合わせで指定してください。";
                        errorText.Visibility = Visibility.Visible;
                        dialog.IsPrimaryButtonEnabled = false;
                        captured = null;
                    }
                    else if (!hasModifier && !isSafeSingleKey)
                    {
                        errorText.Text = "通常の文字・操作キー単体は入力できなくなるため使用できません。Ctrl/Shift/Alt/Win と組み合わせるか、F1〜F24・CapsLock・Copilot などの専用キーを指定してください。";
                        errorText.Visibility = Visibility.Visible;
                        dialog.IsPrimaryButtonEnabled = false;
                        captured = null;
                    }
                    else if (key == VirtualKey.Snapshot || (isWin && isShift && key == VirtualKey.S))
                    {
                        errorText.Text = "PrintScreen および Win + Shift + S はキャプチャ用に予約されているため割り当てできません。";
                        errorText.Visibility = Visibility.Visible;
                        dialog.IsPrimaryButtonEnabled = false;
                        captured = null;
                    }
                    else if (otherShortcut != null && otherShortcut.Matches(isCtrl, isShift, isAlt, isWin, vk))
                    {
                        errorText.Text = $"この組み合わせはすでに別のショートカット（{otherShortcut.DisplayText}）で使用されています。";
                        errorText.Visibility = Visibility.Visible;
                        dialog.IsPrimaryButtonEnabled = false;
                        captured = null;
                    }
                    else
                    {
                        errorText.Visibility = Visibility.Collapsed;
                        captured = candidate;
                        previewText.Text = candidate.DisplayText;
                        dialog.IsPrimaryButtonEnabled = true;
                    }
                }

                hookService.KeyCaptureCallback = (isCtrl, isShift, isAlt, isWin, vk) =>
                {
                    DispatcherQueue?.TryEnqueue(() => HandleCapturedKey(isCtrl, isShift, isAlt, isWin, vk));
                };

                try
                {
                    var result = await dialog.ShowAsync();
                    return result == ContentDialogResult.Primary ? captured : null;
                }
                finally
                {
                    hookService.KeyCaptureCallback = null;
                }
            }
            finally
            {
                _isModalDialogOpen = false;
            }
        }

        private void Grid_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            // テキストボックス等の入力中またはモーダルダイアログ表示中は無視する
            if (_isModalDialogOpen || e.OriginalSource is TextBox || e.OriginalSource is PasswordBox) return;

            if (ViewModel.CurrentTab == MainTab.Home)
            {
                switch (e.Key)
                {
                    case VirtualKey.C:
                        ViewModel.CaptureRegionCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.W:
                        ViewModel.CaptureWindowCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.F:
                        ViewModel.CaptureFullscreenCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.P:
                        ViewModel.CapturePinCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.L:
                        ViewModel.CaptureLivePinCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.E:
                        ViewModel.CaptureOcrCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.R:
                        ViewModel.OpenScreenRewindWindowCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.A:
                        ViewModel.OpenAudioRewindWindowCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.T:
                        ViewModel.OpenTranslationCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.V:
                        ViewModel.OpenScreenRecordingCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.S:
                        ViewModel.OpenStickyTextCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.I:
                        ViewModel.OpenStickyTextListCommand.Execute(null);
                        e.Handled = true;
                        break;
                    case VirtualKey.Escape:
                        this.Hide();
                        e.Handled = true;
                        break;
                }
            }
            else if (e.Key == VirtualKey.Escape)
            {
                this.Hide();
                e.Handled = true;
            }
        }

        private void Card_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Button btn)
            {
                btn.CenterPoint = new Vector3((float)(btn.ActualWidth / 2), (float)(btn.ActualHeight / 2), 0f);
                btn.Scale = new Vector3(1.015f, 1.015f, 1.0f);
            }
        }

        private void Card_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Button btn)
            {
                btn.Scale = new Vector3(1.0f, 1.0f, 1.0f);
            }
        }

        private bool _isHandlingAudioQualityChange = false;

        private async void AudioRewindQualityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isHandlingAudioQualityChange || _isModalDialogOpen || RootGrid.XamlRoot == null || sender is not ComboBox combo) return;
            int newIndex = combo.SelectedIndex;
            int currentIndex = ViewModel.SelectedAudioRewindQualityIndex;
            if (newIndex < 0 || newIndex == currentIndex) return;

            _isHandlingAudioQualityChange = true;
            _isModalDialogOpen = true;
            try
            {
                var dialog = new ContentDialog
                {
                    Title = "記録音質の変更",
                    Content = "音質を変更すると、録音データがリセットされます。",
                    PrimaryButtonText = "変更する",
                    CloseButtonText = "キャンセル",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = RootGrid.XamlRoot
                };

                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    ViewModel.ApplyAudioRewindQualityIndex(newIndex);
                }
                else
                {
                    combo.SelectedIndex = currentIndex;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] AudioRewindQualityCombo error: {ex.Message}");
                combo.SelectedIndex = currentIndex;
            }
            finally
            {
                _isModalDialogOpen = false;
                _isHandlingAudioQualityChange = false;
            }
        }

        private void RewindSubTabBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (sender.SelectedItem == RewindSubTabAudio)
            {
                ViewModel.SelectedRewindSubTabIndex = 1;
            }
            else
            {
                ViewModel.SelectedRewindSubTabIndex = 0;
            }
        }

        /// <summary>
        /// クイックアクセスウィンドウのリワインド＞音声リワインド設定タブへ直接遷移する
        /// </summary>
        public void NavigateToAudioRewindSettingsTab()
        {
            void ApplySelection()
            {
                ViewModel.NavigateToRewindCommand.Execute(null);
                ViewModel.SelectedRewindSubTabIndex = 1;
                if (RewindSubTabBar != null && RewindSubTabAudio != null)
                {
                    RewindSubTabBar.SelectedItem = RewindSubTabAudio;
                }
            }

            ApplySelection();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ApplySelection);
        }

        private void RewindCombo_DropDownOpened(object? sender, object e)
        {
            if (sender is not ComboBox combo) return;
            ApplyComboItemEnabledState(combo);

            // 初回ドロップダウン展開時は ComboBoxItem コンテナが未生成の場合があるため、レイアウト確定後にも再適用する
            combo.DispatcherQueue?.TryEnqueue(() =>
            {
                combo.UpdateLayout();
                ApplyComboItemEnabledState(combo);
            });
        }

        private static void ApplyComboItemEnabledState(ComboBox combo)
        {
            foreach (var item in combo.Items)
            {
                if (item is SelectableOption option && combo.ContainerFromItem(item) is ComboBoxItem container)
                {
                    container.IsEnabled = option.IsEnabled;
                }
            }
        }

        private async void EditFolderMappingBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is FolderMapping mapping)
            {
                if (_isModalDialogOpen || RootGrid.XamlRoot == null) return;
                _isModalDialogOpen = true;
                try
                {
                    var folderBox = new TextBox
                    {
                        Header = "フォルダ名",
                        Text = mapping.FolderName,
                        PlaceholderText = "フォルダ名"
                    };
                    var keyBox = new TextBox
                    {
                        Header = "ショートカットキー (1文字)",
                        Text = mapping.Key,
                        PlaceholderText = "キー",
                        MaxLength = 1,
                        Width = 120,
                        HorizontalAlignment = HorizontalAlignment.Left
                    };
                    var errorText = new TextBlock
                    {
                        Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Visibility = Visibility.Collapsed
                    };

                    var panel = new StackPanel { Spacing = 12, MinWidth = 320 };
                    panel.Children.Add(folderBox);
                    panel.Children.Add(keyBox);
                    panel.Children.Add(errorText);

                    var dialog = new ContentDialog
                    {
                        Title = "フォルダの編集",
                        Content = panel,
                        PrimaryButtonText = "保存",
                        CloseButtonText = "キャンセル",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = RootGrid.XamlRoot,
                        RequestedTheme = RootGrid.ActualTheme
                    };

                    dialog.PrimaryButtonClick += (_, args) =>
                    {
                        if (!ViewModel.TryUpdateFolderMappingDirect(mapping, folderBox.Text, keyBox.Text, out string err))
                        {
                            errorText.Text = err;
                            errorText.Visibility = Visibility.Visible;
                            args.Cancel = true;
                        }
                    };

                    await dialog.ShowAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[MainWindow] EditFolderMapping error: {ex.Message}");
                }
                finally
                {
                    _isModalDialogOpen = false;
                }
            }
        }

        private async void EditActionMappingBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is ActionFieldMapping mapping)
            {
                if (_isModalDialogOpen || RootGrid.XamlRoot == null) return;
                _isModalDialogOpen = true;
                try
                {
                    var keywordsBox = new TextBox
                    {
                        Header = $"ラベルキーワード（, または ， で複数指定 / 最大{SettingsManager.MaxActionKeywordsLength}文字）",
                        Text = mapping.Keywords,
                        MaxLength = SettingsManager.MaxActionKeywordsLength,
                        PlaceholderText = "例: 名前,氏名,お名前"
                    };
                    var valueBox = new TextBox
                    {
                        Header = $"入力値（最大{SettingsManager.MaxActionValueLength}文字）",
                        Text = mapping.PlainValue,
                        MaxLength = SettingsManager.MaxActionValueLength,
                        PlaceholderText = "入力値"
                    };
                    var siteBox = new TextBox
                    {
                        Header = "対象サイト（任意: 空欄で全サイト共通）",
                        Text = mapping.SitePattern,
                        MaxLength = 2048,
                        PlaceholderText = "例: docs.google.com"
                    };
                    var errorText = new TextBlock
                    {
                        Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Visibility = Visibility.Collapsed
                    };

                    var panel = new StackPanel { Spacing = 12, MinWidth = 340 };
                    panel.Children.Add(keywordsBox);
                    panel.Children.Add(valueBox);
                    panel.Children.Add(siteBox);
                    panel.Children.Add(errorText);

                    var dialog = new ContentDialog
                    {
                        Title = "登録項目の編集",
                        Content = panel,
                        PrimaryButtonText = "保存",
                        CloseButtonText = "キャンセル",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = RootGrid.XamlRoot,
                        RequestedTheme = RootGrid.ActualTheme
                    };

                    dialog.PrimaryButtonClick += (_, args) =>
                    {
                        if (!ViewModel.TryUpdateActionMappingDirect(mapping, keywordsBox.Text, valueBox.Text, siteBox.Text, out string err))
                        {
                            errorText.Text = err;
                            errorText.Visibility = Visibility.Visible;
                            args.Cancel = true;
                        }
                    };

                    await dialog.ShowAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[MainWindow] EditActionMapping error: {ex.Message}");
                }
                finally
                {
                    _isModalDialogOpen = false;
                }
            }
        }

        private void FolderSubTabBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (sender.SelectedItem == null) return;
            ViewModel.SelectedFolderSubTabIndex = sender.SelectedItem == FolderSubTabAudio ? 1 : 0;
        }

        private async void RemoveFolderMappingBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is FrameworkElement fe && fe.Tag is FolderMapping mapping)
                {
                    bool confirmed = await ShowConfirmDialogAsync(
                        "フォルダの登録を解除しますか？",
                        "この操作では Caiqelle からのリンク（登録）のみが解除され、PC 上のフォルダやファイル自体は削除されません。");
                    if (confirmed)
                    {
                        ViewModel.RemoveMappingCommand.Execute(mapping);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] RemoveFolderMapping error: {ex.Message}");
            }
        }

        private async void DeleteTranscriptionModelBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                bool confirmed = await ShowConfirmDialogAsync(
                    "文字起こしモデルを削除しますか？",
                    "ダウンロード済みの日本語音声認識・話者識別モデル（ReazonSpeech + 3D-Speaker / 約 198 MB）を PC から削除します。次回文字起こし実行時に再度ダウンロードが必要になります。");
                if (confirmed)
                {
                    ViewModel.DeleteTranscriptionModel();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] DeleteTranscriptionModelBtn_Click error: {ex.Message}");
            }
        }

        private async void DeleteActionMappingBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is FrameworkElement fe && fe.Tag is ActionFieldMapping mapping)
                {
                    bool confirmed = await ShowConfirmDialogAsync(
                        "登録項目を削除しますか？",
                        "このキーワードと登録された入力値を削除します。この操作は元に戻せません。");
                    if (confirmed)
                    {
                        ViewModel.DeleteActionMappingCommand.Execute(mapping);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] DeleteActionMapping error: {ex.Message}");
            }
        }

        private async System.Threading.Tasks.Task<bool> ShowConfirmDialogAsync(string title, string message)
        {
            if (_isModalDialogOpen || RootGrid.XamlRoot == null) return false;
            _isModalDialogOpen = true;
            try
            {
                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = new TextBlock
                    {
                        Text = message,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 13,
                        LineHeight = 20
                    },
                    PrimaryButtonText = "はい",
                    CloseButtonText = "いいえ",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = RootGrid.XamlRoot,
                    RequestedTheme = RootGrid.ActualTheme
                };

                var result = await dialog.ShowAsync();
                return result == ContentDialogResult.Primary;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] ShowConfirmDialog error: {ex.Message}");
                return false;
            }
            finally
            {
                _isModalDialogOpen = false;
            }
        }

        private async void ShowTermsDialogBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_isModalDialogOpen || RootGrid.XamlRoot == null) return;
            _isModalDialogOpen = true;
            try
            {
                var contentText = new TextBlock
                {
                    Text = LegalNoticeText,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                    LineHeight = 20,
                    IsTextSelectionEnabled = true
                };

                var scrollViewer = new ScrollViewer
                {
                    Content = contentText,
                    MaxHeight = 360,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Padding = new Thickness(0, 4, 12, 4)
                };

                var dialog = new ContentDialog
                {
                    Title = "利用規約・免責事項",
                    Content = scrollViewer,
                    CloseButtonText = "閉じる",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = RootGrid.XamlRoot,
                    RequestedTheme = RootGrid.ActualTheme
                };

                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] ShowTermsDialog error: {ex.Message}");
            }
            finally
            {
                _isModalDialogOpen = false;
            }
        }

        private const string LegalNoticeText =
@"【利用規約】
1. ユーザーは、法令および関係各所・各サービスの規約を遵守したうえで、本ソフトウェア（Caiqelle）を利用するものとします。
2. 本ソフトウェアを不正な目的（第三者の権利侵害、スパム行為、不正アクセス、アクセス制御の回避、その他法令または公序良俗に反する行為等）で利用することを禁止します。
3. 本ソフトウェアの利用に際して発生するデータおよび環境・設定の管理は、ユーザー自身の責任で行うものとします。

【免責事項】
1. 本ソフトウェアは現状有姿（AS-IS）で提供され、動作の完全性、正確性、安全性、特定目的への適合性についていかなる保証も行いません。
2. 本ソフトウェアの利用または利用不能によって生じたいかなる損害（直接的・間接的損害、データ損失、誤動作、第三者との紛争等を含むがこれに限らない）についても、開発者は一切の責任を負いません。
3. 本ソフトウェアの内容・仕様および本規約は、予告なく変更または提供を終了する場合があります。

【商標・権利表記】
本ソフトウェアおよび関連資料に記載されている会社名・製品名・サービス名は、各社の商標または登録商標です。本ソフトウェアはこれら各社と提携、協賛、または承認されたものではありません。";
    }
}
