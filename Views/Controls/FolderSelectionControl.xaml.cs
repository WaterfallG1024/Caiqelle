using Caiqelle.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.Threading.Tasks;

namespace Caiqelle.Views.Controls
{
    /// <summary>
    /// 中央フローティングハブおよび画面端ノッチ内で共通利用するインライン保存先フォルダ選択コントロール
    /// </summary>
    public sealed partial class FolderSelectionControl : UserControl
    {
        public FolderSelectionViewModel ViewModel { get; }

        private TaskCompletionSource<bool>? _tcs;

        public event Action<bool>? SelectionCompleted;

        public bool IsSelectionActive => _tcs != null && !_tcs.Task.IsCompleted;

        public FolderSelectionControl()
        {
            var app = (App)Application.Current;
            ViewModel = app.Services.GetRequiredService<FolderSelectionViewModel>();
            ViewModel.RequestCloseWithResult = CompleteWithResult;
            ViewModel.RequestRestoreDummyFocus = FocusInitial;

            this.InitializeComponent();
            this.Loaded += (_, _) =>
            {
                if (IsSelectionActive)
                {
                    FocusInitial();
                }
            };
        }

        public void ReloadMappings() => ViewModel.ReloadMappings();

        public void FocusInitial()
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                try
                {
                    if (RootGrid != null)
                    {
                        RootGrid.Focus(FocusState.Programmatic);
                    }
                }
                catch { }
            });
        }

        public Task<bool> BeginImageSelectionAsync(byte[] imageBytes)
        {
            // 既存の未完了待機があればキャンセルしてから開始する
            _tcs?.TrySetResult(false);
            var tcs = new TaskCompletionSource<bool>();
            _tcs = tcs;

            ViewModel.PrepareForShow(imageBytes);
            FocusInitial();
            return tcs.Task;
        }

        public async Task<(bool Confirmed, string FolderPath, string BaseName)> BeginAudioSelectionAsync()
        {
            _tcs?.TrySetResult(false);
            var tcs = new TaskCompletionSource<bool>();
            _tcs = tcs;

            ViewModel.PrepareForAudioShow();
            FocusInitial();

            bool ok = await tcs.Task;
            return (ok, ViewModel.SelectedAudioFolderPath, ViewModel.SelectedAudioBaseName);
        }

        public void CancelActiveSelection()
        {
            if (IsSelectionActive)
            {
                CompleteWithResult(false);
            }
        }

        private void CompleteWithResult(bool result)
        {
            var current = _tcs;
            _tcs = null;
            current?.TrySetResult(result);
            SelectionCompleted?.Invoke(result);
        }

        private void FileNameInput_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter || e.Key == Windows.System.VirtualKey.Escape)
            {
                FocusInitial();
                e.Handled = true;
            }
        }

        private void CreateInput_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                ViewModel.CreateFolderCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.Escape)
            {
                FocusInitial();
                e.Handled = true;
            }
        }

        public bool HandleHostKeyDown(Windows.System.VirtualKey key, object? originalSource)
        {
            if (!IsSelectionActive) return false;

            if (key == Windows.System.VirtualKey.Escape)
            {
                ViewModel.CancelCommand.Execute(null);
                return true;
            }

            if (originalSource is TextBox) return false;

            // Ctrl / Alt / Win 押下時は単キー選択を行わず、Shift 押下時は CharacterReceived に委ねる
            bool hasNonShiftModifier =
                IsKeyDown(Windows.System.VirtualKey.Control) ||
                IsKeyDown(Windows.System.VirtualKey.Menu) ||
                IsKeyDown(Windows.System.VirtualKey.LeftWindows) ||
                IsKeyDown(Windows.System.VirtualKey.RightWindows);
            if (hasNonShiftModifier || IsKeyDown(Windows.System.VirtualKey.Shift))
            {
                return false;
            }

            string keyStr = key.ToString();
            if (keyStr.StartsWith("Number")) keyStr = keyStr.Replace("Number", "");
            if (keyStr.StartsWith("NumberPad")) keyStr = keyStr.Replace("NumberPad", "");

            // JIS/US配列の記号キーを仮想キーコードから変換
            switch ((int)key)
            {
                case 192: keyStr = "@"; break;
                case 219: keyStr = "["; break;
                case 221: keyStr = "]"; break;
                case 189: keyStr = "-"; break;
                case 222: keyStr = "^"; break;
                case 187: keyStr = ";"; break;
                case 186: keyStr = ":"; break;
                case 220: keyStr = "\\"; break;
                case 188: keyStr = ","; break;
                case 190: keyStr = "."; break;
                case 191: keyStr = "/"; break;
                case 226: keyStr = "\\"; break;
            }

            return ViewModel.TrySelectByKey(keyStr);
        }

        private static bool IsKeyDown(Windows.System.VirtualKey key)
        {
            var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key);
            return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
        }

        public bool HandleHostCharacterReceived(char character, object? originalSource)
        {
            if (!IsSelectionActive) return false;
            if (originalSource is TextBox) return false;
            return ViewModel.TrySelectByKey(character.ToString());
        }

        private void Grid_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (HandleHostKeyDown(e.Key, e.OriginalSource))
            {
                e.Handled = true;
            }
        }

        private void Grid_CharacterReceived(UIElement sender, CharacterReceivedRoutedEventArgs e)
        {
            if (HandleHostCharacterReceived((char)e.Character, e.OriginalSource))
            {
                e.Handled = true;
            }
        }
    }
}
