using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Caiqelle.Services.Actions;

namespace Caiqelle.Services
{
    /// <summary>
    /// 画面のアクティブコンテキストを軽量監視し、UIA＋OCR ハイブリッドのフォーム検知、
    /// プロンプト自動入力トリガー検知、エラー検知を実行するサービス
    /// </summary>
    public class ActionService : IDisposable
    {
        private readonly SettingsManager _settingsManager;
        private readonly OcrService _ocrService;
        private readonly ScreenshotService _screenshotService;
        private readonly NotificationService _notificationService;

        private Timer? _monitorTimer;
        private Windows.Graphics.Imaging.SoftwareBitmap? _reuseOcrBitmap;
        private readonly SemaphoreSlim _ocrBitmapSemaphore = new(1, 1);
        private int _disposedState = 0;
        private bool _disposed => Volatile.Read(ref _disposedState) != 0;
        private int _isScanning = 0;
        private int _isExecuting = 0;
        private string _lastActiveContextKey = string.Empty;
        private string _lastNotifiedContextKey = string.Empty;
        private string _lastNotifiedFieldSignature = string.Empty;
        private int _consecutiveZeroDetections = 0;
        private ulong _lastScannedScreenHash = 0;
        private DateTime _contextStableSinceUtc = DateTime.UtcNow;
        private DateTime _suppressScanUntilUtc = DateTime.MinValue;
        private long _lastScanAttemptTicks = 0;
        private long _lastPowerCheckTicks = 0;
        private bool _cachedOnBattery = false;

        private readonly HashSet<string> _dismissedContextKeys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _filledFieldIdsByContext = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _uiaVerifiedFilledIdsByContext = new(StringComparer.Ordinal);
        private readonly object _stateLock = new();
        private readonly PromptTypingTracker _promptTypingTracker = new();

        private static readonly string[] BrowserProcessNames =
        {
            "chrome", "msedge", "firefox", "brave", "vivaldi", "opera", "arc"
        };

        private static readonly string[] FormPlaceholderHints =
        {
            "回答を入力", "回答を入カ", "回答を人カ", "回答を人力", "回答を",
            "your answer", "テキストを入力", "テキストを入カ"
        };

        private static readonly string[] FormContextHints =
        {
            "google フォーム", "google forms", "回答を入力", "回答を入カ", "your answer",
            "フォームをクリア", "clear form", "送信", "submit", "必須の質問", "アカウントを切り替える"
        };

        private static readonly string[] ExcludedSystemDialogTitles =
        {
            "名前を付けて保存", "名前をつけて保存", "save as",
            "ファイルを開く", "ファイルの選択", "フォルダーの選択", "select folder"
        };

        private static readonly string[] ExcludedSystemDialogExactTitles =
        {
            "開く", "open", "保存", "save"
        };

        private static readonly char[] KeywordSeparators =
        {
            ',', '，'
        };

        public event Action<ActionDetectionContext>? DetectionReady;
        public event Action? ContextInvalidated;
        public Func<bool>? IsPillCurrentlyVisible { get; set; }

        public ActionService(
            SettingsManager settingsManager,
            OcrService ocrService,
            ScreenshotService screenshotService,
            NotificationService notificationService)
        {
            _settingsManager = settingsManager;
            _ocrService = ocrService;
            _screenshotService = screenshotService;
            _notificationService = notificationService;
        }

        public void StartMonitoring()
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                _monitorTimer ??= new Timer(MonitorTick, null, 250, 160);
            }
        }

        public void StopMonitoring()
        {
            lock (_stateLock)
            {
                _monitorTimer?.Dispose();
                _monitorTimer = null;
            }
        }

        public void ClearCompletedHistory()
        {
            lock (_stateLock)
            {
                _dismissedContextKeys.Clear();
                _filledFieldIdsByContext.Clear();
                _uiaVerifiedFilledIdsByContext.Clear();
                _lastScannedScreenHash = 0;
                _lastNotifiedContextKey = string.Empty;
                _lastNotifiedFieldSignature = string.Empty;
            }
            _promptTypingTracker.Clear();
        }

        /// <summary>
        /// 指定したコンテキスト（HWND＋タブタイトル）をスキップ済みとして記録する
        /// </summary>
        public void MarkContextCompleted(IntPtr hwnd, string windowTitle)
        {
            string key = BuildContextKey(hwnd, windowTitle);
            lock (_stateLock)
            {
                _dismissedContextKeys.Add(key);
            }
            _promptTypingTracker.Clear();
        }

        /// <summary>
        /// HookService からの生キー入力を受け取り、プロンプトトリガーの末尾一致を即時検知する
        /// </summary>
        public void HandleRawKeyDown(int vkCode, uint scanCode, bool isShift, bool isCtrl, bool isAlt, bool isWin)
        {
            if (_disposed) return;
            if (!_settingsManager.IsActionAutoDetectEnabled || !_settingsManager.IsActionPromptExpandEnabled) return;
            if (Volatile.Read(ref _isExecuting) == 1) return;

            var snippets = _settingsManager.GetActionPromptSnippetsSnapshot();
            if (snippets.Length == 0) return;

            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                _promptTypingTracker.Clear();
                return;
            }

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == (uint)Environment.ProcessId || string.Equals(GetWindowClassName(hwnd), "#32770", StringComparison.Ordinal))
            {
                _promptTypingTracker.Clear();
                return;
            }

            string? typedText = _promptTypingTracker.ProcessRawKey(hwnd, vkCode, scanCode, isShift, isCtrl, isAlt, isWin);
            if (string.IsNullOrEmpty(typedText)) return;

            string title = GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title) || IsExcludedSystemDialogTitle(title)) return;

            // まずサイト指定なし・タイトル一致を含めて超軽量に末尾一致チェック（非一致なら 0.01ms 未満で終了）
            bool hasSiteSpecificSnippet = snippets.Any(s => !string.IsNullOrWhiteSpace(s.SitePattern));
            string? activeUrl = hasSiteSpecificSnippet && IsBrowserProcess(pid) ? TryGetActiveBrowserUrl(hwnd) : null;

            var match = PromptTriggerDetector.MatchTriggerFromText(typedText, hwnd, title, activeUrl, snippets);
            if (match == null) return;

            // トリガー一致を検知したらパスワード欄・アドレスバー除外チェックを非同期実施して即時ノッチ表示
            _ = Task.Run(async () =>
            {
                try
                {
                    if (_disposed || Volatile.Read(ref _isExecuting) == 1) return;
                    if (await PromptTriggerDetector.IsFocusedElementRestrictedAsync())
                    {
                        _promptTypingTracker.Clear();
                        return;
                    }
                    if (GetForegroundWindow() != hwnd) return;

                    var promptCtx = new ActionDetectionContext(
                        hwnd,
                        title,
                        Array.Empty<DetectedActionField>(),
                        Kind: ActionKind.PromptExpand,
                        PromptMatch: match);

                    lock (_stateLock)
                    {
                        _lastNotifiedContextKey = BuildContextKey(hwnd, title);
                        _lastNotifiedFieldSignature = $"prompt:{match.SnippetId}:{match.Trigger}";
                    }
                    DetectionReady?.Invoke(promptCtx);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ActionService] HandleRawKeyDown prompt detect error: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// ピルが自動非表示（タイムアウト）になった際、一定時間後に再検知できるよう通知状態と画面ハッシュをリセットする
        /// </summary>
        public void NotifyPillTimedOut()
        {
            lock (_stateLock)
            {
                _lastNotifiedFieldSignature = string.Empty;
                _lastScannedScreenHash = 0;
                _consecutiveZeroDetections = 0;
                _suppressScanUntilUtc = DateTime.UtcNow.AddSeconds(2);
            }
        }

        private void MonitorTick(object? state)
        {
            if (_disposed) return;
            if (!_settingsManager.IsActionAutoDetectEnabled) return;

            bool hasAnyFeature =
                _settingsManager.GetActionMappingsSnapshot().Length > 0 ||
                (_settingsManager.IsActionPromptExpandEnabled && _settingsManager.GetActionPromptSnippetsSnapshot().Length > 0) ||
                _settingsManager.IsActionErrorAssistEnabled;
            if (!hasAnyFeature) return;

            if (Volatile.Read(ref _isExecuting) == 1) return;
            if (IsPillCurrentlyVisible?.Invoke() == true) return;

            // バッテリー駆動時は監視間隔を 450ms、AC 電源時は 220ms へ最適化し常駐 CPU 負荷を抑制
            long nowTicks = DateTime.UtcNow.Ticks;
            long minIntervalTicks = IsOnBatteryPowerCached(nowTicks)
                ? TimeSpan.TicksPerMillisecond * 450
                : TimeSpan.TicksPerMillisecond * 220;
            if (nowTicks - Interlocked.Read(ref _lastScanAttemptTicks) < minIntervalTicks)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _isScanning, 1, 0) != 0) return;
            Interlocked.Exchange(ref _lastScanAttemptTicks, nowTicks);

            _ = Task.Run(async () =>
            {
                try
                {
                    await ScanActiveWindowIfNeededAsync(force: false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ActionService] Monitor error: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _isScanning, 0);
                }
            });
        }

        /// <summary>
        /// 手動テストまたは即時スキャン用
        /// </summary>
        public async Task<ActionDetectionContext?> ScanActiveWindowNowAsync()
        {
            if (Interlocked.CompareExchange(ref _isScanning, 1, 0) != 0)
                return null;

            try
            {
                return await ScanActiveWindowIfNeededAsync(force: true);
            }
            finally
            {
                Interlocked.Exchange(ref _isScanning, 0);
            }
        }

        private async Task<ActionDetectionContext?> ScanActiveWindowIfNeededAsync(bool force)
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == (uint)Environment.ProcessId) return null;

            // Windows標準ダイアログ（名前を付けて保存 / 開く / 印刷 等: クラス名 #32770）は誤検知防止のため常に除外
            if (string.Equals(GetWindowClassName(hwnd), "#32770", StringComparison.Ordinal))
            {
                NotifyContextChangedIfNeeded(string.Empty);
                return null;
            }

            bool isBrowser = IsBrowserProcess(pid);
            string? activeUrl = null;
            if (isBrowser || _settingsManager.IsActionUrlWhitelistEnabled)
            {
                activeUrl = TryGetActiveBrowserUrl(hwnd);
            }

            string title = GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return null;
            if (IsExcludedSystemDialogTitle(title))
            {
                NotifyContextChangedIfNeeded(string.Empty);
                return null;
            }

            string contextKey = BuildContextKey(hwnd, title);
            bool contextChanged = NotifyContextChangedIfNeeded(contextKey);

            if (!force)
            {
                DateTime nowUtc = DateTime.UtcNow;
                bool isSuppressed;
                bool isUnstable;
                lock (_stateLock)
                {
                    isSuppressed = nowUtc < _suppressScanUntilUtc;
                    isUnstable = (nowUtc - _contextStableSinceUtc).TotalMilliseconds < 80;
                    if (!isSuppressed && _dismissedContextKeys.Contains(contextKey))
                    {
                        return null;
                    }
                }

                if (isSuppressed)
                {
                    return null;
                }

                // タブ切り替え直後はページ描画が落ち着くまで約 80ms 待機
                if (contextChanged || isUnstable)
                {
                    return null;
                }
            }

            // 1. 最優先・超軽量：入力中プロンプトトリガー検知（フォーカス中の要素のみ UIA 参照）
            if (_settingsManager.IsActionPromptExpandEnabled)
            {
                var promptSnippets = _settingsManager.GetActionPromptSnippetsSnapshot();
                if (promptSnippets.Length > 0)
                {
                    var promptMatch = await PromptTriggerDetector.DetectFocusedAsync(hwnd, title, activeUrl, promptSnippets);
                    if (promptMatch != null)
                    {
                        string promptSig = $"prompt:{promptMatch.SnippetId}:{promptMatch.Trigger}";
                        if (ShouldEmitNotification(force, contextKey, promptSig))
                        {
                            var promptCtx = new ActionDetectionContext(
                                hwnd,
                                title,
                                Array.Empty<DetectedActionField>(),
                                Kind: ActionKind.PromptExpand,
                                PromptMatch: promptMatch);
                            DetectionReady?.Invoke(promptCtx);
                            return promptCtx;
                        }
                        return null;
                    }
                }
            }

            if (!GetWindowRect(hwnd, out RECT rect)) return null;
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (width < 200 || height < 200) return null;

            var bounds = new Rectangle(rect.Left, rect.Top, width, height);

            // フォーム自動入力の対象条件を判定
            var mappingSnapshot = _settingsManager.GetActionMappingsSnapshot();
            bool canScanForm = mappingSnapshot.Length > 0
                && (!_settingsManager.IsActionOnlyOnBrowsers || isBrowser)
                && (!_settingsManager.IsActionUrlWhitelistEnabled ||
                    IsUrlAllowedByWhitelist(activeUrl, _settingsManager.GetActionUrlWhitelistSnapshot()));

            // 2. UI Automation 優先フォーム検知（成功すれば OCR を完全にスキップ）
            if (canScanForm && _settingsManager.IsActionUiaHybridEnabled)
            {
                var uiaResult = await UiaFormDetector.DetectAsync(hwnd, title, bounds, mappingSnapshot, activeUrl);

                // UIA で「実際に入力値が入っている」と観測できた項目を記録し、
                // その後ユーザーが手作業で空に消した場合のみ再表示できるよう追跡する
                lock (_stateLock)
                {
                    if (uiaResult.FilledFieldIds.Count > 0)
                    {
                        if (!_uiaVerifiedFilledIdsByContext.TryGetValue(contextKey, out var verifiedSet))
                        {
                            verifiedSet = new HashSet<string>(StringComparer.Ordinal);
                            _uiaVerifiedFilledIdsByContext[contextKey] = verifiedSet;
                        }
                        foreach (var id in uiaResult.FilledFieldIds)
                        {
                            verifiedSet.Add(id);
                        }
                    }

                    if (uiaResult.EmptyFields.Count > 0 &&
                        _uiaVerifiedFilledIdsByContext.TryGetValue(contextKey, out var prevVerified) &&
                        _filledFieldIdsByContext.TryGetValue(contextKey, out var prevFilled))
                    {
                        foreach (var emptyField in uiaResult.EmptyFields)
                        {
                            // さっきまで UIA で値が入っていた項目が今空になった → ユーザーが消したと判定して再表示許可
                            if (prevVerified.Remove(emptyField.FieldId))
                            {
                                prevFilled.Remove(emptyField.FieldId);
                            }
                        }
                    }
                }

                if (uiaResult.EmptyFields.Count > 0)
                {
                    var filteredUia = FilterAlreadyFilledFields(contextKey, uiaResult.EmptyFields, isFormScreen: true);
                    if (filteredUia.Count > 0)
                    {
                        string uiaSig = "form:" + string.Join("|", filteredUia.Select(f => f.FieldId).OrderBy(id => id, StringComparer.Ordinal));
                        if (ShouldEmitNotification(force, contextKey, uiaSig))
                        {
                            var uiaCtx = new ActionDetectionContext(hwnd, title, filteredUia, Kind: ActionKind.FormFill);
                            DetectionReady?.Invoke(uiaCtx);
                            return uiaCtx;
                        }
                        return null;
                    }
                }
                else if (uiaResult.FilledFieldIds.Count > 0)
                {
                    // 全項目が UIA 上で入力済みであることを確認できた場合は、OCR での再検知・誤発火を防ぐためここで終了
                    lock (_stateLock)
                    {
                        if (_lastNotifiedContextKey == contextKey)
                        {
                            _consecutiveZeroDetections++;
                            if (_consecutiveZeroDetections >= 2)
                            {
                                _lastNotifiedFieldSignature = string.Empty;
                            }
                        }
                    }
                    if (!_settingsManager.IsActionErrorAssistEnabled)
                    {
                        return null;
                    }
                    canScanForm = false;
                }
            }

            bool canScanError = _settingsManager.IsActionErrorAssistEnabled;
            if (!canScanForm && !canScanError)
            {
                return null;
            }

            // 3. 画面差分チェック＋OCR フォールバック（フォーム検知 ＆ エラー検知を 1 回の OCR で実施）
            IReadOnlyList<OcrLineBox> lines;
            await _ocrBitmapSemaphore.WaitAsync();
            try
            {
                if (_disposed) return null;
                var capturedBitmap = _screenshotService.CaptureRegionToSoftwareBitmap(bounds, _reuseOcrBitmap);
                if (capturedBitmap == null) return null;
                _reuseOcrBitmap = capturedBitmap;

                ulong screenHash = ComputeSoftwareBitmapQuickHash(capturedBitmap);
                if (!force)
                {
                    lock (_stateLock)
                    {
                        if (_lastScannedScreenHash == screenHash && _lastActiveContextKey == contextKey)
                        {
                            // 画面に変化がなければ OCR をスキップ
                            return null;
                        }
                        _lastScannedScreenHash = screenHash;
                    }
                }

                lines = await _ocrService.ExtractLinesWithBoundsAsync(capturedBitmap);
            }
            finally
            {
                _ocrBitmapSemaphore.Release();
                TryDisposeReuseOcrBitmapIfDisposed();
            }
            if (lines.Count == 0) return null;

            // OCR 解析中に自動入力が開始／完了していた場合は古い結果を破棄（2重検知・2重入力防止）
            bool suppressedAfterOcr;
            lock (_stateLock)
            {
                suppressedAfterOcr = DateTime.UtcNow < _suppressScanUntilUtc;
            }
            if (!force && (Volatile.Read(ref _isExecuting) == 1 ||
                           suppressedAfterOcr ||
                           IsPillCurrentlyVisible?.Invoke() == true ||
                           GetForegroundWindow() != hwnd))
            {
                return null;
            }

            if (canScanForm)
            {
                var detected = DetectFormFields(lines, title, bounds.Location, mappingSnapshot, activeUrl);

                // 同一コンテキストで既に自動入力済みの項目は、カーソル点滅や OCR 誤認識で再検知・重複入力されないよう除外
                // （フォーム送信後などで一時的にフォーム外画面へ遷移した場合は履歴を自動クリア）
                bool isFormScreen = (!string.IsNullOrWhiteSpace(title) &&
                    (title.Contains("Google フォーム", StringComparison.OrdinalIgnoreCase) ||
                     title.Contains("Google Forms", StringComparison.OrdinalIgnoreCase))) ||
                    lines.Any(l => FormContextHints.Any(h => l.Text.Contains(h, StringComparison.OrdinalIgnoreCase)));

                detected = FilterAlreadyFilledFields(contextKey, detected, isFormScreen);

#if DEBUG
                WriteScanDiagnosticLog(title, bounds, lines, mappingSnapshot, detected);
#endif
                if (detected.Count > 0)
                {
                    string fieldSignature = "form:" + string.Join("|", detected.Select(f => f.FieldId).OrderBy(id => id, StringComparer.Ordinal));
                    if (ShouldEmitNotification(force, contextKey, fieldSignature))
                    {
                        var context = new ActionDetectionContext(hwnd, title, detected, Kind: ActionKind.FormFill);
                        DetectionReady?.Invoke(context);
                        return context;
                    }
                    return null;
                }
            }

            // 4. エラーメッセージ・スタックトレース検知
            if (canScanError)
            {
                var errorMatch = ErrorContextDetector.DetectFromOcrLines(lines);
                if (errorMatch != null)
                {
                    string errSig = $"error:{errorMatch.Signature}";
                    if (ShouldEmitNotification(force, contextKey, errSig))
                    {
                        var errCtx = new ActionDetectionContext(
                            hwnd,
                            title,
                            Array.Empty<DetectedActionField>(),
                            Kind: ActionKind.ErrorAssist,
                            ErrorMatch: errorMatch);
                        DetectionReady?.Invoke(errCtx);
                        return errCtx;
                    }
                    return null;
                }
            }

            lock (_stateLock)
            {
                if (_lastNotifiedContextKey == contextKey)
                {
                    _consecutiveZeroDetections++;
                    // 1回の OCR 揺らぎで即リセットされないよう、連続2回 0件を観測した場合のみリセット
                    if (_consecutiveZeroDetections >= 2)
                    {
                        _lastNotifiedFieldSignature = string.Empty;
                    }
                }
            }
            return null;
        }

        private IReadOnlyList<DetectedActionField> FilterAlreadyFilledFields(
            string contextKey,
            IReadOnlyList<DetectedActionField> detected,
            bool isFormScreen)
        {
            lock (_stateLock)
            {
                if (!isFormScreen)
                {
                    _filledFieldIdsByContext.Remove(contextKey);
                    _uiaVerifiedFilledIdsByContext.Remove(contextKey);
                    return detected;
                }
                if (_filledFieldIdsByContext.TryGetValue(contextKey, out var filledIds) && filledIds.Count > 0)
                {
                    foreach (var f in detected)
                    {
                        if (f.HasPlaceholder)
                        {
                            filledIds.Remove(f.FieldId);
                        }
                    }
                    return detected.Where(f => !filledIds.Contains(f.FieldId)).ToList();
                }
            }
            return detected;
        }

        private bool ShouldEmitNotification(bool force, string contextKey, string signature)
        {
            if (force) return true;
            lock (_stateLock)
            {
                _consecutiveZeroDetections = 0;
                if (_lastNotifiedContextKey == contextKey && _lastNotifiedFieldSignature == signature)
                {
                    return false;
                }
                _lastNotifiedContextKey = contextKey;
                _lastNotifiedFieldSignature = signature;
                return true;
            }
        }

        private bool NotifyContextChangedIfNeeded(string newKey)
        {
            bool changed = false;
            lock (_stateLock)
            {
                if (_lastActiveContextKey != newKey)
                {
                    _lastActiveContextKey = newKey;
                    _lastScannedScreenHash = 0;
                    _lastNotifiedContextKey = string.Empty;
                    _lastNotifiedFieldSignature = string.Empty;
                    _consecutiveZeroDetections = 0;
                    _contextStableSinceUtc = DateTime.UtcNow;
                    changed = true;
                }
            }

            if (changed)
            {
                _promptTypingTracker.Clear();
                ContextInvalidated?.Invoke();
            }
            return changed;
        }

        private static unsafe ulong ComputeSoftwareBitmapQuickHash(Windows.Graphics.Imaging.SoftwareBitmap bitmap)
        {
            ulong hash = 14695981039346656037UL;
            try
            {
                using var buffer = bitmap.LockBuffer(Windows.Graphics.Imaging.BitmapBufferAccessMode.Read);
                using var reference = buffer.CreateReference();
                var desc = buffer.GetPlaneDescription(0);
                var byteAccess = WinRT.CastExtensions.As<IMemoryBufferByteAccess>(reference);
                if (byteAccess != null)
                {
                    byteAccess.GetBuffer(out byte* data, out uint capacity);
                    uint step = Math.Max(16u, capacity / 512u);
                    for (uint i = 0; i < capacity; i += step)
                    {
                        hash ^= data[i];
                        hash *= 1099511628211UL;
                    }
                }
                hash ^= ((ulong)desc.Width << 32) | (uint)desc.Height;
            }
            catch { }
            return hash;
        }

        [ComImport]
        [Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private unsafe interface IMemoryBufferByteAccess
        {
            void GetBuffer(out byte* buffer, out uint capacity);
        }

        private sealed record ParsedActionMapping(
            ActionFieldMapping Mapping,
            string PlainValue,
            string[] Keywords,
            bool IsSiteSpecific);

        private sealed record FieldMatchCandidate(
            ParsedActionMapping ParsedMapping,
            OcrLineBox LabelLine,
            OcrLineBox? PlaceholderLine,
            string DisplayLabel,
            int MatchQuality,
            int Score);

        /// <summary>
        /// OCR 行と登録済みマッピングから、登録順やフォームの順番に依存せず
        /// 画面上に存在する未入力フォーム項目を検出する
        /// </summary>
        public static IReadOnlyList<DetectedActionField> DetectFormFields(
            IReadOnlyList<OcrLineBox> lines,
            string windowTitle,
            Point windowOrigin,
            IReadOnlyList<ActionFieldMapping> mappings,
            string? currentUrl = null)
        {
            if (lines == null || lines.Count == 0 || mappings == null || mappings.Count == 0)
                return Array.Empty<DetectedActionField>();

            // 「名前を付けて保存」等のシステムファイルダイアログは誤検知防止のため即座に除外
            if (IsExcludedSystemDialogTitle(windowTitle))
                return Array.Empty<DetectedActionField>();

            // 1. フォーム存在チェック（フォーム固有シグナルが一切ない通常ページ・記事は無視）
            bool hasFormTitle = !string.IsNullOrWhiteSpace(windowTitle) &&
                (windowTitle.Contains("Google フォーム", StringComparison.OrdinalIgnoreCase) ||
                 windowTitle.Contains("Google Forms", StringComparison.OrdinalIgnoreCase));

            bool hasFormSignalInOcr = lines.Any(l =>
            {
                string norm = l.Text.Trim();
                return FormContextHints.Any(h => norm.Contains(h, StringComparison.OrdinalIgnoreCase));
            });

            if (!hasFormTitle && !hasFormSignalInOcr)
            {
                return Array.Empty<DetectedActionField>();
            }

            // 2. 有効なマッピングと複数キーワードを前処理
            var parsedMappings = new List<ParsedActionMapping>(mappings.Count);
            var seenMappingIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in mappings)
            {
                if (m == null || string.IsNullOrWhiteSpace(m.Id) || !seenMappingIds.Add(m.Id)) continue;
                string sitePattern = m.SitePattern?.Trim() ?? string.Empty;
                bool isSiteSpecific = !string.IsNullOrEmpty(sitePattern);
                if (isSiteSpecific && !IsUrlAllowedByWhitelist(currentUrl, new[] { sitePattern }))
                {
                    continue;
                }

                string plain = m.PlainValue;
                if (string.IsNullOrWhiteSpace(m.Keywords) || string.IsNullOrEmpty(plain)) continue;

                string[] kws = m.Keywords
                    .Split(KeywordSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (kws.Length == 0) continue;

                parsedMappings.Add(new ParsedActionMapping(m, plain, kws, isSiteSpecific));
            }

            if (parsedMappings.Count == 0)
                return Array.Empty<DetectedActionField>();

            // 3. 画面上の全 OCR 行を Y 座標順に整列し、質問ラベル候補行を特定する
            var orderedLines = lines
                .OrderBy(l => l.Bounds.Top)
                .ThenBy(l => l.Bounds.Left)
                .ToList();

            var questionBoundaryLines = new HashSet<OcrLineBox>();
            OcrLineBox? lastBoundaryLine = null;
            foreach (var line in orderedLines)
            {
                string raw = line.Text.Trim();
                if (string.IsNullOrEmpty(raw) || IsPlaceholderLine(raw)) continue;

                string clean = NormalizeLabel(raw);
                if (string.IsNullOrEmpty(clean) || clean.Length > 40) continue;

                // 直前の質問ラベル行のすぐ下（45px以内・左端が近い）に続く行は同一質問カード内の補足説明文であり、
                // 次の質問境界ではないためスキップする（「7桁の出席番号〜です。」等で入力値検出が分断されるのを防ぐ）
                if (lastBoundaryLine != null &&
                    Math.Abs(line.Bounds.Left - lastBoundaryLine.Bounds.Left) <= 40 &&
                    line.Bounds.Top - lastBoundaryLine.Bounds.Bottom <= 45)
                {
                    continue;
                }

                bool endsWithRequiredStar = raw.EndsWith("*", StringComparison.Ordinal) || raw.EndsWith("＊", StringComparison.Ordinal);
                bool matchesAnyMapping = parsedMappings.Any(pm => EvaluateKeywordMatch(clean, pm.Keywords, out _) > 0);
                if (endsWithRequiredStar || matchesAnyMapping)
                {
                    questionBoundaryLines.Add(line);
                    lastBoundaryLine = line;
                }
            }

            // 4. 各質問ラベルと直下の「回答を入力」プレースホルダーから標準的な縦オフセットを事前計測
            int? observedPlaceholderDeltaY = null;
            foreach (var line in orderedLines)
            {
                if (!questionBoundaryLines.Contains(line)) continue;
                var ph = FindDirectPlaceholderForLabel(line, orderedLines, questionBoundaryLines, null);
                if (ph != null)
                {
                    int centerY = ph.Bounds.Top + ph.Bounds.Height / 2;
                    int delta = centerY - line.Bounds.Bottom;
                    if (delta >= 20 && delta <= 100)
                    {
                        observedPlaceholderDeltaY = Math.Clamp(delta, 30, 85);
                        break;
                    }
                }
            }

            // 5. 登録順やキーワード記述順に一切影響されないよう、全 (マッピング × 画面上の行) 候補をスコア評価
            var candidates = new List<FieldMatchCandidate>();

            foreach (var line in orderedLines)
            {
                string rawText = line.Text.Trim();
                if (string.IsNullOrEmpty(rawText) || IsPlaceholderLine(rawText)) continue;
                if (FormContextHints.Any(h => rawText.Equals(h, StringComparison.OrdinalIgnoreCase))) continue;
                if (IsLikelyNonQuestionTitleOrSentence(rawText)) continue;

                string cleanLabel = NormalizeLabel(rawText);
                if (string.IsNullOrEmpty(cleanLabel) || cleanLabel.Length > 40) continue;

                // このラベル行から「次の質問ラベル行の手前まで」の直下領域を取得（別質問の入力欄を絶対に奪わない）
                var belowLines = GetBoundedBelowLines(line, orderedLines, questionBoundaryLines);
                var placeholderLine = belowLines.FirstOrDefault(b => IsPlaceholderLine(b.Text));

                // プレースホルダーが直下にない場合のタイトル行・説明文フィルタ
                if (placeholderLine == null && IsLikelyNonQuestionTitleOrSentence(cleanLabel))
                {
                    continue;
                }

                foreach (var pm in parsedMappings)
                {
                    int matchQuality = EvaluateKeywordMatch(cleanLabel, pm.Keywords, out string matchedKw);
                    if (matchQuality <= 0) continue;

                    // 既に同じ入力値が入っている場合はスキップ（「回答を入力」がある場合は確実に未入力）
                    if (placeholderLine == null && IsAlreadyFilledWithValue(belowLines, pm.PlainValue))
                    {
                        continue;
                    }

                    // スコア計算：
                    // - サイト別指定の一致項目を最優先 (+5000)
                    // - 直下に「回答を入力」プレースホルダーが存在する質問カードを優先 (+1000)
                    // - 完全一致 (300) > 先頭/装飾除去一致 (200) > 部分一致 (100)
                    // - 余計な説明文より短い純粋なラベルを優先 (-cleanLabel.Length)
                    int score = (pm.IsSiteSpecific ? 5000 : 0)
                                + (placeholderLine != null ? 1000 : 0)
                                + (matchQuality * 100)
                                - cleanLabel.Length;

                    candidates.Add(new FieldMatchCandidate(
                        pm,
                        line,
                        placeholderLine,
                        pm.Keywords[0],
                        matchQuality,
                        score));
                }
            }

            if (candidates.Count == 0)
                return Array.Empty<DetectedActionField>();

            // 6. スコア降順（同スコアなら画面の上から順）で、マッピング・ラベル行・プレースホルダー行を1対1に確定
            var orderedCandidates = candidates
                .OrderByDescending(c => c.Score)
                .ThenBy(c => c.LabelLine.Bounds.Top)
                .ThenBy(c => c.LabelLine.Bounds.Left)
                .ToList();

            var results = new List<DetectedActionField>();
            var usedFieldIds = new HashSet<string>(StringComparer.Ordinal);
            var usedLabelLines = new HashSet<OcrLineBox>();
            var usedPlaceholderLines = new HashSet<OcrLineBox>();

            foreach (var cand in orderedCandidates)
            {
                string mappingId = cand.ParsedMapping.Mapping.Id;
                if (usedFieldIds.Contains(mappingId)) continue;
                if (usedLabelLines.Contains(cand.LabelLine)) continue;

                OcrLineBox? ph = cand.PlaceholderLine;
                if (ph != null && usedPlaceholderLines.Contains(ph))
                {
                    ph = null;
                }

                int fallbackDeltaY = observedPlaceholderDeltaY ?? Math.Max(46, (int)(cand.LabelLine.Bounds.Height * 2.3));
                Point targetRelative = ph != null
                    ? new Point(ph.Bounds.Left + Math.Min(32, Math.Max(12, ph.Bounds.Width / 2)),
                                ph.Bounds.Top + ph.Bounds.Height / 2)
                    : new Point(cand.LabelLine.Bounds.Left + 32,
                                cand.LabelLine.Bounds.Bottom + fallbackDeltaY);

                Point screenPoint = new Point(windowOrigin.X + targetRelative.X, windowOrigin.Y + targetRelative.Y);

                results.Add(new DetectedActionField(
                    mappingId,
                    cand.DisplayLabel,
                    DpapiHelper.MaskValue(cand.ParsedMapping.PlainValue),
                    cand.ParsedMapping.PlainValue,
                    screenPoint,
                    HasPlaceholder: ph != null,
                    SitePattern: cand.ParsedMapping.Mapping.SitePattern?.Trim() ?? string.Empty));

                usedFieldIds.Add(mappingId);
                usedLabelLines.Add(cand.LabelLine);
                if (ph != null)
                {
                    usedPlaceholderLines.Add(ph);
                }
            }

            // 画面の上から順に入力できるよう Y 座標順に整列
            return results.OrderBy(r => r.TargetScreenPoint.Y).ToList();
        }

        private static bool IsPlaceholderLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return FormPlaceholderHints.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsPlaceholderText(string text) => IsPlaceholderLine(text);

        internal static int EvaluateKeywordMatchPublic(string rawLabel, string[] keywords)
        {
            return EvaluateKeywordMatch(NormalizeLabel(rawLabel), keywords, out _);
        }

        public static bool IsLikelyNonQuestionTitleOrSentence(string cleanLabel)
        {
            string[] nonQuestionHints =
            {
                "フォーム", "form", "アンケート", "記録され", "関連付け",
                "パスワード", "送信しない", "アカウント", "必須の質問",
                "入力しないで", "記入しないで", "記載しないで", "含めないで",
                "書かないで", "入力は不要", "入力不要", "入力禁止", "入力不可",
                "do not enter", "don't enter",
                "リンク付き", "リンクをコピー", "名前リンク", "ファイル名",
                "名前を付けて保存", "名前をつけて保存"
            };
            return nonQuestionHints.Any(h => cleanLabel.Contains(h, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsUrlAllowedByWhitelist(string? url, IReadOnlyList<string> whitelist)
        {
            if (string.IsNullOrWhiteSpace(url) || whitelist == null || whitelist.Count == 0)
            {
                return false;
            }

            if (!TryParseTargetUrl(url.Trim(), out bool urlHasExplicitScheme, out Uri? targetUri, out string? targetLocalPath))
            {
                return false;
            }

            foreach (string entry in whitelist)
            {
                string rawEntry = entry?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(rawEntry)) continue;

                if (!TryParseTargetUrl(rawEntry, out bool patHasExplicitScheme, out Uri? patUri, out string? patLocalPath))
                {
                    continue;
                }

                // ローカルパス / file:// 同士の比較
                if (targetLocalPath != null || patLocalPath != null)
                {
                    if (targetLocalPath == null || patLocalPath == null) continue;
                    if (IsLocalPathAllowed(targetLocalPath, patLocalPath))
                    {
                        return true;
                    }
                    continue;
                }

                if (targetUri == null || patUri == null) continue;

                // ホワイトリスト側でスキームが明示されている場合（例: https://example.com）はスキーム一致を強制し、http ダウングレードを防止
                if (patHasExplicitScheme && urlHasExplicitScheme &&
                    !string.Equals(targetUri.Scheme, patUri.Scheme, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // ホスト部の厳格一致（完全一致またはドット区切りのサブドメイン一致のみ許可）
                bool hostMatched = string.Equals(targetUri.Host, patUri.Host, StringComparison.OrdinalIgnoreCase) ||
                                   targetUri.Host.EndsWith("." + patUri.Host, StringComparison.OrdinalIgnoreCase);
                if (!hostMatched) continue;

                // パターン側にスキームまたはポートが明示されている場合はポートも一致させる（https://example.com で :8443 等を許可しない）
                if ((!patUri.IsDefaultPort || patHasExplicitScheme) && targetUri.Port != patUri.Port)
                {
                    continue;
                }

                string patPath = patUri.AbsolutePath;
                if (string.IsNullOrEmpty(patPath) || patPath == "/")
                {
                    return true;
                }

                string urlPath = targetUri.AbsolutePath;
                if (urlPath.StartsWith(patPath, StringComparison.OrdinalIgnoreCase) &&
                    (urlPath.Length == patPath.Length || patPath.EndsWith('/') || urlPath[patPath.Length] == '/'))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool TryParseTargetUrl(
            string input,
            out bool hasExplicitScheme,
            out Uri? parsedUri,
            out string? localPath)
        {
            hasExplicitScheme = false;
            parsedUri = null;
            localPath = null;

            if (string.IsNullOrWhiteSpace(input) || input.Any(char.IsControl))
            {
                return false;
            }

            if (input.Contains("://", StringComparison.Ordinal))
            {
                hasExplicitScheme = true;
                if (!Uri.TryCreate(input, UriKind.Absolute, out var uri))
                {
                    return false;
                }

                if (string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
                {
                    localPath = NormalizeLocalPath(uri.LocalPath);
                    return localPath != null;
                }

                if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(uri.Host)) return false;
                    parsedUri = uri;
                    return true;
                }

                // javascript:, data:, vbscript: 等のスキームは拒否
                return false;
            }

            // ドライブレター付きローカルパスまたは UNC パス
            if ((input.Length >= 2 && char.IsLetter(input[0]) && input[1] == ':') ||
                input.StartsWith(@"\\", StringComparison.Ordinal))
            {
                localPath = NormalizeLocalPath(input);
                return localPath != null;
            }

            // スキーム省略形式（例: docs.google.com/forms, localhost:8080/app）
            // 先頭パス区切りより前に ':' がある場合、ポート番号以外（javascript: 等）を拒否
            int slashIdx = input.IndexOfAny(new[] { '/', '?', '#' });
            string authorityPart = slashIdx >= 0 ? input[..slashIdx] : input;
            int atIdx = authorityPart.LastIndexOf('@');
            string hostPortPart = atIdx >= 0 ? authorityPart[(atIdx + 1)..] : authorityPart;
            int colonIdx = hostPortPart.IndexOf(':');
            if (colonIdx >= 0)
            {
                string portPart = hostPortPart[(colonIdx + 1)..];
                if (portPart.Length == 0 || !portPart.All(char.IsAsciiDigit))
                {
                    return false;
                }
            }

            if (input.Contains('\\'))
            {
                return false;
            }

            if (Uri.TryCreate("https://" + input, UriKind.Absolute, out var fallbackUri) &&
                !string.IsNullOrEmpty(fallbackUri.Host))
            {
                parsedUri = fallbackUri;
                return true;
            }

            return false;
        }

        private static string? NormalizeLocalPath(string path)
        {
            try
            {
                return System.IO.Path.GetFullPath(path);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsLocalPathAllowed(string targetPath, string allowedPath)
        {
            if (string.Equals(targetPath, allowedPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string baseDir = allowedPath.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
                             + System.IO.Path.DirectorySeparatorChar;
            return targetPath.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase);
        }

        private static void ReleaseComSafely(object? comObj)
        {
            if (comObj != null && Marshal.IsComObject(comObj))
            {
                try { Marshal.ReleaseComObject(comObj); } catch { }
            }
        }

        private static readonly string[] AddressBarNameHints =
        {
            "address and search bar", "アドレスと検索バー", "アドレス バー", "アドレスバー",
            "search with google or enter address", "google で検索、または url を入力",
            "検索または url を入力", "search or enter address"
        };

        private static bool IsLikelyBrowserAddressBar(IUIAutomationElement elem, RECT windowRect, bool hasWindowRect)
        {
            string? className = null;
            string? automationId = null;
            string? name = null;
            string? ariaRole = null;
            try
            {
                // UIA_ClassNamePropertyId = 30012
                elem.GetCurrentPropertyValue(30012, out object? cn);
                className = cn as string;
            }
            catch { }
            try
            {
                // UIA_AutomationIdPropertyId = 30011
                elem.GetCurrentPropertyValue(30011, out object? aid);
                automationId = aid as string;
            }
            catch { }

            // Chromium 系（Chrome / Edge / Brave / Vivaldi / Opera / Arc）および Firefox のアドレスバー固有識別子
            if (string.Equals(className, "OmniboxViewViews", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(automationId, "urlbar-input", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(automationId, "addressEditBox", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            try
            {
                // UIA_NamePropertyId = 30005
                elem.GetCurrentPropertyValue(30005, out object? nm);
                name = nm as string;
            }
            catch { }
            try
            {
                // UIA_AriaRolePropertyId = 30101（Web ページ内 DOM 要素は AriaRole や HTML クラスを持つことが多い）
                elem.GetCurrentPropertyValue(30101, out object? ar);
                ariaRole = ar as string;
            }
            catch { }

            if (string.IsNullOrWhiteSpace(name)) return false;
            if (!string.IsNullOrWhiteSpace(ariaRole) && !string.Equals(ariaRole, "combobox", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool nameMatched = AddressBarNameHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase));
            if (!nameMatched) return false;

            // Web ページ内 <input> の偽装を防ぐため、ブラウザ上部ツールバー帯（上端 200px 以内）に限定する
            if (hasWindowRect)
            {
                try
                {
                    // UIA_BoundingRectanglePropertyId = 30001 (double[4]: left, top, width, height)
                    elem.GetCurrentPropertyValue(30001, out object? rectObj);
                    if (rectObj is double[] r && r.Length >= 4)
                    {
                        double relTop = r[1] - windowRect.Top;
                        if (relTop < -10 || relTop > 200)
                        {
                            return false;
                        }
                    }
                }
                catch { }
            }

            return true;
        }

        private static string? TryGetActiveBrowserUrl(IntPtr hwnd)
        {
            IUIAutomation? automation = null;
            IUIAutomationElement? root = null;
            IUIAutomationCondition? editCond = null;
            IUIAutomationElementArray? edits = null;
            try
            {
                var uiaType = Type.GetTypeFromCLSID(new Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E"));
                if (uiaType == null) return null;
                automation = Activator.CreateInstance(uiaType) as IUIAutomation;
                if (automation == null) return null;

                root = automation.ElementFromHandle(hwnd);
                if (root == null) return null;

                bool hasWindowRect = GetWindowRect(hwnd, out RECT winRect);

                // UIA_ControlTypePropertyId = 30003, UIA_EditControlTypeId = 50004
                editCond = automation.CreatePropertyCondition(30003, 50004);
                // TreeScope_Subtree = 7
                edits = root.FindAll(7, editCond);
                if (edits == null) return null;

                int count = Math.Min(edits.Length, 32);
                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement? elem = null;
                    object? patternObj = null;
                    try
                    {
                        elem = edits.GetElement(i);
                        if (elem == null) continue;
                        // ページ内 <input> による URL ホワイトリスト偽装を防ぐため、ブラウザのアドレスバーのみを対象とする
                        if (!IsLikelyBrowserAddressBar(elem, winRect, hasWindowRect)) continue;

                        string? val = null;
                        try
                        {
                            // UIA_ValueValuePropertyId = 30045 から直接文字列を取得
                            elem.GetCurrentPropertyValue(30045, out object? propVal);
                            val = propVal as string;
                        }
                        catch { }

                        if (string.IsNullOrWhiteSpace(val))
                        {
                            try
                            {
                                patternObj = elem.GetCurrentPattern(10002);
                                if (patternObj is IUIAutomationValuePattern valuePattern)
                                {
                                    val = valuePattern.CurrentValue;
                                }
                            }
                            catch { }
                        }

                        if (string.IsNullOrWhiteSpace(val)) continue;
                        string trimmed = val.Trim();
                        if (trimmed.Contains(' ')) continue;

                        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.Contains('.') ||
                            trimmed.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.Contains('\\') ||
                            trimmed.Contains('/'))
                        {
                            return trimmed;
                        }
                    }
                    finally
                    {
                        ReleaseComSafely(patternObj);
                        ReleaseComSafely(elem);
                    }
                }
            }
            catch { }
            finally
            {
                UiaInterop.ReleaseComSafely(edits);
                UiaInterop.ReleaseComSafely(editCond);
                UiaInterop.ReleaseComSafely(root);
                UiaInterop.ReleaseComSafely(automation);
            }
            return null;
        }

#if DEBUG
        private static void WriteScanDiagnosticLog(
            string windowTitle,
            Rectangle bounds,
            IReadOnlyList<OcrLineBox> lines,
            IReadOnlyList<ActionFieldMapping> mappings,
            IReadOnlyList<DetectedActionField> detected)
        {
            try
            {
                string dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Caiqelle");
                string path = System.IO.Path.Combine(dir, "action_last_scan.log");
                var sb = new StringBuilder();
                sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
                sb.AppendLine($"Title: {windowTitle}");
                sb.AppendLine($"Bounds: {bounds}");
                sb.AppendLine($"Mappings ({mappings.Count}):");
                foreach (var m in mappings)
                {
                    sb.AppendLine($"  - Id={m.Id} Keywords=[{m.Keywords}] HasPlainValue={!string.IsNullOrEmpty(m.PlainValue)}");
                }
                sb.AppendLine($"OcrLines ({lines.Count}):");
                foreach (var l in lines)
                {
                    sb.AppendLine($"  - [{l.Bounds.X},{l.Bounds.Y},{l.Bounds.Width}x{l.Bounds.Height}] \"{l.Text}\"");
                }
                sb.AppendLine($"Detected ({detected.Count}):");
                foreach (var d in detected)
                {
                    sb.AppendLine($"  - Id={d.FieldId} Label=[{d.Label}] Point=({d.TargetScreenPoint.X},{d.TargetScreenPoint.Y})");
                }
                System.IO.File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
#endif

        private static bool IsAlreadyFilledWithValue(IReadOnlyList<OcrLineBox> belowLines, string plainValue)
        {
            if (string.IsNullOrEmpty(plainValue) || belowLines.Count == 0) return false;
            string compactPlain = plainValue.Replace(" ", string.Empty).Replace("　", string.Empty);

            foreach (var b in belowLines)
            {
                string raw = b.Text.Trim();
                if (string.IsNullOrEmpty(raw) || IsPlaceholderLine(raw)) continue;

                // 点滅キャレットが文字に重なって '|' 等が混入した場合の正規化
                string text = raw.Replace("|", string.Empty).Replace("｜", string.Empty).Replace("¦", string.Empty);

                if (text.Contains(plainValue, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (!string.IsNullOrEmpty(compactPlain))
                {
                    string compactText = text.Replace(" ", string.Empty).Replace("　", string.Empty);
                    if (compactText.Contains(compactPlain, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        private static List<OcrLineBox> GetBoundedBelowLines(
            OcrLineBox labelLine,
            IReadOnlyList<OcrLineBox> orderedLines,
            HashSet<OcrLineBox> questionBoundaryLines)
        {
            int searchTop = labelLine.Bounds.Bottom;
            int defaultBottom = labelLine.Bounds.Bottom + Math.Max(150, labelLine.Bounds.Height * 6);
            int searchLeft = labelLine.Bounds.Left - 120;
            int searchRight = Math.Max(labelLine.Bounds.Right + 300, labelLine.Bounds.Left + 460);

            // 次の質問ラベル行が存在する場合、その上端より下へは絶対に越境しない
            int nextQuestionTop = int.MaxValue;
            foreach (var other in orderedLines)
            {
                if (ReferenceEquals(other, labelLine)) continue;
                if (!questionBoundaryLines.Contains(other)) continue;
                if (other.Bounds.Top < labelLine.Bounds.Bottom + 8) continue;
                if (other.Bounds.Left < searchLeft || other.Bounds.Left > searchRight) continue;

                if (other.Bounds.Top < nextQuestionTop)
                {
                    nextQuestionTop = other.Bounds.Top;
                }
            }

            int searchBottom = Math.Min(defaultBottom, nextQuestionTop - 2);

            return orderedLines.Where(other =>
                !ReferenceEquals(other, labelLine) &&
                other.Bounds.Top >= searchTop - 4 &&
                other.Bounds.Top <= searchBottom &&
                other.Bounds.Left >= searchLeft &&
                other.Bounds.Left <= searchRight)
                .OrderBy(other => other.Bounds.Top)
                .ToList();
        }

        private static OcrLineBox? FindDirectPlaceholderForLabel(
            OcrLineBox labelLine,
            IReadOnlyList<OcrLineBox> orderedLines,
            HashSet<OcrLineBox> questionBoundaryLines,
            HashSet<OcrLineBox>? usedPlaceholders)
        {
            var below = GetBoundedBelowLines(labelLine, orderedLines, questionBoundaryLines);
            return below.FirstOrDefault(b =>
                (usedPlaceholders == null || !usedPlaceholders.Contains(b)) &&
                IsPlaceholderLine(b.Text));
        }

        /// <summary>
        /// ラベル文字列に対して登録キーワード群（順番不問）の最高一致度を返す
        /// 3: 完全一致, 2: 敬称・番号・括弧装飾を除いた一致または先頭一致, 1: 部分一致, 0: 不一致
        /// </summary>
        private static int EvaluateKeywordMatch(string cleanLabel, string[] keywords, out string bestKeyword)
        {
            bestKeyword = string.Empty;
            if (string.IsNullOrEmpty(cleanLabel) || keywords == null || keywords.Length == 0)
                return 0;

            string compactLabel = cleanLabel.Replace(" ", string.Empty).Replace("　", string.Empty);
            string coreLabel = StripLabelDecorations(compactLabel);

            int bestQuality = 0;
            foreach (var k in keywords)
            {
                if (string.IsNullOrWhiteSpace(k)) continue;
                string trimK = k.Trim();
                string compactK = trimK.Replace(" ", string.Empty).Replace("　", string.Empty);
                if (string.IsNullOrEmpty(compactK)) continue;

                int quality = 0;
                if (cleanLabel.Equals(trimK, StringComparison.OrdinalIgnoreCase) ||
                    compactLabel.Equals(compactK, StringComparison.OrdinalIgnoreCase))
                {
                    quality = 3;
                }
                else if (coreLabel.Equals(compactK, StringComparison.OrdinalIgnoreCase))
                {
                    quality = 2;
                }
                else if (compactK.Length >= 2)
                {
                    // 1文字キーワード（例: "国"）は OCR 誤認識（"国plan"）や別語句（"全国" 等）への誤爆を防ぐため部分一致を許可しない
                    if (compactLabel.StartsWith(compactK, StringComparison.OrdinalIgnoreCase) ||
                        coreLabel.StartsWith(compactK, StringComparison.OrdinalIgnoreCase))
                    {
                        quality = 2;
                    }
                    else if (cleanLabel.Contains(trimK, StringComparison.OrdinalIgnoreCase) ||
                             compactLabel.Contains(compactK, StringComparison.OrdinalIgnoreCase))
                    {
                        quality = 1;
                    }
                }

                if (quality > bestQuality)
                {
                    bestQuality = quality;
                    bestKeyword = trimK;
                }
            }

            return bestQuality;
        }

        private static string StripLabelDecorations(string compactLabel)
        {
            string s = compactLabel;

            // 先頭の質問番号 ("1.", "Q1.", "問1" 等) を除去
            int idx = 0;
            if (idx < s.Length && (s[idx] == 'Q' || s[idx] == 'q' || s[idx] == '問'))
            {
                idx++;
            }
            while (idx < s.Length && char.IsDigit(s[idx]))
            {
                idx++;
            }
            if (idx > 0 && idx < s.Length && (s[idx] == '.' || s[idx] == '．' || s[idx] == ':' || s[idx] == '：' || s[idx] == ')' || s[idx] == '）'))
            {
                s = s[(idx + 1)..];
            }

            // 末尾の「必須」や括弧書き補足 ("（フルネーム）", "(漢字)" 等) を除去
            if (s.EndsWith("必須", StringComparison.Ordinal))
            {
                s = s[..^2];
            }
            int parenIdx = s.IndexOfAny(new[] { '(', '（', '[', '【' });
            if (parenIdx > 0)
            {
                s = s[..parenIdx];
            }

            // 先頭の敬称 ("お", "ご", "御") を除去
            if (s.Length > 1 && (s[0] == 'お' || s[0] == 'ご' || s[0] == '御'))
            {
                s = s[1..];
            }

            return s.Trim();
        }

        private static string NormalizeLabel(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim();
            s = s.TrimEnd('*', '＊', ':', '：', ' ');
            return s.Trim();
        }

        /// <summary>
        /// カンマ区切りキーワード文字列から比較用に正規化した個別キーワード一覧を抽出する
        /// </summary>
        public static List<(string Display, string Normalized)> ParseNormalizedActionKeywords(string? keywordsInput)
        {
            var result = new List<(string Display, string Normalized)>();
            if (string.IsNullOrWhiteSpace(keywordsInput)) return result;

            foreach (string rawPart in keywordsInput.Split(KeywordSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                string display = rawPart.Trim();
                string normalized = display.Replace(" ", string.Empty).Replace("　", string.Empty);
                if (normalized.Length > 0)
                {
                    result.Add((display, normalized));
                }
            }
            return result;
        }

        /// <summary>
        /// 同一対象サイト（空欄同士を含む）内で、既存マッピングと重複するラベルキーワードがないか検査する
        /// </summary>
        public static bool TryFindDuplicateActionKeyword(
            IEnumerable<ActionFieldMapping> existingMappings,
            ActionFieldMapping? excludingTarget,
            string keywordsInput,
            string? sitePatternInput,
            out string duplicateKeyword)
        {
            duplicateKeyword = string.Empty;
            var candidateKeywords = ParseNormalizedActionKeywords(keywordsInput);
            if (candidateKeywords.Count == 0) return false;

            string normalizedSite = NormalizeSitePatternForDuplicateCheck(sitePatternInput);

            foreach (var existing in existingMappings)
            {
                if (ReferenceEquals(existing, excludingTarget)) continue;
                string existingSite = NormalizeSitePatternForDuplicateCheck(existing.SitePattern);
                if (!string.Equals(existingSite, normalizedSite, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var existingKeywords = ParseNormalizedActionKeywords(existing.Keywords);
                foreach (var cand in candidateKeywords)
                {
                    if (existingKeywords.Any(ek => string.Equals(ek.Normalized, cand.Normalized, StringComparison.OrdinalIgnoreCase)))
                    {
                        duplicateKeyword = cand.Display;
                        return true;
                    }
                }
            }

            return false;
        }

        private static string NormalizeSitePatternForDuplicateCheck(string? sitePattern)
        {
            string trimmed = sitePattern?.Trim() ?? string.Empty;
            return trimmed.TrimEnd('/');
        }

        /// <summary>
        /// 検知種別（フォーム自動入力 / プロンプト展開 / エラー支援）に応じたアクションを一元実行する
        /// </summary>
        public Task<bool> ExecuteActionAsync(ActionDetectionContext context, bool isSecondary = false)
        {
            if (context == null) return Task.FromResult(false);
            return context.Kind switch
            {
                ActionKind.FormFill => ExecuteFillAsync(context),
                ActionKind.PromptExpand => ExecutePromptExpandAsync(context),
                ActionKind.ErrorAssist => ExecuteErrorAssistAsync(context, isSecondary),
                _ => Task.FromResult(false)
            };
        }

        /// <summary>
        /// 入力中トリガー文字を Backspace で消去し、事前登録プロンプトをペースト展開する
        /// </summary>
        public async Task<bool> ExecutePromptExpandAsync(ActionDetectionContext context)
        {
            var match = context?.PromptMatch;
            if (context == null || match == null || string.IsNullOrEmpty(match.PlainPrompt)) return false;
            if (Interlocked.CompareExchange(ref _isExecuting, 1, 0) != 0) return false;

            string? previousClipboardText = null;
            bool hadPreviousText = false;
            bool copiedPrompt = false;

            try
            {
                // Alt + Enter 等で起動された場合、Alt / Ctrl / Shift が物理的に離されるのを待ってから入力を送出する
                // （Alt 押下中に Backspace を送ると Undo 誤爆しトリガーが残るため）
                await WaitForModifierKeysReleasedAsync(timeoutMs: 400);

                IntPtr fg = GetForegroundWindow();
                if (fg != context.WindowHwnd)
                {
                    SetForegroundWindow(context.WindowHwnd);
                    await Task.Delay(80);
                    fg = GetForegroundWindow();
                }
                else
                {
                    await Task.Delay(50);
                }

                if (fg != context.WindowHwnd)
                {
                    return false;
                }

                IntPtr ownHwnd = GetOwnOwnerHwnd();
                if (_settingsManager.ActionRestoreClipboardAfterFill)
                {
                    (hadPreviousText, previousClipboardText) = TryGetClipboardText(ownHwnd);
                }

                if (!SetClipboardTextProtected(ownHwnd, match.PlainPrompt, excludeFromHistory: true))
                {
                    return false;
                }
                copiedPrompt = true;

                // トリガー文字数分だけ Backspace を1文字ずつ確実に送出して消去する
                await SendBackspaceCountAsync(match.TriggerLength);
                await Task.Delay(50);

                // UIA で末尾テキストが確認できる場合、日本語 IME 確定直後等でトリガーが残留していれば 1 回だけ補完消去する
                string? afterTail = await PromptTriggerDetector.ReadFocusedElementTailTextAsync(128);
                if (!string.IsNullOrEmpty(afterTail))
                {
                    string trimmedTail = afterTail.TrimEnd('\r', '\n');
                    if (trimmedTail.EndsWith(match.Trigger, StringComparison.OrdinalIgnoreCase))
                    {
                        await SendBackspaceCountAsync(match.TriggerLength);
                        await Task.Delay(50);
                    }
                }

                if (GetForegroundWindow() != context.WindowHwnd)
                {
                    return false;
                }

                await SendCtrlVAsync();
                await Task.Delay(90);

                lock (_stateLock)
                {
                    _suppressScanUntilUtc = DateTime.UtcNow.AddMilliseconds(900);
                    _lastScannedScreenHash = 0;
                    _lastNotifiedContextKey = BuildContextKey(context.WindowHwnd, context.WindowTitle);
                    // 同一ウィンドウで同じトリガーを連続利用できるよに署名はクリアする
                    _lastNotifiedFieldSignature = string.Empty;
                }
                _promptTypingTracker.Clear();

                _notificationService.ShowNotification($"プロンプト「{match.Title}」を展開しました", "\uE73E");
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ActionService] ExecutePromptExpand error: {ex.Message}");
                return false;
            }
            finally
            {
                if (copiedPrompt)
                {
                    IntPtr ownHwnd = GetOwnOwnerHwnd();
                    if (_settingsManager.ActionRestoreClipboardAfterFill)
                    {
                        bool restored = hadPreviousText && previousClipboardText != null &&
                                        SetClipboardTextProtected(ownHwnd, previousClipboardText, excludeFromHistory: false);
                        if (!restored)
                        {
                            ClearClipboard(ownHwnd);
                        }
                    }
                    else
                    {
                        ClearClipboard(ownHwnd);
                    }
                }
                Interlocked.Exchange(ref _isExecuting, 0);
            }
        }

        /// <summary>
        /// 検知したエラーのコピー（主ボタン）または Web 検索（副ボタン）を実行する
        /// </summary>
        public Task<bool> ExecuteErrorAssistAsync(ActionDetectionContext context, bool isSecondary)
        {
            var err = context?.ErrorMatch;
            if (context == null || err == null) return Task.FromResult(false);

            try
            {
                if (!isSecondary)
                {
                    IntPtr ownHwnd = GetOwnOwnerHwnd();
                    if (!SetClipboardTextProtected(ownHwnd, err.CopyText, excludeFromHistory: false))
                    {
                        return Task.FromResult(false);
                    }
                    _notificationService.ShowNotification("エラー内容をクリップボードにコピーしました", "\uE8C8");
                }
                else
                {
                    string searchUrl = ErrorContextDetector.BuildSearchUrl(err.SanitizedSearchQuery, _settingsManager.ActionErrorSearchEngine);
                    if (!Uri.TryCreate(searchUrl, UriKind.Absolute, out var uri) ||
                        !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                    {
                        return Task.FromResult(false);
                    }
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = uri.AbsoluteUri,
                        UseShellExecute = true
                    });
                    _notificationService.ShowNotification("エラーをブラウザで検索しました", "\uE721");
                }

                lock (_stateLock)
                {
                    _suppressScanUntilUtc = DateTime.UtcNow.AddMilliseconds(1500);
                    _lastNotifiedContextKey = BuildContextKey(context.WindowHwnd, context.WindowTitle);
                    _lastNotifiedFieldSignature = $"error:{err.Signature}";
                }
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ActionService] ExecuteErrorAssist error: {ex.Message}");
                return Task.FromResult(false);
            }
        }

        /// <summary>
        /// ユーザーの承認後に、対象ウィンドウの同一性を再検証したうえで自動入力を実行する
        /// </summary>
        public async Task<bool> ExecuteFillAsync(ActionDetectionContext context)
        {
            if (context == null || context.Fields.Count == 0) return false;
            if (Interlocked.CompareExchange(ref _isExecuting, 1, 0) != 0) return false;

            string? previousClipboardText = null;
            bool hadPreviousText = false;
            bool copiedSensitiveValue = false;
            var fillLog = new StringBuilder();
            fillLog.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
            fillLog.AppendLine($"TargetHwnd: 0x{context.WindowHwnd.ToInt64():X} Title: {context.WindowTitle} Fields: {context.Fields.Count}");

            try
            {
                // 1. 実行直前にフォアグラウンドウィンドウの同一性を検証し、必要時のみフォーカス復帰を待機
                IntPtr fg = GetForegroundWindow();
                if (fg != context.WindowHwnd)
                {
                    SetForegroundWindow(context.WindowHwnd);
                    await Task.Delay(70);
                    fg = GetForegroundWindow();
                }
                else
                {
                    await Task.Delay(20);
                }

                if (fg != context.WindowHwnd)
                {
                    fillLog.AppendLine($"Abort: Foreground mismatch (actual=0x{fg.ToInt64():X})");
                    return false;
                }

                string currentTitle = GetWindowTitle(fg);
                if (!string.Equals(currentTitle, context.WindowTitle, StringComparison.Ordinal))
                {
                    fillLog.AppendLine($"Abort: Title mismatch (actual={currentTitle})");
                    return false;
                }

                IntPtr ownHwnd = GetOwnOwnerHwnd();
                fillLog.AppendLine($"OwnHwnd: 0x{ownHwnd.ToInt64():X}");

                // 2. 元のクリップボードテキストを退避
                if (_settingsManager.ActionRestoreClipboardAfterFill)
                {
                    (hadPreviousText, previousClipboardText) = TryGetClipboardText(ownHwnd);
                }

                // 3. 各入力欄へ順番に入力（クリックでフォーカス確定 → クリップボード設定 → Ctrl+V）
                for (int i = 0; i < context.Fields.Count; i++)
                {
                    var field = context.Fields[i];
                    if (!IsTargetContextStillValid(context.WindowHwnd, context.WindowTitle, field.SitePattern))
                    {
                        fillLog.AppendLine($"[{i}] Abort: Foreground, title, or URL changed before field");
                        return false;
                    }

                    Point targetPoint = field.TargetScreenPoint;
                    if (i > 0)
                    {
                        // 前の項目入力によるバリデーションエラー表示等でレイアウトが上下にズレる場合があるため、
                        // 現在の画面から対象入力欄の最新座標を再検出する
                        Point? refreshed = await TryRefreshFieldScreenPointAsync(context.WindowHwnd, context.WindowTitle, field.FieldId);
                        if (refreshed.HasValue)
                        {
                            fillLog.AppendLine($"[{i}] Refreshed [{field.Label}] point: ({targetPoint.X},{targetPoint.Y}) -> ({refreshed.Value.X},{refreshed.Value.Y})");
                            targetPoint = refreshed.Value;
                        }

                        if (!IsTargetContextStillValid(context.WindowHwnd, context.WindowTitle, field.SitePattern))
                        {
                            fillLog.AppendLine($"[{i}] Abort: Foreground, title, or URL changed after refresh");
                            return false;
                        }
                    }

                    if (!SetClipboardTextProtected(ownHwnd, field.PlainValue, excludeFromHistory: true))
                    {
                        fillLog.AppendLine($"[{i}] Abort: SetClipboardTextProtected failed for [{field.Label}]");
                        return false;
                    }
                    copiedSensitiveValue = true;

                    SetCursorPos(targetPoint.X, targetPoint.Y);
                    SendMouseMoveNudge();
                    await Task.Delay(15);
                    if (!IsTargetContextStillValid(context.WindowHwnd, context.WindowTitle, field.SitePattern))
                    {
                        fillLog.AppendLine($"[{i}] Abort: Foreground, title, or URL changed before click");
                        return false;
                    }
                    await SendMouseLeftClickAsync();
                    await Task.Delay(70);

                    if (!IsTargetContextStillValid(context.WindowHwnd, context.WindowTitle, field.SitePattern))
                    {
                        fillLog.AppendLine($"[{i}] Abort: Foreground, title, or URL changed before paste");
                        return false;
                    }
                    await SendCtrlVAsync();
                    bool hasNextField = i + 1 < context.Fields.Count;
                    await Task.Delay(hasNextField ? 160 : 90);
                    fillLog.AppendLine($"[{i}] Filled [{field.Label}] at ({targetPoint.X},{targetPoint.Y}) len={field.PlainValue.Length}");
                }

                // 入力直後の再描画を短時間だけ抑制し、同じ項目が再検知されないよう直近コンテキストと入力済み項目を維持
                string filledContextKey = BuildContextKey(context.WindowHwnd, context.WindowTitle);
                lock (_stateLock)
                {
                    _suppressScanUntilUtc = DateTime.UtcNow.AddMilliseconds(1000);
                    _lastScannedScreenHash = 0;
                    _lastNotifiedContextKey = filledContextKey;
                    _lastNotifiedFieldSignature = "form:" + string.Join("|", context.Fields.Select(f => f.FieldId).OrderBy(id => id, StringComparer.Ordinal));

                    if (!_filledFieldIdsByContext.TryGetValue(filledContextKey, out var filledSet))
                    {
                        filledSet = new HashSet<string>(StringComparer.Ordinal);
                        _filledFieldIdsByContext[filledContextKey] = filledSet;
                    }
                    foreach (var f in context.Fields)
                    {
                        filledSet.Add(f.FieldId);
                    }
                }
                _notificationService.ShowNotification($"{context.Fields.Count}件のフォーム項目を入力しました", "\uE73E");
                fillLog.AppendLine("Completed: true");
                return true;
            }
            catch (Exception ex)
            {
                fillLog.AppendLine($"Exception: {ex}");
                Debug.WriteLine($"[ActionService] ExecuteFill error: {ex.Message}");
                return false;
            }
            finally
            {
#if DEBUG
                WriteFillDiagnosticLog(fillLog.ToString());
#endif
                // 機密値を実際にクリップボードへコピーした場合のみ復元・クリアを行い、早期中断時に既存クリップボードを誤消去しない
                if (copiedSensitiveValue)
                {
                    IntPtr ownHwnd = GetOwnOwnerHwnd();
                    if (_settingsManager.ActionRestoreClipboardAfterFill)
                    {
                        bool restored = hadPreviousText && previousClipboardText != null &&
                                        SetClipboardTextProtected(ownHwnd, previousClipboardText, excludeFromHistory: false);
                        if (!restored)
                        {
                            ClearClipboard(ownHwnd);
                        }
                    }
                    else
                    {
                        // 復元無効時でも自動入力に使用した機密値がクリップボードに残留しないよう必ずクリア
                        ClearClipboard(ownHwnd);
                    }
                }
                Interlocked.Exchange(ref _isExecuting, 0);
            }
        }

        private bool IsTargetContextStillValid(IntPtr expectedHwnd, string expectedTitle, string? fieldSitePattern)
        {
            if (GetForegroundWindow() != expectedHwnd)
            {
                return false;
            }
            if (!string.Equals(GetWindowTitle(expectedHwnd), expectedTitle, StringComparison.Ordinal))
            {
                return false;
            }

            bool hasSitePattern = !string.IsNullOrWhiteSpace(fieldSitePattern);
            if (_settingsManager.IsActionUrlWhitelistEnabled || hasSitePattern)
            {
                string? activeUrl = TryGetActiveBrowserUrl(expectedHwnd);
                if (_settingsManager.IsActionUrlWhitelistEnabled &&
                    !IsUrlAllowedByWhitelist(activeUrl, _settingsManager.GetActionUrlWhitelistSnapshot()))
                {
                    return false;
                }
                if (hasSitePattern &&
                    !IsUrlAllowedByWhitelist(activeUrl, new[] { fieldSitePattern!.Trim() }))
                {
                    return false;
                }
            }
            return true;
        }

        private async Task<Point?> TryRefreshFieldScreenPointAsync(IntPtr hwnd, string windowTitle, string fieldId)
        {
            try
            {
                if (!GetWindowRect(hwnd, out RECT rect)) return null;
                int width = rect.Right - rect.Left;
                int height = rect.Bottom - rect.Top;
                if (width < 200 || height < 200) return null;

                var bounds = new Rectangle(rect.Left, rect.Top, width, height);
                IReadOnlyList<OcrLineBox> lines;
                await _ocrBitmapSemaphore.WaitAsync();
                try
                {
                    if (_disposed) return null;
                    var captured = _screenshotService.CaptureRegionToSoftwareBitmap(bounds, _reuseOcrBitmap);
                    if (captured == null) return null;
                    _reuseOcrBitmap = captured;

                    lines = await _ocrService.ExtractLinesWithBoundsAsync(captured);
                }
                finally
                {
                    _ocrBitmapSemaphore.Release();
                    TryDisposeReuseOcrBitmapIfDisposed();
                }
                if (lines.Count == 0) return null;

                string? activeUrl = TryGetActiveBrowserUrl(hwnd);
                var detected = DetectFormFields(lines, windowTitle, bounds.Location, _settingsManager.GetActionMappingsSnapshot(), activeUrl);
                var match = detected.FirstOrDefault(f => string.Equals(f.FieldId, fieldId, StringComparison.Ordinal));
                return match?.TargetScreenPoint;
            }
            catch
            {
                return null;
            }
        }

#if DEBUG
        private static void WriteFillDiagnosticLog(string content)
        {
            try
            {
                string dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Caiqelle");
                string path = System.IO.Path.Combine(dir, "action_last_fill.log");
                System.IO.File.WriteAllText(path, content, Encoding.UTF8);
            }
            catch { }
        }
#endif

        private bool IsOnBatteryPowerCached(long nowTicks)
        {
            // 5 秒に 1 回だけ OS の電源状態を取得してキャッシュ
            if (nowTicks - Interlocked.Read(ref _lastPowerCheckTicks) >= TimeSpan.TicksPerSecond * 5)
            {
                Interlocked.Exchange(ref _lastPowerCheckTicks, nowTicks);
                if (GetSystemPowerStatus(out SYSTEM_POWER_STATUS status))
                {
                    // ACLineStatus == 0: オフライン（バッテリー駆動）
                    _cachedOnBattery = status.ACLineStatus == 0;
                }
            }
            return _cachedOnBattery;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        private static IntPtr GetOwnOwnerHwnd()
        {
            try
            {
                var mainWindow = ((App)Microsoft.UI.Xaml.Application.Current).MainWindow;
                if (mainWindow != null)
                {
                    return WinRT.Interop.WindowNative.GetWindowHandle(mainWindow);
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        private static string BuildContextKey(IntPtr hwnd, string title) => $"{hwnd.ToInt64()}|{title}";

        private static bool IsBrowserProcess(uint pid)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                string name = proc.ProcessName;
                return BrowserProcessNames.Any(b => name.Equals(b, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return false;
            }
        }

        public static bool IsExcludedSystemDialogTitle(string? title)
        {
            if (string.IsNullOrWhiteSpace(title)) return false;
            string trimmed = title.Trim();
            if (ExcludedSystemDialogExactTitles.Any(t => string.Equals(trimmed, t, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            return ExcludedSystemDialogTitles.Any(t => trimmed.Contains(t, StringComparison.OrdinalIgnoreCase));
        }

        private static string GetWindowClassName(IntPtr hwnd)
        {
            var sb = new StringBuilder(64);
            int len = GetClassName(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString(0, len) : string.Empty;
        }

        private static string GetWindowTitle(IntPtr hwnd)
        {
            int len = GetWindowTextLength(hwnd);
            if (len <= 0) return string.Empty;
            var sb = new StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        #region Win32 Input & Protected Clipboard

        private const uint CF_UNICODETEXT = 13;
        private const uint GMEM_MOVEABLE = 0x0002;
        private static readonly uint CF_CAN_INCLUDE_IN_HISTORY = RegisterClipboardFormat("CanIncludeInClipboardHistory");
        private static readonly uint CF_CAN_UPLOAD_TO_CLOUD = RegisterClipboardFormat("CanUploadToCloudClipboard");
        private static readonly uint CF_EXCLUDE_FROM_MONITOR = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");

        private static bool IsClipboardDwordZero(uint format)
        {
            if (format == 0 || !IsClipboardFormatAvailable(format)) return false;
            IntPtr hData = GetClipboardData(format);
            if (hData == IntPtr.Zero) return false;
            IntPtr ptr = GlobalLock(hData);
            if (ptr == IntPtr.Zero) return false;
            try
            {
                return Marshal.ReadInt32(ptr) == 0;
            }
            finally
            {
                GlobalUnlock(hData);
            }
        }

        private static (bool hasText, string? text) TryGetClipboardText(IntPtr ownerHwnd)
        {
            try
            {
                if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return (false, null);
                if (!OpenClipboard(ownerHwnd)) return (false, null);
                try
                {
                    // パスワードマネージャー等が保護フラグを付与している内容は読み出し（退避）せず保護する
                    if ((CF_EXCLUDE_FROM_MONITOR != 0 && IsClipboardFormatAvailable(CF_EXCLUDE_FROM_MONITOR))
                        || IsClipboardDwordZero(CF_CAN_INCLUDE_IN_HISTORY)
                        || IsClipboardDwordZero(CF_CAN_UPLOAD_TO_CLOUD))
                    {
                        return (false, null);
                    }

                    IntPtr hData = GetClipboardData(CF_UNICODETEXT);
                    if (hData == IntPtr.Zero) return (false, null);
                    IntPtr ptr = GlobalLock(hData);
                    if (ptr == IntPtr.Zero) return (false, null);
                    try
                    {
                        return (true, Marshal.PtrToStringUni(ptr));
                    }
                    finally
                    {
                        GlobalUnlock(hData);
                    }
                }
                finally
                {
                    CloseClipboard();
                }
            }
            catch
            {
                return (false, null);
            }
        }

        private static bool SetClipboardTextProtected(IntPtr ownerHwnd, string text, bool excludeFromHistory)
        {
            for (int i = 0; i < 15; i++)
            {
                if (OpenClipboard(ownerHwnd))
                {
                    try
                    {
                        EmptyClipboard();
                        byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
                        if (!SetClipboardBytes(CF_UNICODETEXT, bytes)) return false;

                        if (excludeFromHistory)
                        {
                            byte[] zeroDword = BitConverter.GetBytes(0);
                            if (CF_CAN_INCLUDE_IN_HISTORY != 0) SetClipboardBytes(CF_CAN_INCLUDE_IN_HISTORY, zeroDword);
                            if (CF_CAN_UPLOAD_TO_CLOUD != 0) SetClipboardBytes(CF_CAN_UPLOAD_TO_CLOUD, zeroDword);
                            if (CF_EXCLUDE_FROM_MONITOR != 0) SetClipboardBytes(CF_EXCLUDE_FROM_MONITOR, zeroDword);
                        }
                        return true;
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                Thread.Sleep(20);
            }
            return false;
        }

        private static void ClearClipboard(IntPtr ownerHwnd)
        {
            try
            {
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    if (OpenClipboard(ownerHwnd))
                    {
                        try
                        {
                            if (EmptyClipboard()) return;
                        }
                        finally { CloseClipboard(); }
                    }
                    Thread.Sleep(15);
                }
            }
            catch { }
        }

        private static bool SetClipboardBytes(uint format, byte[] data)
        {
            IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
            if (hGlobal == IntPtr.Zero) return false;
            IntPtr ptr = GlobalLock(hGlobal);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(hGlobal);
                return false;
            }
            try { Marshal.Copy(data, 0, ptr, data.Length); }
            finally { GlobalUnlock(hGlobal); }

            if (SetClipboardData(format, hGlobal) == IntPtr.Zero)
            {
                GlobalFree(hGlobal);
                return false;
            }
            return true;
        }

        private static void SendMouseMoveNudge()
        {
            var input = new INPUT[1];
            input[0].type = INPUT_MOUSE;
            input[0].U.mi.dwFlags = MOUSEEVENTF_MOVE;
            input[0].U.mi.dx = 0;
            input[0].U.mi.dy = 0;
            SendInput(1, input, Marshal.SizeOf<INPUT>());
        }

        private static async Task SendMouseLeftClickAsync()
        {
            var down = new INPUT[1];
            down[0].type = INPUT_MOUSE;
            down[0].U.mi.dwFlags = MOUSEEVENTF_LEFTDOWN;
            SendInput(1, down, Marshal.SizeOf<INPUT>());

            await Task.Delay(25);

            var up = new INPUT[1];
            up[0].type = INPUT_MOUSE;
            up[0].U.mi.dwFlags = MOUSEEVENTF_LEFTUP;
            SendInput(1, up, Marshal.SizeOf<INPUT>());
        }

        private static async Task WaitForModifierKeysReleasedAsync(int timeoutMs)
        {
            const int VK_SHIFT = 0x10;
            const int VK_CONTROL = 0x11;
            const int VK_MENU = 0x12;

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                bool anyDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0
                            || (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
                            || (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                if (!anyDown)
                {
                    break;
                }
                await Task.Delay(15);
            }
        }

        private static async Task SendBackspaceCountAsync(int count)
        {
            if (count <= 0) return;
            const ushort VK_BACK = 0x08;
            ushort scanBack = (ushort)MapVirtualKey(VK_BACK, 0);
            int clamped = Math.Min(count, SettingsManager.MaxActionPromptTriggerLength);
            for (int i = 0; i < clamped; i++)
            {
                var down = new INPUT[1];
                down[0].type = INPUT_KEYBOARD;
                down[0].U.ki.wVk = VK_BACK;
                down[0].U.ki.wScan = scanBack;
                SendInput(1, down, Marshal.SizeOf<INPUT>());

                await Task.Delay(10);

                var up = new INPUT[1];
                up[0].type = INPUT_KEYBOARD;
                up[0].U.ki.wVk = VK_BACK;
                up[0].U.ki.wScan = scanBack;
                up[0].U.ki.dwFlags = KEYEVENTF_KEYUP;
                SendInput(1, up, Marshal.SizeOf<INPUT>());

                await Task.Delay(14);
            }
        }

        private static async Task SendCtrlVAsync()
        {
            const ushort VK_CONTROL = 0x11;
            const ushort VK_V = 0x56;
            ushort scanCtrl = (ushort)MapVirtualKey(VK_CONTROL, 0);
            ushort scanV = (ushort)MapVirtualKey(VK_V, 0);

            var ctrlDown = new INPUT[1];
            ctrlDown[0].type = INPUT_KEYBOARD;
            ctrlDown[0].U.ki.wVk = VK_CONTROL;
            ctrlDown[0].U.ki.wScan = scanCtrl;
            SendInput(1, ctrlDown, Marshal.SizeOf<INPUT>());
            try
            {
                await Task.Delay(15);

                var vPress = new INPUT[2];
                vPress[0].type = INPUT_KEYBOARD;
                vPress[0].U.ki.wVk = VK_V;
                vPress[0].U.ki.wScan = scanV;
                vPress[1].type = INPUT_KEYBOARD;
                vPress[1].U.ki.wVk = VK_V;
                vPress[1].U.ki.wScan = scanV;
                vPress[1].U.ki.dwFlags = KEYEVENTF_KEYUP;
                SendInput(2, vPress, Marshal.SizeOf<INPUT>());
                await Task.Delay(15);
            }
            finally
            {
                var ctrlUp = new INPUT[1];
                ctrlUp[0].type = INPUT_KEYBOARD;
                ctrlUp[0].U.ki.wVk = VK_CONTROL;
                ctrlUp[0].U.ki.wScan = scanCtrl;
                ctrlUp[0].U.ki.dwFlags = KEYEVENTF_KEYUP;
                SendInput(1, ctrlUp, Marshal.SizeOf<INPUT>());
            }
        }

        private const uint INPUT_MOUSE = 0;
        private const uint INPUT_KEYBOARD = 1;
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint KEYEVENTF_KEYUP = 0x0002;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT { public uint type; public InputUnion U; }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint RegisterClipboardFormat(string lpszFormat);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        #endregion

        private void TryDisposeReuseOcrBitmapIfDisposed()
        {
            if (!_disposed) return;
            if (_ocrBitmapSemaphore.Wait(0))
            {
                try
                {
                    _reuseOcrBitmap?.Dispose();
                    _reuseOcrBitmap = null;
                }
                finally
                {
                    _ocrBitmapSemaphore.Release();
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposedState, 1) != 0) return;
            StopMonitoring();
            TryDisposeReuseOcrBitmapIfDisposed();
        }
    }
}
