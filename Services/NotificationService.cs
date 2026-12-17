using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System;

namespace Caiqelle.Services
{
    public class NotificationService
    {
        private Views.NotificationWindow? _notificationWindow;
        private Views.SaveProgressToastWindow? _saveProgressWindow;
        private DispatcherQueue? _uiDispatcher;

        public NotificationService()
        {
        }

        /// <summary>
        /// 初回通知時の遅延をなくすため、通知ウィンドウを事前に生成しておく
        /// </summary>
        public void Prewarm()
        {
            _uiDispatcher ??= DispatcherQueue.GetForCurrentThread();
            _notificationWindow ??= new Views.NotificationWindow();
        }

        private DispatcherQueue? ResolveDispatcher()
        {
            var app = Application.Current as App;
            return _uiDispatcher
                ?? _notificationWindow?.DispatcherQueue
                ?? _saveProgressWindow?.DispatcherQueue
                ?? app?.ClipboardOwnerWindow?.DispatcherQueue
                ?? app?.MainWindow?.DispatcherQueue
                ?? DispatcherQueue.GetForCurrentThread();
        }

        private Views.NotificationWindow GetOrCreateNotificationWindow()
        {
            if (_notificationWindow == null)
            {
                var win = new Views.NotificationWindow();
                win.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_notificationWindow, win))
                    {
                        _notificationWindow = null;
                    }
                };
                _notificationWindow = win;
            }
            return _notificationWindow;
        }

        private Views.SaveProgressToastWindow GetOrCreateSaveProgressWindow()
        {
            if (_saveProgressWindow == null)
            {
                var win = new Views.SaveProgressToastWindow();
                win.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_saveProgressWindow, win))
                    {
                        _saveProgressWindow = null;
                    }
                };
                _saveProgressWindow = win;
            }
            return _saveProgressWindow;
        }

        public void ShowNotification(string message, string glyph = "\uE73E", int durationMs = 4000, Action? onClick = null)
        {
            var dispatcher = ResolveDispatcher();
            if (dispatcher == null) return;

            if (!dispatcher.HasThreadAccess)
            {
                dispatcher.TryEnqueue(() =>
                {
                    GetOrCreateNotificationWindow().ShowMessage(message, glyph, durationMs, onClick);
                });
            }
            else
            {
                GetOrCreateNotificationWindow().ShowMessage(message, glyph, durationMs, onClick);
            }
        }

        /// <summary>
        /// 画面右下の保存進捗トーストを表示・更新する
        /// </summary>
        public void ShowSaveProgress(string stageTitle, double progressPercent, Action? onCancelConfirmed = null)
        {
            var dispatcher = ResolveDispatcher();
            if (dispatcher == null) return;

            void Execute()
            {
                GetOrCreateSaveProgressWindow().ShowProgress(stageTitle, progressPercent, onCancelConfirmed);
            }

            if (!dispatcher.HasThreadAccess)
            {
                dispatcher.TryEnqueue(Execute);
            }
            else
            {
                Execute();
            }
        }

        /// <summary>
        /// 画面右下の保存進捗トーストを完了メッセージへシームレスに切り替え、一定時間後に自動で閉じる
        /// </summary>
        public void CompleteSaveProgress(string message, bool isSuccess = true, int durationMs = 4000)
        {
            var dispatcher = ResolveDispatcher();
            if (dispatcher == null) return;

            void Execute()
            {
                GetOrCreateSaveProgressWindow().ShowCompletion(message, isSuccess, durationMs);
            }

            if (!dispatcher.HasThreadAccess)
            {
                dispatcher.TryEnqueue(Execute);
            }
            else
            {
                Execute();
            }
        }

        /// <summary>
        /// 画面右下の保存進捗トーストを非表示にする
        /// </summary>
        public void DismissSaveProgress()
        {
            var dispatcher = ResolveDispatcher();
            if (dispatcher == null) return;

            void Execute()
            {
                _saveProgressWindow?.Dismiss();
            }

            if (!dispatcher.HasThreadAccess)
            {
                dispatcher.TryEnqueue(Execute);
            }
            else
            {
                Execute();
            }
        }
    }
}
