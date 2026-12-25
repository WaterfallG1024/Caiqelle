using System;
using System.Diagnostics;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Caiqelle.Views
{
    /// <summary>
    /// 音声リワインド専用 Win2D 波形キャンバス（プレビューモード／エディターモード両対応）。
    /// ・プレビューモード：波形は画面中央からスタートして右へ進み、右端到達後は右端で記録を続けながら左へ滑らかにスクロール。
    /// ・エディターモード：録音バッファ全体を見渡せる大型トリミングタイムライン（左右ハンドル・範囲スライド・クリックシーク）。
    /// ・アニメーション最適化：停止／静止時は再描画を自動停止し GPU 負荷を 0% に抑制、毎フレームの配列確保を排除。
    /// </summary>
    public sealed class AudioWaveformCanvas : Grid
    {
        private enum DragMode
        {
            None,
            ScrubPreview,
            EditorTrimStart,
            EditorTrimEnd,
            EditorMoveBand,
            EditorSeekHead
        }

        private const float RulerHeight = 22.0f;
        private const float PaddingBottom = 10.0f;
        private const float RightEdgePadding = 24.0f;
        private const float EditorPadX = 16.0f;
        private const float HandleHitRadius = 16.0f;

        private const float PixelsPerSecond = 44.0f;
        private const float BucketSeconds = 0.1f;
        private const float BarSpacing = PixelsPerSecond * BucketSeconds;
        private const float BarWidth = 2.4f;
        private const double MinTrimSpanSec = 0.5;
        private const double MaxEditorZoom = 30.0;

        private readonly CanvasControl _canvas;
        private readonly CanvasTextFormat _rulerTextFormat = new()
        {
            FontFamily = "Segoe UI Variable Text, Yu Gothic UI",
            FontSize = 10.5f,
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };
        private readonly CanvasTextFormat _chipTextFormat = new()
        {
            FontFamily = "Segoe UI Variable Text, Yu Gothic UI",
            FontSize = 11.0f,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };

        // 毎フレームの GC 確保を防ぐ再利用グラデーションストップ配列
        private readonly CanvasGradientStop[] _glowStops = new CanvasGradientStop[2];

        private float[] _peaks = Array.Empty<float>();
        private TimeSpan _bufferedDuration = TimeSpan.Zero;
        private double _selectionStartFromStartSec = 0.0;
        private double _selectionEndFromStartSec = 0.0;
        private double _targetHeadFromEndSec = 0.0;
        private double _displayHeadFromEndSec = 0.0;
        private bool _isRecordingActive;
        private bool _isPlaying;
        private bool _isEditorMode;
        private bool _isDarkTheme = true;

        // エディターモード用の拡大縮小・表示開始位置
        private double _editorZoom = 1.0;
        private double _editorViewStartSec = 0.0;

        private DragMode _dragMode = DragMode.None;
        private double _dragStartX;
        private double _dragInitialHeadFromEndSec;
        private double _dragInitialSelStartSec;
        private double _dragInitialSelEndSec;

        private bool _isAnimating;
        private bool _needsRender = true;
        private long _lastFrameTimestamp;
        private long _lastPeakUpdateTimestamp;
        private float _animTimeSec;

        /// <summary>シーク操作通知（末尾からの秒数）</summary>
        public event Action<double>? HeadScrubbedFromEnd;

        /// <summary>エディターモードでのトリミング範囲変更通知（先頭からの開始秒・終了秒）</summary>
        public event Action<double, double>? EditorTrimChangedFromStart;

        /// <summary>エディターモードでのズーム倍率変更通知</summary>
        public event Action<double>? EditorZoomChanged;

        public bool IsDarkTheme
        {
            get => _isDarkTheme;
            set
            {
                if (_isDarkTheme != value)
                {
                    _isDarkTheme = value;
                    RequestRender();
                }
            }
        }

        public AudioWaveformCanvas()
        {
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

            _canvas = new CanvasControl
            {
                ClearColor = Color.FromArgb(0, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            _canvas.Draw += OnDraw;
            Children.Add(_canvas);

            ManipulationMode = ManipulationModes.Scale | ManipulationModes.TranslateX;
            ManipulationDelta += OnManipulationDelta;
            PointerPressed += OnPointerPressed;
            PointerMoved += OnPointerMoved;
            PointerReleased += OnPointerReleased;
            PointerCaptureLost += OnPointerCaptureLost;
            PointerWheelChanged += OnPointerWheelChanged;
            SizeChanged += (_, _) => RequestRender();
            Unloaded += (_, _) => StopAnimation();
        }

        public void AdjustEditorZoom(double factor)
        {
            if (!_isEditorMode || _bufferedDuration.TotalSeconds <= 0.2) return;
            ApplyEditorZoomAtX(_editorZoom * factor, ActualWidth * 0.5);
        }

        public void ResetEditorZoom()
        {
            if (Math.Abs(_editorZoom - 1.0) < 0.001 && Math.Abs(_editorViewStartSec) < 0.001) return;
            _editorZoom = 1.0;
            _editorViewStartSec = 0.0;
            EditorZoomChanged?.Invoke(_editorZoom);
            RequestRender();
        }

        public void StartAnimation()
        {
            if (_isAnimating) return;
            _isAnimating = true;
            _needsRender = true;
            _lastFrameTimestamp = Stopwatch.GetTimestamp();
            _lastPeakUpdateTimestamp = _lastFrameTimestamp;
            CompositionTarget.Rendering += OnCompositionRendering;
        }

        public void StopAnimation()
        {
            if (!_isAnimating) return;
            _isAnimating = false;
            CompositionTarget.Rendering -= OnCompositionRendering;
        }

        private void RequestRender()
        {
            _needsRender = true;
            if (!_isAnimating) _canvas.Invalidate();
        }

        public void UpdateState(
            float[] peaks,
            TimeSpan bufferedDuration,
            double selectionStartFromStartSec,
            double selectionEndFromStartSec,
            double headFromEndSec,
            bool isRecordingActive,
            bool isPlaying,
            bool isEditorMode)
        {
            bool modeChanged = _isEditorMode != isEditorMode;
            double nextSelStart = Math.Max(0.0, selectionStartFromStartSec);
            double nextSelEnd = Math.Max(nextSelStart, selectionEndFromStartSec);
            bool selChanged = _dragMode != DragMode.EditorTrimStart
                && _dragMode != DragMode.EditorTrimEnd
                && _dragMode != DragMode.EditorMoveBand
                && (Math.Abs(nextSelStart - _selectionStartFromStartSec) > 0.0005
                    || Math.Abs(nextSelEnd - _selectionEndFromStartSec) > 0.0005);

            bool changed = peaks.Length != _peaks.Length
                || Math.Abs(bufferedDuration.TotalSeconds - _bufferedDuration.TotalSeconds) > 0.001
                || _isRecordingActive != isRecordingActive
                || _isPlaying != isPlaying
                || modeChanged
                || selChanged;

            _peaks = peaks ?? Array.Empty<float>();
            _bufferedDuration = bufferedDuration;
            _isRecordingActive = isRecordingActive;
            _isPlaying = isPlaying;
            _isEditorMode = isEditorMode;

            if (modeChanged)
            {
                _editorZoom = 1.0;
                _editorViewStartSec = 0.0;
                EditorZoomChanged?.Invoke(_editorZoom);
            }

            if (_dragMode != DragMode.EditorTrimStart && _dragMode != DragMode.EditorTrimEnd && _dragMode != DragMode.EditorMoveBand)
            {
                _selectionStartFromStartSec = nextSelStart;
                _selectionEndFromStartSec = nextSelEnd;
            }

            if (changed)
            {
                _lastPeakUpdateTimestamp = Stopwatch.GetTimestamp();
                _needsRender = true;
            }

            if (_dragMode == DragMode.None)
            {
                double clampedHead = Math.Clamp(headFromEndSec, 0.0, Math.Max(0.0, bufferedDuration.TotalSeconds));
                if (Math.Abs(clampedHead - _targetHeadFromEndSec) > 0.0005)
                {
                    _targetHeadFromEndSec = clampedHead;
                    _needsRender = true;
                }
                if ((!_isPlaying || !_isAnimating) && Math.Abs(_targetHeadFromEndSec - _displayHeadFromEndSec) > 0.001)
                {
                    _displayHeadFromEndSec = _targetHeadFromEndSec;
                    _needsRender = true;
                }
            }

            if (!_isAnimating && _needsRender)
            {
                StartAnimation();
                _canvas.Invalidate();
            }
        }

        /// <summary>
        /// Win2D ネイティブテキストフォーマットと描画サーフェスを明示的に解放する
        /// </summary>
        public void Cleanup()
        {
            StopAnimation();
            try { _rulerTextFormat.Dispose(); } catch { }
            try { _chipTextFormat.Dispose(); } catch { }
            try { _canvas.RemoveFromVisualTree(); } catch { }
        }

        private void OnCompositionRendering(object? sender, object e)
        {
            if (!_isAnimating) return;

            long now = Stopwatch.GetTimestamp();
            float dt = (float)((now - _lastFrameTimestamp) / (double)Stopwatch.Frequency);
            _lastFrameTimestamp = now;
            dt = Math.Clamp(dt, 0.001f, 0.05f);

            bool headMoving = _dragMode == DragMode.None && Math.Abs(_targetHeadFromEndSec - _displayHeadFromEndSec) > 0.0005;
            bool activeMotion = (_isRecordingActive && !_isEditorMode) || _isPlaying || _dragMode != DragMode.None || headMoving;

            if (!activeMotion && !_needsRender)
            {
                // 静止状態ではレンダリング購読を一時解除して VSync 起床を停止（省電力最適化）
                StopAnimation();
                return;
            }

            _animTimeSec += dt;
            if (headMoving)
            {
                double lerp = Math.Min(1.0, dt * 16.0);
                _displayHeadFromEndSec += (_targetHeadFromEndSec - _displayHeadFromEndSec) * lerp;
            }

            _needsRender = false;
            _canvas.Invalidate();
        }

        private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
        {
            float w = (float)sender.ActualWidth;
            float h = (float)sender.ActualHeight;
            if (w <= 40 || h <= RulerHeight + PaddingBottom + 20) return;

            var ds = args.DrawingSession;
            if (_isEditorMode)
            {
                DrawEditorMode(ds, w, h);
            }
            else
            {
                DrawPreviewMode(ds, w, h);
            }
        }

        #region プレビューモード（中央スタート → 右へ進行 → 右端で記録継続）

        private void DrawPreviewMode(CanvasDrawingSession ds, float w, float h)
        {
            float plotTop = RulerHeight + 4.0f;
            float plotH = h - plotTop - PaddingBottom;
            float centerY = plotTop + plotH * 0.5f;

            double liveSubSec = 0.0;
            if (_isRecordingActive && !_isPlaying && _dragMode == DragMode.None && _displayHeadFromEndSec < 0.05)
            {
                double sinceUpdate = (Stopwatch.GetTimestamp() - _lastPeakUpdateTimestamp) / (double)Stopwatch.Frequency;
                liveSubSec = Math.Clamp(sinceUpdate, 0.0, 0.095);
            }

            double totalSec = _bufferedDuration.TotalSeconds + liveSubSec;
            double headFromStartSec = Math.Max(0.0, totalSec - _displayHeadFromEndSec);

            // 中央スタート → 右へ進み → 右端 (w - RightEdgePadding) 到達後は右端で記録を継続
            float startAnchorX = w * 0.5f;
            float rightAnchorX = w - RightEdgePadding;
            float liveHeadX = MathF.Min(rightAnchorX, startAnchorX + (float)(totalSec * PixelsPerSecond));
            // シーク時は中央基準へ滑らかに寄せ、ライブ時は liveHeadX を基準にする
            float anchorX = _displayHeadFromEndSec < 0.05
                ? liveHeadX
                : MathF.Min(rightAnchorX, MathF.Max(startAnchorX, liveHeadX));

            Color rulerTickColor = _isDarkTheme ? Color.FromArgb(0x30, 255, 255, 255) : Color.FromArgb(0x28, 0, 0, 0);
            Color rulerTextColor = _isDarkTheme ? Color.FromArgb(0x88, 225, 228, 236) : Color.FromArgb(0x88, 60, 64, 74);
            Color centerAxisColor = _isDarkTheme ? Color.FromArgb(0x1E, 255, 255, 255) : Color.FromArgb(0x18, 0, 0, 0);
            Color barColor = ResolveThemeAccentColor();
            Color futureBarColor = _isDarkTheme ? Color.FromArgb(0x48, 185, 192, 208) : Color.FromArgb(0x52, 115, 122, 138);
            Color pinColor = barColor;

            // 1. 上部タイムルーラー
            DrawScrollingTimeRuler(ds, w, anchorX, headFromStartSec, rulerTickColor, rulerTextColor);

            // 2. 中央水平ガイド線
            ds.DrawLine(0, centerY, w, centerY, centerAxisColor, 1.0f);

            // 3. ダイナミックコントラスト波形バー
            float maxHalfH = plotH * 0.44f;
            int peakCount = _peaks.Length;
            if (peakCount > 0)
            {
                double leftVisibleSec = headFromStartSec - (anchorX / PixelsPerSecond);
                double rightVisibleSec = headFromStartSec + ((w - anchorX) / PixelsPerSecond);
                int firstIdx = Math.Clamp((int)Math.Floor(leftVisibleSec / BucketSeconds) - 1, 0, peakCount - 1);
                int lastIdx = Math.Clamp((int)Math.Ceiling(rightVisibleSec / BucketSeconds) + 1, 0, peakCount - 1);

                ComputeVisibleRange(firstIdx, lastIdx, out float visMin, out float visRange);

                for (int i = firstIdx; i <= lastIdx; i++)
                {
                    double barTimeSec = (i + 0.5) * BucketSeconds;
                    float x = anchorX + (float)((barTimeSec - headFromStartSec) * PixelsPerSecond);
                    if (x < -BarSpacing || x > w + BarSpacing) continue;

                    float halfH = ComputeShapedHalfHeight(_peaks[i], visMin, visRange, maxHalfH);
                    bool isBeforeHead = barTimeSec <= headFromStartSec + 0.05;
                    ds.FillRoundedRectangle(
                        x - BarWidth * 0.5f,
                        centerY - halfH,
                        BarWidth,
                        halfH * 2.0f,
                        BarWidth * 0.5f,
                        BarWidth * 0.5f,
                        isBeforeHead ? barColor : futureBarColor);
                }
            }

            // 4. 録音中のライブヘッド脈動グロー（ゼロアロケーション再利用配列）
            if (_isRecordingActive && !_isPlaying)
            {
                float latestAmp = peakCount > 0 ? _peaks[^1] : 0.0f;
                float pulse = 0.55f + 0.45f * MathF.Sin(_animTimeSec * 4.5f);
                float glowR = 10.0f + latestAmp * 16.0f + pulse * 3.0f;
                _glowStops[0] = new CanvasGradientStop { Position = 0.0f, Color = WithAlpha(pinColor, (byte)(80 * pulse)) };
                _glowStops[1] = new CanvasGradientStop { Position = 1.0f, Color = WithAlpha(pinColor, 0) };
                using var glowBrush = new CanvasRadialGradientBrush(ds.Device, _glowStops)
                {
                    Center = new Vector2(anchorX, centerY),
                    RadiusX = glowR,
                    RadiusY = glowR * 1.4f
                };
                ds.FillEllipse(anchorX, centerY, glowR, glowR * 1.4f, glowBrush);
            }

            // 5. ライブ／再生ピンヘッドライン
            ds.DrawLine(anchorX, RulerHeight, anchorX, plotTop + plotH + 2.0f, pinColor, 2.0f);
            ds.FillCircle(anchorX, RulerHeight, 4.2f, pinColor);
            ds.FillCircle(anchorX, RulerHeight, 1.8f, Color.FromArgb(255, 255, 255, 255));
        }

        #endregion

        #region エディターモード（ピンチ拡大縮小・パン対応トリミング＆切り出し編集）

        private void GetEditorViewWindow(double totalSec, out double viewStart, out double viewSpan)
        {
            if (totalSec <= 0.001)
            {
                viewStart = 0.0;
                viewSpan = 1.0;
                return;
            }
            double maxZoom = Math.Clamp(totalSec / 1.5, 1.0, MaxEditorZoom);
            _editorZoom = Math.Clamp(_editorZoom, 1.0, maxZoom);
            viewSpan = totalSec / _editorZoom;
            _editorViewStartSec = Math.Clamp(_editorViewStartSec, 0.0, Math.Max(0.0, totalSec - viewSpan));
            viewStart = _editorViewStartSec;
        }

        private static float TimeToEditorX(double sec, float plotX, float plotW, double viewStart, double viewSpan)
        {
            return plotX + (float)(((sec - viewStart) / Math.Max(0.001, viewSpan)) * plotW);
        }

        private static double EditorXToTime(double x, float plotX, float plotW, double viewStart, double viewSpan, double totalSec)
        {
            double r = (x - plotX) / Math.Max(1.0, plotW);
            return Math.Clamp(viewStart + r * viewSpan, 0.0, totalSec);
        }

        private void ApplyEditorZoomAtX(double targetZoom, double anchorCanvasX)
        {
            double totalSec = _bufferedDuration.TotalSeconds;
            if (totalSec <= 0.2) return;

            float plotX = EditorPadX;
            float plotW = Math.Max(20.0f, (float)ActualWidth - EditorPadX * 2);
            GetEditorViewWindow(totalSec, out double oldViewStart, out double oldViewSpan);

            double anchorRatio = Math.Clamp((anchorCanvasX - plotX) / plotW, 0.0, 1.0);
            double anchorTime = oldViewStart + anchorRatio * oldViewSpan;

            double maxZoom = Math.Clamp(totalSec / 1.5, 1.0, MaxEditorZoom);
            double clampedZoom = Math.Clamp(targetZoom, 1.0, maxZoom);
            double newViewSpan = totalSec / clampedZoom;
            double newViewStart = Math.Clamp(anchorTime - anchorRatio * newViewSpan, 0.0, Math.Max(0.0, totalSec - newViewSpan));

            bool zoomChanged = Math.Abs(clampedZoom - _editorZoom) > 0.001;
            _editorZoom = clampedZoom;
            _editorViewStartSec = newViewStart;

            if (zoomChanged)
            {
                EditorZoomChanged?.Invoke(_editorZoom);
            }
            RequestRender();
        }

        private void DrawEditorMode(CanvasDrawingSession ds, float w, float h)
        {
            float plotX = EditorPadX;
            float plotW = w - EditorPadX * 2;
            float plotTop = RulerHeight + 8.0f;
            bool showMiniScroll = _editorZoom > 1.02;
            float bottomReserve = showMiniScroll ? PaddingBottom + 8.0f : PaddingBottom;
            float plotH = h - plotTop - bottomReserve;
            float centerY = plotTop + plotH * 0.5f;
            double totalSec = Math.Max(0.0, _bufferedDuration.TotalSeconds);

            GetEditorViewWindow(totalSec, out double viewStart, out double viewSpan);
            double viewEnd = viewStart + viewSpan;

            Color rulerTickColor = _isDarkTheme ? Color.FromArgb(0x32, 255, 255, 255) : Color.FromArgb(0x2A, 0, 0, 0);
            Color rulerTextColor = _isDarkTheme ? Color.FromArgb(0x8A, 225, 228, 236) : Color.FromArgb(0x8A, 60, 64, 74);
            Color dimMaskColor = _isDarkTheme ? Color.FromArgb(0x78, 8, 9, 12) : Color.FromArgb(0x45, 220, 224, 232);
            Color inactiveBarColor = _isDarkTheme ? Color.FromArgb(0x40, 185, 192, 208) : Color.FromArgb(0x4A, 115, 122, 138);
            Color activeBarColor = ResolveThemeAccentColor();
            Color selectionBandFill = WithAlpha(activeBarColor, _isDarkTheme ? (byte)0x28 : (byte)0x1C);
            Color handleColor = activeBarColor;
            Color playheadColor = _isDarkTheme ? Color.FromArgb(0xF0, 255, 255, 255) : Color.FromArgb(0xF0, 0x18, 0x18, 0x1B);

            // 1. ズーム連動タイムルーラー（viewStart → viewEnd）
            DrawEditorTimeRuler(ds, plotX, plotW, viewStart, viewSpan, rulerTickColor, rulerTextColor);

            if (totalSec <= 0.1 || _peaks.Length == 0) return;

            double headFromStartSec = Math.Clamp(totalSec - _displayHeadFromEndSec, 0.0, totalSec);

            float rawSelLeftX = TimeToEditorX(_selectionStartFromStartSec, plotX, plotW, viewStart, viewSpan);
            float rawSelRightX = TimeToEditorX(_selectionEndFromStartSec, plotX, plotW, viewStart, viewSpan);
            float plotRight = plotX + plotW;
            float visSelLeftX = Math.Clamp(rawSelLeftX, plotX, plotRight);
            float visSelRightX = Math.Clamp(rawSelRightX, plotX, plotRight);
            bool hasVisibleSelection = rawSelRightX > plotX && rawSelLeftX < plotRight;

            // 2. 選択範囲のハイライト帯
            if (hasVisibleSelection)
            {
                float selW = Math.Max(2.0f, visSelRightX - visSelLeftX);
                ds.FillRoundedRectangle(visSelLeftX, plotTop, selW, plotH, 6.0f, 6.0f, selectionBandFill);
            }

            // 3. 表示範囲内の波形バー（ズーム時は 0.1秒バケットを高解像度描画）
            int barCount = Math.Clamp((int)(plotW / 4.2f), 50, 220);
            float step = plotW / barCount;
            float barW = Math.Clamp(step * 0.55f, 2.0f, 2.8f);
            float maxHalfH = plotH * 0.42f;

            int firstVisIdx = Math.Clamp((int)Math.Floor((viewStart / totalSec) * (_peaks.Length - 1)), 0, _peaks.Length - 1);
            int lastVisIdx = Math.Clamp((int)Math.Ceiling((viewEnd / totalSec) * (_peaks.Length - 1)), firstVisIdx, _peaks.Length - 1);
            ComputeVisibleRange(firstVisIdx, lastVisIdx, out float visMin, out float visRange);

            for (int i = 0; i < barCount; i++)
            {
                double t = viewStart + ((i + 0.5) / barCount) * viewSpan;
                int idx = Math.Clamp((int)((t / totalSec) * (_peaks.Length - 1)), 0, _peaks.Length - 1);
                float halfH = ComputeShapedHalfHeight(_peaks[idx], visMin, visRange, maxHalfH);
                float bx = plotX + i * step + (step - barW) * 0.5f;
                bool inside = t >= _selectionStartFromStartSec && t <= _selectionEndFromStartSec;
                ds.FillRoundedRectangle(bx, centerY - halfH, barW, halfH * 2.0f, barW * 0.5f, barW * 0.5f, inside ? activeBarColor : inactiveBarColor);
            }

            // 4. 選択範囲外を暗くマスクし、切り出し区間をくっきり際立たせる
            if (!hasVisibleSelection)
            {
                ds.FillRoundedRectangle(plotX, plotTop, plotW, plotH, 6.0f, 6.0f, dimMaskColor);
            }
            else
            {
                if (visSelLeftX > plotX)
                {
                    ds.FillRoundedRectangle(plotX, plotTop, visSelLeftX - plotX, plotH, 6.0f, 6.0f, dimMaskColor);
                }
                if (visSelRightX < plotRight)
                {
                    ds.FillRoundedRectangle(visSelRightX, plotTop, plotRight - visSelRightX, plotH, 6.0f, 6.0f, dimMaskColor);
                }

                // 5. 選択枠の上下ライン
                ds.DrawLine(visSelLeftX, plotTop, visSelRightX, plotTop, handleColor, 2.2f);
                ds.DrawLine(visSelLeftX, plotTop + plotH, visSelRightX, plotTop + plotH, handleColor, 2.2f);
            }

            // 6. 再生ヘッド（表示範囲内のときのみ描画）
            if (headFromStartSec >= viewStart - 0.05 && headFromStartSec <= viewEnd + 0.05)
            {
                float headX = Math.Clamp(TimeToEditorX(headFromStartSec, plotX, plotW, viewStart, viewSpan), plotX, plotRight);
                ds.DrawLine(headX, plotTop - 4.0f, headX, plotTop + plotH + 2.0f, playheadColor, 1.8f);
                ds.FillCircle(headX, plotTop - 4.0f, 3.8f, playheadColor);
            }

            // 7. 大きな左右トリミングハンドル（表示範囲内にある場合のみ描画）
            bool leftHandleVisible = rawSelLeftX >= plotX - 10.0f && rawSelLeftX <= plotRight + 10.0f;
            bool rightHandleVisible = rawSelRightX >= plotX - 10.0f && rawSelRightX <= plotRight + 10.0f;
            if (leftHandleVisible)
            {
                DrawEditorHandle(ds, Math.Clamp(rawSelLeftX, plotX, plotRight), plotTop, plotH, handleColor, _dragMode == DragMode.EditorTrimStart);
            }
            if (rightHandleVisible)
            {
                DrawEditorHandle(ds, Math.Clamp(rawSelRightX, plotX, plotRight), plotTop, plotH, handleColor, _dragMode == DragMode.EditorTrimEnd);
            }

            // 8. ハンドル操作中の浮遊時刻チップ
            if (_dragMode == DragMode.EditorTrimStart && leftHandleVisible)
            {
                DrawFloatingTimeChip(ds, Math.Clamp(rawSelLeftX, plotX, plotRight), plotTop + 4.0f, w, FormatEditorTime(_selectionStartFromStartSec, viewSpan));
            }
            else if (_dragMode == DragMode.EditorTrimEnd && rightHandleVisible)
            {
                DrawFloatingTimeChip(ds, Math.Clamp(rawSelRightX, plotX, plotRight), plotTop + 4.0f, w, FormatEditorTime(_selectionEndFromStartSec, viewSpan));
            }

            // 9. 拡大中のミニスクロールインジケーター
            if (showMiniScroll)
            {
                float barY = h - 7.0f;
                Color trackColor = _isDarkTheme ? Color.FromArgb(0x22, 255, 255, 255) : Color.FromArgb(0x20, 0, 0, 0);
                Color thumbColor = WithAlpha(activeBarColor, 0x88);
                ds.FillRoundedRectangle(plotX, barY, plotW, 4.0f, 2.0f, 2.0f, trackColor);
                float thumbX = plotX + (float)((viewStart / totalSec) * plotW);
                float thumbW = Math.Max(24.0f, (float)((viewSpan / totalSec) * plotW));
                ds.FillRoundedRectangle(Math.Min(thumbX, plotRight - thumbW), barY, thumbW, 4.0f, 2.0f, 2.0f, thumbColor);
            }
        }

        private void DrawEditorTimeRuler(CanvasDrawingSession ds, float plotX, float plotW, double viewStart, double viewSpan, Color tickColor, Color textColor)
        {
            const int segments = 4;
            const int sub = 5;
            int totalTicks = segments * sub;
            ds.DrawLine(plotX, RulerHeight, plotX + plotW, RulerHeight, tickColor, 1.0f);

            for (int i = 0; i <= totalTicks; i++)
            {
                float r = (float)i / totalTicks;
                float x = plotX + r * plotW;
                bool major = (i % sub == 0);
                ds.DrawLine(x, RulerHeight - (major ? 7.0f : 3.5f), x, RulerHeight, tickColor, major ? 1.2f : 1.0f);

                if (major && viewSpan >= 0.5)
                {
                    float labelX = Math.Clamp(x, plotX + 20.0f, plotX + plotW - 20.0f);
                    ds.DrawText(FormatEditorTime(viewStart + viewSpan * r, viewSpan), labelX, 7.0f, textColor, _rulerTextFormat);
                }
            }
        }

        private static string FormatEditorTime(double sec, double viewSpan)
        {
            double clamped = Math.Max(0.0, sec);
            if (viewSpan < 15.0)
            {
                int mins = (int)(clamped / 60.0);
                double rem = clamped - mins * 60.0;
                return $"{mins:00}:{rem:00.0}";
            }
            return FormatMmSs(clamped);
        }

        private static void DrawEditorHandle(CanvasDrawingSession ds, float x, float top, float height, Color color, bool isActive)
        {
            float w = isActive ? 14.0f : 12.0f;
            float h = isActive ? height + 4.0f : height;
            float y = top - (h - height) * 0.5f;
            ds.FillRoundedRectangle(x - w * 0.5f, y, w, h, 5.0f, 5.0f, color);
            float gripHalf = Math.Min(16.0f, h * 0.22f);
            float cy = y + h * 0.5f;
            ds.DrawLine(x - 1.5f, cy - gripHalf, x - 1.5f, cy + gripHalf, Color.FromArgb(230, 255, 255, 255), 1.3f);
            ds.DrawLine(x + 1.5f, cy - gripHalf, x + 1.5f, cy + gripHalf, Color.FromArgb(230, 255, 255, 255), 1.3f);
        }

        #endregion

        #region 共通ヘルパー・入力処理

        private void ComputeVisibleRange(int firstIdx, int lastIdx, out float visMin, out float visRange)
        {
            float max = 0.08f;
            float min = 1.0f;
            for (int i = firstIdx; i <= lastIdx; i++)
            {
                float v = _peaks[i];
                if (v > max) max = v;
                if (v < min) min = v;
            }
            visMin = min;
            visRange = Math.Max(0.06f, max - min * 0.55f);
        }

        private static float ComputeShapedHalfHeight(float raw, float visMin, float visRange, float maxHalfH)
        {
            float localNorm = Math.Clamp((raw - visMin * 0.55f) / visRange, 0.0f, 1.0f);
            float shaped = MathF.Pow(localNorm, 1.35f) * 0.58f + MathF.Pow(Math.Clamp(raw * 1.45f, 0.0f, 1.0f), 1.15f) * 0.42f;
            if (raw < 0.008f) shaped *= raw / 0.008f;
            return Math.Max(2.0f, Math.Clamp(shaped, 0.0f, 0.96f) * maxHalfH);
        }

        private void DrawScrollingTimeRuler(CanvasDrawingSession ds, float w, float anchorX, double headFromStartSec, Color tickColor, Color textColor)
        {
            ds.DrawLine(0, RulerHeight, w, RulerHeight, tickColor, 1.0f);
            double leftSec = headFromStartSec - (anchorX / PixelsPerSecond);
            double rightSec = headFromStartSec + ((w - anchorX) / PixelsPerSecond);
            int firstSec = (int)Math.Floor(leftSec);
            int lastSec = (int)Math.Ceiling(rightSec);

            for (int sec = firstSec; sec <= lastSec; sec++)
            {
                if (sec < 0) continue;
                float x = anchorX + (float)((sec - headFromStartSec) * PixelsPerSecond);
                if (x < -20 || x > w + 20) continue;
                bool major = (sec % 5 == 0);
                ds.DrawLine(x, RulerHeight - (major ? 7.0f : 3.5f), x, RulerHeight, tickColor, major ? 1.2f : 1.0f);
                if (major)
                {
                    ds.DrawText(FormatMmSs(sec), x, 7.0f, textColor, _rulerTextFormat);
                }
            }
        }

        private void DrawFloatingTimeChip(CanvasDrawingSession ds, float anchorX, float topY, float canvasWidth, string text)
        {
            const float chipW = 58.0f;
            const float chipH = 22.0f;
            float cx = Math.Clamp(anchorX, chipW * 0.5f + 6.0f, canvasWidth - chipW * 0.5f - 6.0f);
            Color chipBg = WithAlpha(ResolveThemeAccentColor(), 0xF2);
            Color chipFg = ResolveThemeOnPrimaryColor();
            ds.FillRoundedRectangle(cx - chipW * 0.5f, topY, chipW, chipH, 11.0f, 11.0f, chipBg);
            ds.DrawText(text, cx, topY + chipH * 0.5f, chipFg, _chipTextFormat);
        }

        private static Color ResolveThemeAccentColor()
        {
            if (Application.Current?.Resources.TryGetValue("FluentPrimaryBrush", out var res) == true
                && res is SolidColorBrush brush)
            {
                return brush.Color;
            }
            return Color.FromArgb(0xFF, 0xE1, 0x1D, 0x48);
        }

        private static Color ResolveThemeOnPrimaryColor()
        {
            if (Application.Current?.Resources.TryGetValue("FluentOnPrimaryBrush", out var res) == true
                && res is SolidColorBrush brush)
            {
                return brush.Color;
            }
            return Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
        }

        private static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

        private static string FormatMmSs(double sec)
        {
            int s = Math.Max(0, (int)Math.Floor(sec));
            return $"{s / 60:00}:{s % 60:00}";
        }

        private void OnManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            if (!_isEditorMode || _bufferedDuration.TotalSeconds <= 0.2) return;

            // タッチ／タッチパッドのピンチイン・ピンチアウトによる拡大縮小
            if (Math.Abs(e.Delta.Scale - 1.0f) > 0.001f)
            {
                ApplyEditorZoomAtX(_editorZoom * e.Delta.Scale, e.Position.X);
                e.Handled = true;
                return;
            }

            // 拡大中の 2 本指横スワイプによるパン
            if (_editorZoom > 1.02 && _dragMode == DragMode.None && Math.Abs(e.Delta.Translation.X) > 0.2f)
            {
                double totalSec = _bufferedDuration.TotalSeconds;
                float plotW = Math.Max(20.0f, (float)ActualWidth - EditorPadX * 2);
                GetEditorViewWindow(totalSec, out double viewStart, out double viewSpan);
                double deltaSec = -(e.Delta.Translation.X / plotW) * viewSpan;
                _editorViewStartSec = Math.Clamp(viewStart + deltaSec, 0.0, Math.Max(0.0, totalSec - viewSpan));
                RequestRender();
                e.Handled = true;
            }
        }

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var pt = e.GetCurrentPoint(this);
            if (!pt.Properties.IsLeftButtonPressed) return;

            double x = pt.Position.X;
            double totalSec = _bufferedDuration.TotalSeconds;
            _dragStartX = x;
            _dragInitialHeadFromEndSec = _displayHeadFromEndSec;
            _dragInitialSelStartSec = Math.Clamp(_selectionStartFromStartSec, 0.0, totalSec);
            _dragInitialSelEndSec = Math.Clamp(_selectionEndFromStartSec, _dragInitialSelStartSec, totalSec);

            if (_isEditorMode && totalSec > 0.2)
            {
                float plotX = EditorPadX;
                float plotW = Math.Max(20.0f, (float)ActualWidth - EditorPadX * 2);
                GetEditorViewWindow(totalSec, out double viewStart, out double viewSpan);

                double selLeftX = TimeToEditorX(_dragInitialSelStartSec, plotX, plotW, viewStart, viewSpan);
                double selRightX = TimeToEditorX(_dragInitialSelEndSec, plotX, plotW, viewStart, viewSpan);

                double distL = Math.Abs(x - selLeftX);
                double distR = Math.Abs(x - selRightX);

                if (distL <= HandleHitRadius && distL <= distR)
                {
                    _dragMode = DragMode.EditorTrimStart;
                }
                else if (distR <= HandleHitRadius)
                {
                    _dragMode = DragMode.EditorTrimEnd;
                }
                else if (x > selLeftX && x < selRightX && pt.Position.Y < RulerHeight + 28.0f)
                {
                    // 上部バー付近をドラッグすると範囲丸ごとスライド
                    _dragMode = DragMode.EditorMoveBand;
                }
                else
                {
                    // 波形上クリック＆ドラッグで再生ヘッドを直感シーク
                    _dragMode = DragMode.EditorSeekHead;
                    UpdateEditorSeekFromX(x, plotX, plotW, viewStart, viewSpan, totalSec);
                }
            }
            else
            {
                _dragMode = DragMode.ScrubPreview;
            }

            CapturePointer(e.Pointer);
            RequestRender();
            e.Handled = true;
        }

        private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_dragMode == DragMode.None) return;

            double x = e.GetCurrentPoint(this).Position.X;
            double totalSec = Math.Max(0.0, _bufferedDuration.TotalSeconds);

            if (_dragMode == DragMode.ScrubPreview)
            {
                double dx = x - _dragStartX;
                double nextFromEnd = Math.Clamp(_dragInitialHeadFromEndSec + (dx / PixelsPerSecond), 0.0, totalSec);
                _displayHeadFromEndSec = nextFromEnd;
                _targetHeadFromEndSec = nextFromEnd;
                HeadScrubbedFromEnd?.Invoke(nextFromEnd);
            }
            else if (totalSec > 0.2)
            {
                float plotX = EditorPadX;
                float plotW = Math.Max(20.0f, (float)ActualWidth - EditorPadX * 2);
                GetEditorViewWindow(totalSec, out double viewStart, out double viewSpan);

                if (_dragMode == DragMode.EditorTrimStart)
                {
                    double t = EditorXToTime(x, plotX, plotW, viewStart, viewSpan, totalSec);
                    double newStart = Math.Clamp(t, 0.0, Math.Max(0.0, _selectionEndFromStartSec - MinTrimSpanSec));
                    _selectionStartFromStartSec = newStart;
                    _displayHeadFromEndSec = Math.Max(0.0, totalSec - newStart);
                    _targetHeadFromEndSec = _displayHeadFromEndSec;
                    EditorTrimChangedFromStart?.Invoke(_selectionStartFromStartSec, _selectionEndFromStartSec);
                }
                else if (_dragMode == DragMode.EditorTrimEnd)
                {
                    double t = EditorXToTime(x, plotX, plotW, viewStart, viewSpan, totalSec);
                    double newEnd = Math.Clamp(t, Math.Min(totalSec, _selectionStartFromStartSec + MinTrimSpanSec), totalSec);
                    _selectionEndFromStartSec = newEnd;
                    _displayHeadFromEndSec = Math.Max(0.0, totalSec - newEnd);
                    _targetHeadFromEndSec = _displayHeadFromEndSec;
                    EditorTrimChangedFromStart?.Invoke(_selectionStartFromStartSec, _selectionEndFromStartSec);
                }
                else if (_dragMode == DragMode.EditorMoveBand)
                {
                    double dx = x - _dragStartX;
                    double deltaSec = (dx / plotW) * viewSpan;
                    double span = _dragInitialSelEndSec - _dragInitialSelStartSec;
                    double newStart = Math.Clamp(_dragInitialSelStartSec + deltaSec, 0.0, Math.Max(0.0, totalSec - span));
                    _selectionStartFromStartSec = newStart;
                    _selectionEndFromStartSec = Math.Min(totalSec, newStart + span);
                    _displayHeadFromEndSec = Math.Max(0.0, totalSec - newStart);
                    _targetHeadFromEndSec = _displayHeadFromEndSec;
                    EditorTrimChangedFromStart?.Invoke(_selectionStartFromStartSec, _selectionEndFromStartSec);
                }
                else if (_dragMode == DragMode.EditorSeekHead)
                {
                    UpdateEditorSeekFromX(x, plotX, plotW, viewStart, viewSpan, totalSec);
                }
            }

            RequestRender();
            e.Handled = true;
        }

        private void UpdateEditorSeekFromX(double x, float plotX, float plotW, double viewStart, double viewSpan, double totalSec)
        {
            double t = EditorXToTime(x, plotX, plotW, viewStart, viewSpan, totalSec);
            double fromEnd = Math.Clamp(totalSec - t, 0.0, totalSec);
            _displayHeadFromEndSec = fromEnd;
            _targetHeadFromEndSec = fromEnd;
            HeadScrubbedFromEnd?.Invoke(fromEnd);
        }

        private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_dragMode == DragMode.None) return;
            _dragMode = DragMode.None;
            ReleasePointerCapture(e.Pointer);
            RequestRender();
            e.Handled = true;
        }

        private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            _dragMode = DragMode.None;
            RequestRender();
        }

        private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            var pt = e.GetCurrentPoint(this);
            int delta = pt.Properties.MouseWheelDelta;

            if (_isEditorMode && _bufferedDuration.TotalSeconds > 0.2)
            {
                // Ctrl + ホイール（プレシジョンタッチパッドのピンチイン・ピンチアウト含む）で拡大・縮小
                var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
                bool isCtrl = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
                if (isCtrl)
                {
                    double factor = delta > 0 ? 1.22 : (1.0 / 1.22);
                    ApplyEditorZoomAtX(_editorZoom * factor, pt.Position.X);
                    e.Handled = true;
                    return;
                }

                // 拡大中または横ホイール時は表示領域を左右パン
                if (_editorZoom > 1.02 || pt.Properties.IsHorizontalMouseWheel)
                {
                    double totalSec = _bufferedDuration.TotalSeconds;
                    GetEditorViewWindow(totalSec, out double viewStart, out double viewSpan);
                    double panStep = viewSpan * 0.14;
                    double dir = pt.Properties.IsHorizontalMouseWheel ? (delta > 0 ? 1.0 : -1.0) : (delta > 0 ? -1.0 : 1.0);
                    _editorViewStartSec = Math.Clamp(viewStart + dir * panStep, 0.0, Math.Max(0.0, totalSec - viewSpan));
                    RequestRender();
                    e.Handled = true;
                    return;
                }
            }

            double stepSec = delta > 0 ? 2.0 : -2.0;
            double nextFromEnd = Math.Clamp(_displayHeadFromEndSec + stepSec, 0.0, Math.Max(0.0, _bufferedDuration.TotalSeconds));
            _displayHeadFromEndSec = nextFromEnd;
            _targetHeadFromEndSec = nextFromEnd;
            HeadScrubbedFromEnd?.Invoke(nextFromEnd);
            RequestRender();
            e.Handled = true;
        }

        #endregion
    }
}
