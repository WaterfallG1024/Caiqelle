using Microsoft.UI.Xaml;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Threading;
using System.Threading.Tasks;
using Caiqelle.Services;
using Velopack;

namespace Caiqelle
{
    public static class Program
    {
        public static bool IsBackgroundStart { get; private set; }
        public static readonly System.Diagnostics.Stopwatch StartupStopwatch = System.Diagnostics.Stopwatch.StartNew();

        [global::System.Runtime.InteropServices.DllImport("Microsoft.ui.xaml.dll")]
        private static extern void XamlCheckProcessRequirements();

        [global::System.STAThreadAttribute]
        static void Main(string[] args)
        {
            // Velopack の起動時フック（インストール・更新・アンインストール処理）
            VelopackApp.Build()
                .OnFirstRun((v) => {
                    // 初回インストール直後の処理
                })
                .Run();

            if (args != null && args.Length > 0 && args[0] == "--background")
            {
                IsBackgroundStart = true;
            }

            XamlCheckProcessRequirements();

            const string mutexName = @"Local\Caiqelle_SingleInstance_Mutex";
            const string eventName = @"Local\Caiqelle_ShowWindowEvent";
            System.Threading.Mutex? mutex = null;
            bool isFirstInstance = false;

            try
            {
                mutex = new System.Threading.Mutex(true, mutexName, out isFirstInstance);
            }
            catch
            {
                isFirstInstance = false;
            }

            if (!isFirstInstance)
            {
                if (System.Threading.EventWaitHandle.TryOpenExisting(eventName, out var existingEvent))
                {
                    existingEvent.Set();
                }
                return;
            }

            global::WinRT.ComWrappersSupport.InitializeComWrappers();
            global::Microsoft.UI.Xaml.Application.Start((p) => {
                var context = new global::Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(global::Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
                global::System.Threading.SynchronizationContext.SetSynchronizationContext(context);
                new App();
            });

            mutex?.ReleaseMutex();
        }
    }

    public partial class App : Application
    {
        public Window? MainWindow => _mainWindow;
        public Window? ClipboardOwnerWindow => _hiddenTrayWindow ?? _mainWindow;
        public bool IsShuttingDown { get; private set; }

        private MainWindow? _mainWindow;
        private Window? _hiddenTrayWindow;
        private EventWaitHandle? _showEvent;
        private int _floatingShowGeneration = 0;
        private bool _isPreparingFloating = false;
        private long _appCtorElapsedMs = 0;
        private bool _isRecorderBridgeInitialized = false;
        public IServiceProvider Services { get; }

        private static void WriteStartupPerfLog(long appCtorMs, long trayReadyMs, long phase2aMs)
        {
            try
            {
                string logDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Caiqelle");
                System.IO.Directory.CreateDirectory(logDir);
                string mode = Program.IsBackgroundStart ? "background" : "foreground";
                long osUptimeSec = Environment.TickCount64 / 1000;
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Mode={mode} OsUptime={osUptimeSec}s AppCtor={appCtorMs}ms TrayReady={trayReadyMs}ms Phase2a={phase2aMs}ms{Environment.NewLine}";
                string logPath = System.IO.Path.Combine(logDir, "startup_perf.log");
                // ログ肥大化を防ぐため 64KB を超えたら切り詰める
                if (System.IO.File.Exists(logPath) && new System.IO.FileInfo(logPath).Length > 65536)
                {
                    System.IO.File.WriteAllText(logPath, line);
                }
                else
                {
                    System.IO.File.AppendAllText(logPath, line);
                }
            }
            catch { }
        }

        private static void WriteSanitizedCrashLog(string phase, Exception? ex)
        {
            try
            {
                string logDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Caiqelle");
                System.IO.Directory.CreateDirectory(logDir);
                string version = typeof(App).Assembly.GetName().Version?.ToString() ?? "unknown";
                string typeName = ex?.GetType().FullName ?? "UnknownException";
                int hresult = ex?.HResult ?? 0;
                string summary = $"[{DateTime.UtcNow:O}] Phase={phase} Version={version} Exception={typeName} HResult=0x{hresult:X8}";
                System.IO.File.WriteAllText(System.IO.Path.Combine(logDir, "crash_log.txt"), summary);
            }
            catch { }
        }

        public App()
        {
            this.UnhandledException += (s, e) =>
            {
                WriteSanitizedCrashLog("UnhandledException", e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                WriteSanitizedCrashLog("AppDomainUnhandled", e.ExceptionObject as Exception);
            };
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                WriteSanitizedCrashLog("UnobservedTaskException", e.Exception);
                e.SetObserved();
            };

            Services = ConfigureServices();
            InitializeComponent();

            // 前回の異常終了等で残留した長時間録音の一時パートファイルをバックグラウンドで掃除する
            _ = Task.Run(ViewModels.AudioRewindViewModel.CleanupOrphanedTempRecordingParts);

            const string eventName = @"Local\Caiqelle_ShowWindowEvent";

            // IPCスレッドの開始
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
            Task.Run(() =>
            {
                while (true)
                {
                    _showEvent.WaitOne();

                    var dispatcher = _hiddenTrayWindow?.DispatcherQueue ?? _mainWindow?.DispatcherQueue;
                    if (dispatcher != null)
                    {
                        dispatcher.TryEnqueue(() =>
                        {
                            PositionAndShowWindow();
                        });
                    }
                }
            });

            // Start global hook
            var hookService = Services.GetRequiredService<HookService>();
            var settings = Services.GetRequiredService<SettingsManager>();
            hookService.IsHijackPrintScreen = settings.IsHijackPrintScreen;
            hookService.IsHijackWinShiftS = settings.IsHijackWinShiftS;
            hookService.IsRewindEnabled = settings.IsRewindEnabled;
            hookService.IsAudioRewindEnabled = settings.IsAudioRewindEnabled;
            hookService.RewindToggleShortcut = settings.RewindToggleShortcut;
            hookService.AudioRewindToggleShortcut = settings.AudioRewindToggleShortcut;
            // CaiqelleBar は Alt + PrintScreen に一本化するためカスタムショートカットは無効化
            hookService.CaiqelleBarToggleShortcut = null;
            hookService.AutoCopyToggleShortcut = settings.AutoCopyToggleShortcut;
            hookService.OnKeyPressed += HookService_OnKeyPressed;
            hookService.Start();
            _appCtorElapsedMs = Program.StartupStopwatch.ElapsedMilliseconds;
        }

        public CaptureManager? CaptureManager { get; private set; }
        private Views.EditorWindow? _editorWindow;
        private Views.RewindWindow? _rewindWindow;

        private MainWindow GetMainWindow() => _mainWindow ??= new MainWindow();



        private void HookService_OnKeyPressed(CapturedKey key)
        {
            var dispatcher = _hiddenTrayWindow?.DispatcherQueue ?? _mainWindow?.DispatcherQueue;
            if (dispatcher == null) return;

            dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    if (key == CapturedKey.OpenDashboard)
                    {
                        // Ctrl + PrtSc は廃止（内部でのキー取得処理のみ維持）
                        return;
                    }

                    if (key == CapturedKey.ToggleRewind)
                    {
                        var rewindService = Services.GetRequiredService<RewindService>();
                        var settings = Services.GetRequiredService<SettingsManager>();
                        var notificationService = Services.GetRequiredService<NotificationService>();

                        if (!settings.IsRewindEnabled)
                        {
                            notificationService.ShowNotification("リワインド機能が無効です", "\uE7BA");
                            return;
                        }

                        if (rewindService.IsRunning && !rewindService.IsPaused)
                        {
                            rewindService.Pause();
                            notificationService.ShowNotification("リワインドを一時停止しました", "\uE71A");
                        }
                        else
                        {
                            // バッファを保持したまま再開
                            if (rewindService.IsRunning)
                            {
                                rewindService.Resume();
                            }
                            else
                            {
                                rewindService.Start(clearBuffer: false);
                            }
                            if (rewindService.IsRunning && !rewindService.IsPaused)
                            {
                                notificationService.ShowNotification("リワインドを再開しました", "\uE7C8");
                            }
                        }
                        return;
                    }

                    if (key == CapturedKey.DismissCaiqelleBar)
                    {
                        DismissCaiqelleBarFromEsc();
                        return;
                    }

                    if (key == CapturedKey.ToggleAudioRewind)
                    {
                        var audioRewindService = Services.GetRequiredService<Services.Audio.AudioRewindService>();
                        var settings = Services.GetRequiredService<SettingsManager>();
                        var notificationService = Services.GetRequiredService<NotificationService>();

                        if (!settings.IsAudioRewindEnabled)
                        {
                            notificationService.ShowNotification("自動録音機能が無効です", "\uE7BA");
                            return;
                        }

                        if (audioRewindService.IsRunning && !audioRewindService.IsPaused)
                        {
                            audioRewindService.Pause();
                            notificationService.ShowNotification("自動録音を一時停止しました", "\uE71A");
                        }
                        else
                        {
                            if (audioRewindService.IsRunning)
                            {
                                audioRewindService.Resume();
                            }
                            else
                            {
                                audioRewindService.Start(clearBuffer: false);
                            }
                            if (audioRewindService.IsRunning && !audioRewindService.IsPaused)
                            {
                                notificationService.ShowNotification("自動録音を再開しました", "\uE7C8");
                            }
                        }
                        return;
                    }

                    if (key == CapturedKey.ToggleAutoCopy)
                    {
                        var settings = Services.GetRequiredService<SettingsManager>();
                        var notificationService = Services.GetRequiredService<NotificationService>();
                        settings.IsAutoCopyToClipboard = !settings.IsAutoCopyToClipboard;
                        settings.SaveSettings();
                        settings.NotifyAutoCopyChanged();
                        notificationService.ShowNotification(
                            settings.IsAutoCopyToClipboard ? "自動クリップボードコピーを ON にしました" : "自動クリップボードコピーを OFF にしました",
                            "\uE8C8");
                        return;
                    }

                    if (key == CapturedKey.ShiftPrintScreen)
                    {
                        OpenScreenRewindWindow();
                    }
                    else if (key == CapturedKey.AltPrintScreen)
                    {
                        ToggleCaiqelleBarFromShortcut();
                    }
                    else if (key == CapturedKey.PrintScreen || key == CapturedKey.WinShiftS)
                    {
                        var mainWin = GetMainWindow();
                        if (!mainWin.IsWindowVisible)
                        {
                            if (_isPreparingFloating) return;
                            _isPreparingFloating = true;
                            int showGen = ++_floatingShowGeneration;
                            try
                            {
                                // ウィンドウ表示でフォーカスが移動してタスクトレイやメニューが閉じる前に画面を事前スナップショットする
                                if (CaptureManager != null)
                                {
                                    await CaptureManager.PreparePrefrozenSnapshotAsync();
                                }
                                if (showGen != _floatingShowGeneration)
                                {
                                    CaptureManager?.ClearPrefrozenSnapshot();
                                    return;
                                }
                                mainWin.ShowLauncherAnimated();
                                var hookService = Services.GetRequiredService<HookService>();
                                hookService.IsFloatingUiActive = true;
                            }
                            finally
                            {
                                _isPreparingFloating = false;
                            }
                        }
                        else if (mainWin.CurrentMode != MainHubMode.Launcher)
                        {
                            CaptureManager?.ClearPrefrozenSnapshot();
                            mainWin.ShowLauncherAnimated();
                        }
                    }
                    else if (key == CapturedKey.Esc)
                    {
                        _floatingShowGeneration++;
                        _mainWindow?.CloseWithAnimation();
                        CaptureManager?.CancelCapture();
                    }
                    else if (key == CapturedKey.ActionApply)
                    {
                        Services.GetRequiredService<CaiqelleBarManager>().TriggerActionApply();
                    }
                    else if (key == CapturedKey.ActionDismiss)
                    {
                        Services.GetRequiredService<CaiqelleBarManager>().TriggerActionDismiss();
                    }
                    else if (key == CapturedKey.R)
                    {
                        CaptureManager?.ClearPrefrozenSnapshot();
                        _mainWindow?.HideInstantlyAndClose();
                        OpenScreenRewindWindow();
                    }
                    else if (key == CapturedKey.A)
                    {
                        CaptureManager?.ClearPrefrozenSnapshot();
                        _mainWindow?.HideInstantlyAndClose();
                        OpenAudioRewindWindow();
                    }
                    else if (key == CapturedKey.T)
                    {
                        CaptureManager?.ClearPrefrozenSnapshot();
                        _mainWindow?.HideInstantlyAndClose();
                        Services.GetRequiredService<NotificationService>().ShowNotification("翻訳機能は現在準備中です", "\uE8C1");
                    }
                    else if (key == CapturedKey.V)
                    {
                        CaptureManager?.ClearPrefrozenSnapshot();
                        _mainWindow?.HideInstantlyAndClose();
                        Services.GetRequiredService<NotificationService>().ShowNotification("画面録画機能は現在準備中です", "\uE714");
                    }
                    else if (key == CapturedKey.C || key == CapturedKey.W || key == CapturedKey.F || key == CapturedKey.E || key == CapturedKey.P || key == CapturedKey.L)
                    {
                        System.Diagnostics.Debug.WriteLine($"Action: {key}");
                        _mainWindow?.HideInstantlyAndClose();

                        if (CaptureManager != null)
                        {
                            await CaptureManager.StartCaptureAsync(key);
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[App] HookService_OnKeyPressed error: {ex.Message}");
                }
            });
        }

        private IServiceProvider ConfigureServices()
        {
            var services = new ServiceCollection();
            services.AddSingleton<SettingsManager>();
            services.AddSingleton<ThemeService>();
            services.AddSingleton<Services.Rendering.FrostBackdropService>();
            services.AddSingleton<RewindService>();
            services.AddSingleton<Services.Audio.AudioRewindService>();
            services.AddSingleton<Services.Audio.AudioExportService>();
            services.AddSingleton<Services.Audio.SherpaModelManager>();
            services.AddSingleton<Services.Audio.IAudioTranscriptionService, Services.Audio.SherpaTranscriptionService>();
            services.AddSingleton<Services.Translation.TranslationModelManager>();
            services.AddSingleton<Services.Translation.ILocalTranslationEngine, Services.Translation.M2M100OnnxTranslationEngineStub>();
            services.AddSingleton<Services.Translation.ITranslationService, Services.Translation.TranslationService>();
            services.AddSingleton<HookService>();
            services.AddSingleton<ScreenshotService>();
            services.AddSingleton<OcrService>();
            services.AddSingleton<ActionService>();
            services.AddSingleton<StartupService>();
            services.AddSingleton<NotificationService>();
            services.AddSingleton<ClipboardService>();
            services.AddSingleton<StickyTextService>();
            services.AddSingleton<UpdateService>();
            services.AddSingleton<CaiqelleBarManager>();
            services.AddTransient<ViewModels.MainViewModel>();
            services.AddTransient<ViewModels.FolderSelectionViewModel>();
            services.AddTransient<ViewModels.FloatingViewModel>();
            services.AddTransient<ViewModels.EditorViewModel>();
            services.AddSingleton<ViewModels.AudioRewindViewModel>();
            return services.BuildServiceProvider();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private static System.Drawing.Icon LoadTrayIcon()
        {
            try
            {
                // .ico が存在する場合は直接読み込み、GDI+ ビットマップ変換を回避して起動を高速化
                string icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Caiqelle.ico");
                if (System.IO.File.Exists(icoPath))
                {
                    return new System.Drawing.Icon(icoPath);
                }

                string pngPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Square44x44Logo.scale-200.png");
                if (System.IO.File.Exists(pngPath))
                {
                    using var bmp = new System.Drawing.Bitmap(pngPath);
                    IntPtr hIcon = bmp.GetHicon();
                    try
                    {
                        using var tempIcon = System.Drawing.Icon.FromHandle(hIcon);
                        return (System.Drawing.Icon)tempIcon.Clone();
                    }
                    finally
                    {
                        DestroyIcon(hIcon);
                    }
                }
            }
            catch { }

            return System.Drawing.SystemIcons.Application;
        }

        private H.NotifyIcon.TaskbarIcon? _trayIcon;

        protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            try
            {
                // === Phase 1: トレイアイコン表示・ホットキー受付までの最優先パス ===
                var settings = Services.GetRequiredService<SettingsManager>();
                // テーマカラー・アプリテーマ・UI デザイン（デフォルト / フロスト）を起動時に同期適用
                Services.GetRequiredService<ThemeService>().ApplyTheme(settings.AccentTheme, settings.AppThemeMode, settings.UiDesignStyle);
                if (settings.UiDesignStyle == UiDesignStyle.Frost)
                {
                    // フロスト設定時はバックグラウンドで事前生成し、初回表示の待機時間をなくす
                    Services.GetService<Services.Rendering.FrostBackdropService>()?.RequestBackgroundGeneration();
                }

                // Instantiate a hidden window to provide a XamlRoot and DispatcherQueue for the background logic
                _hiddenTrayWindow = new Views.HiddenTrayWindow();

                // 軽量な CaptureManager 初期化（内部ウィンドウはアイドル時に段階分散して事前生成）
                CaptureManager = new CaptureManager(Services.GetRequiredService<ScreenshotService>());

                // トレイアイコンの初期化（右クリックメニューはWin32ネイティブで処理）
                _trayIcon = new H.NotifyIcon.TaskbarIcon
                {
                    // TODO: Caiqelle用アイコンを用意したら差し替える
                    Icon = LoadTrayIcon(),
                    ToolTipText = "Caiqelle",
                };

                var leftClickCommand = new Microsoft.UI.Xaml.Input.XamlUICommand();
                leftClickCommand.ExecuteRequested += (s, e) => { TrayLeftClick(s, null!); };
                _trayIcon.LeftClickCommand = leftClickCommand;

                // 右クリック時にWin32ネイティブメニューを表示
                var rightClickCommand = new Microsoft.UI.Xaml.Input.XamlUICommand();
                rightClickCommand.ExecuteRequested += (s, e) => { ShowNativeTrayContextMenu(); };
                _trayIcon.RightClickCommand = rightClickCommand;

                try
                {
                    _trayIcon.ForceCreate();
                }
                catch (Exception trayEx)
                {
                    System.Diagnostics.Debug.WriteLine($"[App] TaskbarIcon.ForceCreate failed: {trayEx.Message}");
                }

                long trayReadyMs = Program.StartupStopwatch.ElapsedMilliseconds;

                if (!Program.IsBackgroundStart)
                {
                    // Show MainWindow if not started in background mode
                    var dispatcher = _hiddenTrayWindow?.DispatcherQueue;
                    dispatcher?.TryEnqueue(() =>
                    {
                        PositionAndShowWindow();
                    });
                }

                // === Phase 2: 重いサービス初期化・Prewarm・メンテ処理を段階的にバックグラウンド実行 ===
                var uiQueue = _hiddenTrayWindow?.DispatcherQueue;
                if (uiQueue != null)
                {
                    _ = Task.Run(async () =>
                    {
                        // Phase 2a (+800ms): 常駐バックグラウンドサービスの起動と UI 連携
                        await Task.Delay(800);

                        if (settings.IsRewindEnabled)
                        {
                            try
                            {
                                var rewindService = Services.GetRequiredService<RewindService>();
                                rewindService.Start();
                            }
                            catch { }
                        }

                        if (settings.IsAudioRewindEnabled)
                        {
                            try
                            {
                                var audioRewindService = Services.GetRequiredService<Services.Audio.AudioRewindService>();
                                audioRewindService.Start();
                            }
                            catch { }
                        }

                        uiQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                        {
                            try
                            {
                                // 通常レコーダー起動時のみ CaiqelleBar を表示する連動ブリッジを初期化
                                InitializeRecorderCaiqelleBarBridge();

                                // 保存有効かつ「Sticky Text起動時に復元」がOFFの場合は、自動復元
                                if (settings.IsStickyTextSaveEnabled && !settings.IsStickyTextRestoreOnOpen && settings.SavedStickyTexts.Count > 0)
                                {
                                    Services.GetRequiredService<StickyTextService>().RestoreSavedStickyTexts();
                                }

                                // ActionService（UIA＋OCR ハイブリッド＆プロンプト検知＆画面端ノッチ確認表示）を起動・連携
                                var actionService = Services.GetRequiredService<ActionService>();
                                var actionHookService = Services.GetRequiredService<HookService>();
                                var barManager = Services.GetRequiredService<CaiqelleBarManager>();
                                actionService.IsPillCurrentlyVisible = () => barManager.IsActionVisible;
                                actionHookService.OnRawKeyDown += actionService.HandleRawKeyDown;
                                actionService.DetectionReady += (ctx) =>
                                {
                                    uiQueue.TryEnqueue(() =>
                                    {
                                        try
                                        {
                                            barManager.ShowActionContext(ctx, actionService, actionHookService);
                                        }
                                        catch { }
                                    });
                                };
                                actionService.ContextInvalidated += () =>
                                {
                                    uiQueue.TryEnqueue(() =>
                                    {
                                        try { barManager.HideActionContext(immediate: false); } catch { }
                                    });
                                };
                                actionService.StartMonitoring();
                            }
                            catch { }

                            long phase2aMs = Program.StartupStopwatch.ElapsedMilliseconds;
                            _ = Task.Run(() => WriteStartupPerfLog(_appCtorElapsedMs, trayReadyMs, phase2aMs));
                        });

                        // Phase 2b (+2500ms 相当): メインウィンドウ・通知・キャプチャオーバーレイを段階分散生成
                        await Task.Delay(1700);
                        uiQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                        {
                            try { _ = GetMainWindow(); } catch { }
                        });
                        await Task.Delay(120);
                        uiQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                        {
                            try { Services.GetService<NotificationService>()?.Prewarm(); } catch { }
                        });
                        for (int step = 0; step < 2; step++)
                        {
                            int s = step;
                            await Task.Delay(120);
                            uiQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                            {
                                try { CaptureManager?.PrewarmStep(s); } catch { }
                            });
                        }

                        // Phase 2c (+15s 相当): スタートアップタスク整合性検証＆自動更新ループ開始
                        await Task.Delay(12000);
                        if (settings.IsRunAtStartup)
                        {
                            try
                            {
                                var startupService = Services.GetRequiredService<StartupService>();
                                startupService.EnsureRunAtStartupIfNeeded();
                            }
                            catch { }
                        }

                        try
                        {
                            var updateService = Services.GetRequiredService<UpdateService>();
                            updateService.StartAutoUpdateLoop();
                        }
                        catch { }
                    });
                }
            }
            catch (Exception ex)
            {
                WriteSanitizedCrashLog("OnLaunched", ex);
                throw;
            }
        }

        private void TrayLeftClick(object sender, RoutedEventArgs e)
        {
            var dispatcher = _hiddenTrayWindow?.DispatcherQueue ?? _mainWindow?.DispatcherQueue;
            dispatcher?.TryEnqueue(() =>
            {
                PositionAndShowWindow();
            });
        }

        // Win32ネイティブのコンテキストメニューを表示
        private void ShowNativeTrayContextMenu()
        {
            const int IDM_CHECK_UPDATE = 1003;
            const int IDM_RESTART = 1002;
            const int IDM_EXIT = 1001;

            IntPtr hMenu = CreatePopupMenu();
            AppendMenuW(hMenu, 0x0000 /* MF_STRING */, IDM_CHECK_UPDATE, "更新を確認");
            AppendMenuW(hMenu, 0x0000 /* MF_STRING */, IDM_RESTART, "再起動");
            AppendMenuW(hMenu, 0x0000 /* MF_STRING */, IDM_EXIT, "終了");

            // カーソル位置を取得
            GetCursorPos(out POINT pt);

            // フォアグラウンドに設定しないとメニューが表示されない場合がある
            var hwnd = _hiddenTrayWindow != null
                ? WinRT.Interop.WindowNative.GetWindowHandle(_hiddenTrayWindow)
                : IntPtr.Zero;
            if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);

            int cmd = TrackPopupMenu(hMenu, 0x0100 /* TPM_RETURNCMD */, pt.X, pt.Y, 0, hwnd, IntPtr.Zero);
            DestroyMenu(hMenu);

            if (cmd == IDM_CHECK_UPDATE)
            {
                var dispatcher = _hiddenTrayWindow?.DispatcherQueue ?? _mainWindow?.DispatcherQueue;
                dispatcher?.TryEnqueue(async () =>
                {
                    var updateService = Services.GetService<UpdateService>();
                    var notificationService = Services.GetService<NotificationService>();
                    if (updateService == null) return;

                    try
                    {
                        notificationService?.ShowNotification("更新を確認しています...", "\uE895");
                        var (hasUpdate, message) = await updateService.CheckAndDownloadManualAsync();
                        if (hasUpdate)
                        {
                            notificationService?.ShowNotification(
                                string.IsNullOrWhiteSpace(message) ? "新しいバージョンが利用可能です" : message,
                                "\uE896",
                                6000,
                                () => GetMainWindow().ShowManagementTab(Caiqelle.ViewModels.MainTab.Settings));
                        }
                        else
                        {
                            notificationService?.ShowNotification(
                                string.IsNullOrWhiteSpace(message) ? "最新バージョンです" : message,
                                "\uE73E");
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[App] Manual update check failed: {ex.Message}");
                        notificationService?.ShowNotification("更新の確認に失敗しました", "\uE7BA");
                    }
                });
            }
            else if (cmd == IDM_RESTART)
            {
                var updateService = Services.GetService<UpdateService>();
                if (updateService != null && updateService.HasPendingUpdate)
                {
                    CleanupBeforeExit(schedulePendingUpdate: false);
                    updateService.ApplyUpdateAndRestart();
                }
                else
                {
                    CleanupBeforeExit();
                    updateService?.RestartApplication();
                }
            }
            else if (cmd == IDM_EXIT)
            {
                CleanupBeforeExit();
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            }
        }

        /// <summary>
        /// 終了・再起動前に常駐サービスやトレイアイコン・未保存付箋を安全に保存・解放する
        /// </summary>
        public void CleanupBeforeExit(bool schedulePendingUpdate = true)
        {
            IsShuttingDown = true;
            try { Services.GetService<StickyTextService>()?.SaveAllStates(); } catch { }
            try { _trayIcon?.Dispose(); } catch { }
            try { Services.GetService<HookService>()?.Stop(); } catch { }
            try { Services.GetService<RewindService>()?.Stop(clearBuffer: false); } catch { }
            try { Services.GetService<CaiqelleBarManager>()?.Dispose(); } catch { }
            try { Services.GetService<ViewModels.AudioRewindViewModel>()?.Dispose(); } catch { }
            try { Services.GetService<Services.Audio.AudioRewindService>()?.Dispose(); } catch { }
            try { Services.GetService<Services.Audio.AudioExportService>()?.Dispose(); } catch { }
            try { Services.GetService<ActionService>()?.Dispose(); } catch { }
            try { Services.GetService<Services.Translation.ITranslationService>()?.Dispose(); } catch { }
            try { Services.GetService<Services.Rendering.FrostBackdropService>()?.Dispose(); } catch { }
            try { Services.GetService<OcrService>()?.Dispose(); } catch { }
            try { Services.GetService<ScreenshotService>()?.Dispose(); } catch { }
            try
            {
                var updateService = Services.GetService<UpdateService>();
                if (schedulePendingUpdate)
                {
                    updateService?.SchedulePendingUpdateOnExitIfNeeded();
                }
                updateService?.Dispose();
            }
            catch { }
        }

        public void OpenScreenRewindWindow()
        {
            var rewindService = Services.GetRequiredService<RewindService>();
            var settings = Services.GetRequiredService<SettingsManager>();
            var notificationService = Services.GetRequiredService<NotificationService>();

            if (!settings.IsRewindEnabled)
            {
                notificationService.ShowNotification("リワインド機能が無効です", "\uE7BA");
                return;
            }

            // 一時停止・再開のライフサイクルは RewindWindow 側で一元管理するため、ここでは先に Pause() しない
            if (_editorWindow == null) _editorWindow = new Views.EditorWindow();

            if (_rewindWindow != null)
            {
                var old = _rewindWindow;
                _rewindWindow = null;
                try { old.Close(); } catch { }
            }

            var win = new Views.RewindWindow(rewindService, _editorWindow);
            _rewindWindow = win;
            win.Closed += (s, e) =>
            {
                if (ReferenceEquals(_rewindWindow, win))
                {
                    _rewindWindow = null;
                }
            };
            win.Activate();
        }

        public void OpenAudioRewindWindow()
        {
            // 起動直後の遅延初期化完了前に呼ばれても確実に CaiqelleBar を表示・展開する
            InitializeRecorderCaiqelleBarBridge();

            // すべての音声リワインド・録音・文字起こし導線を CaiqelleBar へ完全統合
            _isCaiqelleBarManuallyShown = true;
            _syncCaiqelleBarVisibilityAction?.Invoke();
            var dispatcher = _hiddenTrayWindow?.DispatcherQueue ?? _mainWindow?.DispatcherQueue;
            dispatcher?.TryEnqueue(() =>
            {
                var barManager = Services.GetRequiredService<CaiqelleBarManager>();
                barManager.SetExpanded(true);
            });
        }

        public void ShowMainWindowAtTab(ViewModels.MainTab tab)
        {
            GetMainWindow().ShowManagementTab(tab);
        }

        private void PositionAndShowWindow()
        {
            GetMainWindow().ShowManagementTab(null);
        }

        /// <summary>
        /// 設定変更時に、メインウィンドウの配置位置を新しい指定位置へ即座に反映する
        /// </summary>
        public void RepositionMainWindow()
        {
            _mainWindow?.ApplyPositionSetting();
        }

        public Task<bool> ShowImageFolderSelectionAsync(byte[] imageBytes)
        {
            var dispatcher = _hiddenTrayWindow?.DispatcherQueue ?? _mainWindow?.DispatcherQueue;
            if (dispatcher == null)
            {
                return Task.FromResult(false);
            }

            if (dispatcher.HasThreadAccess)
            {
                return GetMainWindow().ShowImageFolderSelectionAsync(imageBytes);
            }

            var tcs = new TaskCompletionSource<bool>();
            dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    bool ok = await GetMainWindow().ShowImageFolderSelectionAsync(imageBytes);
                    tcs.TrySetResult(ok);
                }
                catch
                {
                    tcs.TrySetResult(false);
                }
            });
            return tcs.Task;
        }

        private static void ForceForegroundTopMost(IntPtr hwnd)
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
                // 他のウィンドウがある場合でも必ず最前面へ表示しフォーカスを取得する
                ShowWindow(hwnd, 5 /* SW_SHOW */);
                SetWindowPos(hwnd, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0,
                    0x0001 /* SWP_NOMOVE */ | 0x0002 /* SWP_NOSIZE */ | 0x0040 /* SWP_SHOWWINDOW */);
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(curThreadId, fgThreadId, false);
                }
            }
        }

        // Win32 P/Invoke宣言
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] bool fAttach);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, int uIDNewItem, string lpNewItem);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool DestroyMenu(IntPtr hMenu);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        private Views.Capsule.RecorderCapsuleBarControl? _recorderCapsuleBarControl;
        private Views.Capsule.RecorderCapsuleExpandedControl? _recorderCapsuleExpandedControl;
        private bool _isCaiqelleBarManuallyShown;
        private Action? _syncCaiqelleBarVisibilityAction;

        /// <summary>
        /// 画面端ノッチの展開パネル内で録音・文字起こし用の保存先選択をインライン表示し、保存先とファイル名を返す
        /// </summary>
        public Task<(bool Confirmed, string FolderPath, string BaseName)> SelectAudioSaveFolderAsync()
        {
            var dispatcher = _hiddenTrayWindow?.DispatcherQueue ?? _mainWindow?.DispatcherQueue;
            if (dispatcher == null)
            {
                return Task.FromResult((false, string.Empty, string.Empty));
            }

            if (dispatcher.HasThreadAccess)
            {
                return ShowAudioFolderSelectionOnUiAsync();
            }

            var tcs = new TaskCompletionSource<(bool Confirmed, string FolderPath, string BaseName)>();
            dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    var res = await ShowAudioFolderSelectionOnUiAsync();
                    tcs.TrySetResult(res);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[App] SelectAudioSaveFolderAsync failed: {ex.Message}");
                    tcs.TrySetResult((false, string.Empty, string.Empty));
                }
            });
            return tcs.Task;
        }

        private Task<(bool Confirmed, string FolderPath, string BaseName)> ShowAudioFolderSelectionOnUiAsync()
        {
            InitializeRecorderCaiqelleBarBridge();
            var barManager = Services.GetRequiredService<CaiqelleBarManager>();
            Services.GetRequiredService<HookService>().IsCaiqelleBarActive = true;
            return barManager.ShowInlineAudioFolderSelectionAsync();
        }

        private void ToggleCaiqelleBarFromShortcut()
        {
            // 起動直後の遅延初期化完了前に Alt+PrtSc が押された場合でも即座に連動ブリッジを初期化する
            InitializeRecorderCaiqelleBarBridge();

            var barManager = Services.GetRequiredService<CaiqelleBarManager>();
            var hookService = Services.GetRequiredService<HookService>();
            if (barManager.IsVisible)
            {
                // 表示中は Alt + PrtSc で展開／縮小をトグルする（全部閉じるのは Esc キー）
                barManager.ToggleExpand();
                hookService.IsCaiqelleBarActive = true;
            }
            else
            {
                _isCaiqelleBarManuallyShown = true;
                _syncCaiqelleBarVisibilityAction?.Invoke();
                hookService.IsCaiqelleBarActive = true;
                var dispatcher = _hiddenTrayWindow?.DispatcherQueue ?? _mainWindow?.DispatcherQueue;
                dispatcher?.TryEnqueue(() => barManager.SetExpanded(true));
            }
        }

        private void DismissCaiqelleBarFromEsc()
        {
            var barManager = Services.GetRequiredService<CaiqelleBarManager>();
            // ノッチ内でインライン保存先選択が待機中の場合は、そちらのキャンセルを最優先する
            if (barManager.CancelInlineFolderSelectionIfActive())
            {
                return;
            }
            var audioVm = Services.GetRequiredService<ViewModels.AudioRewindViewModel>();
            var hookService = Services.GetRequiredService<HookService>();
            if (!barManager.IsVisible)
            {
                hookService.IsCaiqelleBarActive = false;
                return;
            }

            barManager.SetExpanded(false);
            if (!audioVm.IsRecorderRecording || !audioVm.HasSavableRecordingData)
            {
                if (audioVm.IsRecorderRecording && !audioVm.HasSavableRecordingData)
                {
                    audioVm.IsRecorderRecording = false;
                    audioVm.IsRecorderPaused = false;
                    Services.GetRequiredService<Services.Audio.AudioRewindService>().Stop(clearBuffer: true);
                }
                _isCaiqelleBarManuallyShown = false;
                _recorderCapsuleBarControl?.StopAnimation();
                barManager.Hide("recorder");
            }
            hookService.IsCaiqelleBarActive = false;
        }

        /// <summary>
        /// レコーダーの録音状態および常時表示設定と CaiqelleBar の表示／非表示を連動させる
        /// </summary>
        private void InitializeRecorderCaiqelleBarBridge()
        {
            if (_isRecorderBridgeInitialized) return;
            _isRecorderBridgeInitialized = true;

            var audioVm = Services.GetRequiredService<ViewModels.AudioRewindViewModel>();
            audioVm.RequestSelectAudioFolder = SelectAudioSaveFolderAsync;
            var settings = Services.GetRequiredService<SettingsManager>();
            var barManager = Services.GetRequiredService<CaiqelleBarManager>();

            void SyncBarVisibility()
            {
                var dispatcher = _hiddenTrayWindow?.DispatcherQueue ?? _mainWindow?.DispatcherQueue;
                dispatcher?.TryEnqueue(() =>
                {
                    bool shouldShow = audioVm.IsRecorderRecording || _isCaiqelleBarManuallyShown;
                    if (shouldShow)
                    {
                        if (_recorderCapsuleBarControl == null)
                        {
                            _recorderCapsuleBarControl = new Views.Capsule.RecorderCapsuleBarControl(audioVm);
                            _recorderCapsuleBarControl.WaveAreaClicked += () => barManager.ToggleExpand();
                            _recorderCapsuleBarControl.StopClicked += () =>
                            {
                                if (!audioVm.IsRecorderRecording) return;
                                _ = audioVm.ToggleRecorderRecordingAsync(IntPtr.Zero);
                            };
                        }

                        if (_recorderCapsuleExpandedControl == null)
                        {
                            IntPtr ResolvePickerOwnerHwnd()
                            {
                                barManager.PrepareForFilePicker();
                                return barManager.ActiveWindowHandle != IntPtr.Zero
                                    ? barManager.ActiveWindowHandle
                                    : (_hiddenTrayWindow != null
                                        ? WinRT.Interop.WindowNative.GetWindowHandle(_hiddenTrayWindow)
                                        : IntPtr.Zero);
                            }

                            _recorderCapsuleExpandedControl = new Views.Capsule.RecorderCapsuleExpandedControl(
                                audioVm,
                                settings,
                                () => _ = audioVm.SaveAudioAsync(ResolvePickerOwnerHwnd()),
                                () => _ = audioVm.PickAndTranscribeAudioFileAsync(ResolvePickerOwnerHwnd()),
                                () => OpenMainWindowAtAudioRewindTab(),
                                () => _ = audioVm.SaveTranscriptAsync(ResolvePickerOwnerHwnd()),
                                () =>
                                {
                                    barManager.SetExpanded(false);
                                    if (!audioVm.IsRecorderRecording)
                                    {
                                        _isCaiqelleBarManuallyShown = false;
                                        _recorderCapsuleBarControl?.StopAnimation();
                                        barManager.Hide("recorder");
                                    }
                                    Services.GetRequiredService<HookService>().IsCaiqelleBarActive = false;
                                },
                                () => barManager.ActivateForTextInput());
                        }

                        _recorderCapsuleBarControl.StartAnimation();
                        barManager.Show(
                            "recorder",
                            _recorderCapsuleBarControl,
                            _recorderCapsuleExpandedControl,
                            isVertical => _recorderCapsuleBarControl?.SetOrientation(isVertical),
                            files =>
                            {
                                string? audioFile = System.Linq.Enumerable.FirstOrDefault(files, f =>
                                {
                                    string ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
                                    return ext is ".wav" or ".mp3" or ".m4a" or ".flac" or ".ogg" or ".aac" or ".wma";
                                });
                                if (!string.IsNullOrWhiteSpace(audioFile))
                                {
                                    barManager.SetExpanded(true);
                                    _recorderCapsuleExpandedControl?.SelectTranscriptTab();
                                    _ = audioVm.TranscribeAudioFilePathAsync(audioFile);
                                }
                            });
                        Services.GetRequiredService<HookService>().IsCaiqelleBarActive = true;
                    }
                    else
                    {
                        _recorderCapsuleBarControl?.StopAnimation();
                        barManager.Hide("recorder");
                        Services.GetRequiredService<HookService>().IsCaiqelleBarActive = false;
                    }
                });
            }

            _syncCaiqelleBarVisibilityAction = SyncBarVisibility;
            SyncBarVisibility();

            audioVm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ViewModels.AudioRewindViewModel.IsRecorderRecording))
                {
                    SyncBarVisibility();
                }
            };

            audioVm.OpenAudioSettingsRequested += () =>
            {
                var dispatcher = _hiddenTrayWindow?.DispatcherQueue ?? _mainWindow?.DispatcherQueue;
                dispatcher?.TryEnqueue(() => OpenMainWindowAtAudioRewindTab());
            };

            settings.CaiqelleBarSettingsChanged += SyncBarVisibility;
        }

        /// <summary>
        /// クイックアクセスウィンドウを開き、リワインド＞音声リワインド設定タブへ遷移する
        /// </summary>
        public void OpenMainWindowAtAudioRewindTab()
        {
            ShowMainWindowAtTab(ViewModels.MainTab.Audio);
        }
    }
}