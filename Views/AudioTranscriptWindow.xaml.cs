using System;
using System.Collections.Specialized;
using System.Runtime.InteropServices;
using Caiqelle.Services;
using Caiqelle.Services.Audio;
using Caiqelle.ViewModels;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using WinRT.Interop;

namespace Caiqelle.Views
{
    public sealed partial class AudioTranscriptWindow : Window
    {
        public AudioRewindViewModel ViewModel { get; }

        private readonly IntPtr _hwnd;
        private readonly AppWindow _appWindow;
        private readonly ThemeService? _themeService;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        public AudioTranscriptWindow(AudioRewindViewModel viewModel, ThemeService? themeService)
        {
            ViewModel = viewModel;
            _themeService = themeService;

            InitializeComponent();

            ExtendsContentIntoTitleBar = true;
            SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
            _themeService?.RegisterWindow(this, RootGrid);

            _hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);

            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsResizable = false;
                presenter.IsAlwaysOnTop = true;
            }

            // Windows 11 標準角丸＆フレーム拡張
            int cornerPref = 2; // DWMWCP_ROUND
            NativeMethods.DwmSetWindowAttribute(_hwnd, 33, ref cornerPref, sizeof(int));
            var margins = new NativeMethods.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            NativeMethods.DwmExtendFrameIntoClientArea(_hwnd, ref margins);
            NativeMethods.RemoveWindowBorder(_hwnd);

            ViewModel.TranscriptSegments.CollectionChanged += OnTranscriptSegmentsChanged;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ViewModel.IsTranscriptWindowOpen = true;
            StartLiveDotPulseAnimation();
            Closed += OnWindowClosed;
        }

        private void StartLiveDotPulseAnimation()
        {
            var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(LivePulseDot);
            var compositor = visual.Compositor;
            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0.0f, 0.35f);
            opacityAnim.InsertKeyFrame(0.5f, 1.0f);
            opacityAnim.InsertKeyFrame(1.0f, 0.35f);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(1400);
            opacityAnim.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;
            visual.StartAnimation("Opacity", opacityAnim);
        }

        /// <summary>
        /// プレビューウィンドウの右横に同じ高さで配置・同期する
        /// </summary>
        public void DockNextTo(Windows.Graphics.PointInt32 ownerPos, Windows.Graphics.SizeInt32 ownerSize)
        {
            double dpiScale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
            if (dpiScale <= 0) dpiScale = 1.0;

            int gap = (int)Math.Round(12 * dpiScale);
            int panelWidth = (int)Math.Round(440 * dpiScale);
            int targetHeight = Math.Max((int)Math.Round(360 * dpiScale), ownerSize.Height);
            int targetX = ownerPos.X + ownerSize.Width + gap;
            int targetY = ownerPos.Y;

            // モニターのワークエリア右端からはみ出す場合は画面内へ収める
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
            var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
            if (displayArea != null)
            {
                var wa = displayArea.WorkArea;
                if (targetX + panelWidth > wa.X + wa.Width)
                {
                    int leftCandidate = ownerPos.X - panelWidth - gap;
                    if (leftCandidate >= wa.X)
                    {
                        targetX = leftCandidate;
                    }
                    else
                    {
                        targetX = Math.Max(wa.X, wa.X + wa.Width - panelWidth);
                    }
                }
            }

            _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(targetX, targetY, panelWidth, targetHeight));
        }

        public void ShowDocked()
        {
            // WinUI 3 の XAML アイランド・バインディングをクリック不要で即座に稼働させるため必ず Activate() を実行する
            _appWindow.Show();
            Activate();
            // Activate 後にフレームスタイルが復元されるのを防ぎ、SWP_FRAMECHANGED(0x0020) で上部余白を完全に除去する
            NativeMethods.RemoveWindowBorder(_hwnd);
            SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0020 | 0x0040);
        }

        private void OnTranscriptSegmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if ((e.Action == NotifyCollectionChangedAction.Add || e.Action == NotifyCollectionChangedAction.Replace)
                && ViewModel.TranscriptSegments.Count > 0)
            {
                ScrollToLatestTranscript();
            }
        }

        private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AudioRewindViewModel.LiveDraftText)
                && !string.IsNullOrEmpty(ViewModel.LiveDraftText))
            {
                ScrollToLatestTranscript();
            }
        }

        /// <summary>
        /// 文字起こし中は常に最新のテキストが優先表示されるよう、ListView 内部の ScrollViewer を最下部へスクロールする
        /// </summary>
        private void ScrollToLatestTranscript()
        {
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                try
                {
                    var scrollViewer = FindDescendantScrollViewer(TranscriptSegmentList);
                    if (scrollViewer != null)
                    {
                        scrollViewer.ChangeView(null, scrollViewer.ScrollableHeight, null, disableAnimation: false);
                    }
                    else if (ViewModel.TranscriptSegments.Count > 0)
                    {
                        TranscriptSegmentList.ScrollIntoView(ViewModel.TranscriptSegments[^1]);
                    }
                }
                catch { }
            });
        }

        private static Microsoft.UI.Xaml.Controls.ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
        {
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is Microsoft.UI.Xaml.Controls.ScrollViewer sv) return sv;
                var found = FindDescendantScrollViewer(child);
                if (found != null) return found;
            }
            return null;
        }

        private void TranscriptSegmentList_ItemClick(object sender, Microsoft.UI.Xaml.Controls.ItemClickEventArgs e)
        {
            if (e.ClickedItem is AudioTranscriptSegment seg)
            {
                ViewModel.SeekToSegment(seg);
            }
        }

        private void TranscriptSegmentList_ContainerContentChanging(
            Microsoft.UI.Xaml.Controls.ListViewBase sender,
            Microsoft.UI.Xaml.Controls.ContainerContentChangingEventArgs args)
        {
            if (args.InRecycleQueue || args.ItemContainer == null) return;
            ApplyHighlightToContainer(args.ItemContainer, ViewModel.TranscriptSearchQuery);
        }

        private void RefreshAllSearchHighlights()
        {
            string query = ViewModel.TranscriptSearchQuery;
            int count = TranscriptSegmentList.Items.Count;
            for (int i = 0; i < count; i++)
            {
                if (TranscriptSegmentList.ContainerFromIndex(i) is DependencyObject container)
                {
                    ApplyHighlightToContainer(container, query);
                }
            }
        }

        private static void ApplyHighlightToContainer(DependencyObject container, string query)
        {
            ApplyHighlightRecursive(container, query);
        }

        private static void ApplyHighlightRecursive(DependencyObject root, string query)
        {
            int childCount = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < childCount; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is Microsoft.UI.Xaml.Controls.TextBlock tb
                    && (tb.Name == "SegmentBodyText" || tb.Name == "SegmentSpeakerText"))
                {
                    ApplyTextHighlight(tb, query);
                }
                else
                {
                    ApplyHighlightRecursive(child, query);
                }
            }
        }

        private static void ApplyTextHighlight(Microsoft.UI.Xaml.Controls.TextBlock textBlock, string query)
        {
            textBlock.TextHighlighters.Clear();
            if (string.IsNullOrWhiteSpace(query) || string.IsNullOrEmpty(textBlock.Text)) return;

            string text = textBlock.Text;
            string needle = query.Trim();
            if (needle.Length == 0) return;

            var highlighter = new Microsoft.UI.Xaml.Documents.TextHighlighter
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(190, 255, 214, 10)),
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 16, 16))
            };

            int pos = 0;
            while (pos < text.Length)
            {
                int idx = text.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) break;
                highlighter.Ranges.Add(new Microsoft.UI.Xaml.Documents.TextRange
                {
                    StartIndex = idx,
                    Length = needle.Length
                });
                pos = idx + needle.Length;
            }

            if (highlighter.Ranges.Count > 0)
            {
                textBlock.TextHighlighters.Add(highlighter);
            }
        }

        private async void SaveTranscriptButton_Click(object sender, RoutedEventArgs e)
        {
            await ViewModel.SaveTranscriptAsync(_hwnd);
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void SearchToggleButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.ToggleTranscriptSearchCommand.Execute(null);
            if (ViewModel.IsTranscriptSearchVisible)
            {
                DispatcherQueue?.TryEnqueue(() => TranscriptSearchBox.Focus(FocusState.Programmatic));
            }
            else
            {
                DispatcherQueue?.TryEnqueue(RefreshAllSearchHighlights);
            }
        }

        private void TranscriptSearchBox_TextChanged(object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e)
        {
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RefreshAllSearchHighlights);
        }

        private void SpeakerBadgeButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Microsoft.UI.Xaml.Controls.Button btn || btn.Tag is not string oldName || string.IsNullOrWhiteSpace(oldName))
            {
                return;
            }

            var input = new Microsoft.UI.Xaml.Controls.TextBox
            {
                Text = oldName,
                PlaceholderText = "新しい話者名",
                MinWidth = 170
            };
            var flyout = new Microsoft.UI.Xaml.Controls.Flyout();
            var applyBtn = new Microsoft.UI.Xaml.Controls.Button
            {
                Content = "一括変更",
                HorizontalAlignment = HorizontalAlignment.Right
            };

            void Commit()
            {
                ViewModel.RenameSpeaker(oldName, input.Text);
                flyout.Hide();
            }

            applyBtn.Click += (_, _) => Commit();
            input.KeyDown += (_, ke) =>
            {
                if (ke.Key == Windows.System.VirtualKey.Enter)
                {
                    ke.Handled = true;
                    Commit();
                }
            };

            var panel = new Microsoft.UI.Xaml.Controls.StackPanel { Spacing = 8 };
            panel.Children.Add(input);
            panel.Children.Add(applyBtn);
            flyout.Content = panel;
            flyout.ShowAt(btn);
            input.SelectAll();
            input.Focus(FocusState.Programmatic);
        }

        private void RootGrid_DragOver(object sender, DragEventArgs e)
        {
            if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            }
        }

        private async void RootGrid_Drop(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items)
            {
                if (item is Windows.Storage.StorageFile file)
                {
                    string ext = System.IO.Path.GetExtension(file.Path);
                    if (ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
                    {
                        await ViewModel.TranscribeAudioFilePathAsync(file.Path);
                        break;
                    }
                }
            }
        }

        private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            bool isCtrlDown = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;

            if (isCtrlDown && e.Key == Windows.System.VirtualKey.C)
            {
                if (TryCopySelectedTranscriptText(TranscriptSegmentList))
                {
                    e.Handled = true;
                    return;
                }
            }

            if (isCtrlDown && e.Key == Windows.System.VirtualKey.F)
            {
                if (!ViewModel.IsTranscriptSearchVisible)
                {
                    ViewModel.IsTranscriptSearchVisible = true;
                }
                DispatcherQueue?.TryEnqueue(() => TranscriptSearchBox.Focus(FocusState.Programmatic));
                e.Handled = true;
                return;
            }

            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                if (ViewModel.IsTranscriptSearchVisible)
                {
                    ViewModel.ToggleTranscriptSearchCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
                Close();
                e.Handled = true;
            }
        }

        private static bool TryCopySelectedTranscriptText(DependencyObject root)
        {
            string? selected = FindSelectedTextRecursive(root);
            if (string.IsNullOrEmpty(selected)) return false;

            try
            {
                var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
                pkg.SetText(selected);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string? FindSelectedTextRecursive(DependencyObject root)
        {
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is Microsoft.UI.Xaml.Controls.TextBlock tb && !string.IsNullOrEmpty(tb.SelectedText))
                {
                    return tb.SelectedText;
                }
                string? nested = FindSelectedTextRecursive(child);
                if (!string.IsNullOrEmpty(nested)) return nested;
            }
            return null;
        }

        private void OnWindowClosed(object sender, WindowEventArgs args)
        {
            ViewModel.TranscriptSegments.CollectionChanged -= OnTranscriptSegmentsChanged;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.OnTranscriptWindowClosed();
        }
    }
}
