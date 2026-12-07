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

            PointerPressed += OnPointerPressed;
            PointerMoved += OnPointerMoved;
            PointerReleased += OnPointerReleased;
            PointerCaptureLost += OnPointerCaptureLost;
            PointerWheelChanged += OnPointerWheelChanged;
            SizeChanged += (_, _) => RequestRender();
            Unloaded += (_, _) => StopAnimation();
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
            bool changed = peaks.Length != _peaks.Length
                || Math.Abs(bufferedDuration.TotalSeconds - _bufferedDuration.TotalSeconds) > 0.001
                || _isRecordingActive != isRecordingActive
                || _isPlaying != isPlaying
                || _isEditorMode != isEditorMode;

            _peaks = peaks ?? Array.Empty<float>();
            _bufferedDuration = bufferedDuration;
            _isRecordingActive = isRecordingActive;
            _isPlaying = isPlaying;
            _isEditorMode = isEditorMode;

            if (_dragMode != DragMode.EditorTrimStart && _dragMode != DragMode.EditorTrimEnd && _dragMode != DragMode.EditorMoveBand)
            {
                _selectionStartFromStartSec = Math.Max(0.0, selectionStartFromStartSec);
                _selectionEndFromStartSec = Math.Max(_selectionStartFromStartSec, selectionEndFromStartSec);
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
                if (!_isPlaying && Math.Abs(_targetHeadFromEndSec - _displayHeadFromEndSec) > 0.5)
                {
                    _displayHeadFromEndSec = _targetHeadFromEndSec;
                    _needsRender = true;
                }
            }

            if (!_isAnimating && _needsRender)
            {
                _canvas.Invalidate();
            }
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
                // 静止状態では不要な GPU 再描画をスキップ（省電力最適化）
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
            Color barColor = _isDarkTheme ? Color.FromArgb(0xFF, 0xFF, 0x3B, 0x62) : Color.FromArgb(0xFF, 0xBE, 0x12, 0x3C);
            Color futureBarColor = _isDarkTheme ? Color.FromArgb(0x48, 185, 192, 208) : Color.FromArgb(0x52, 115, 122, 138);
            Color pinColor = Color.FromArgb(0xFF, 0xE1, 0x1D, 0x48);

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
                _glowStops[0] = new CanvasGradientStop { Position = 0.0f, Color = Color.FromArgb((byte)(80 * pulse), 0xE1, 0x1D, 0x48) };
                _glowStops[1] = new CanvasGradientStop { Position = 1.0f, Color = Color.FromArgb(0, 0xE1, 0x1D, 0x48) };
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

        #region エディターモード（全体俯瞰トリミング＆切り出し編集）

        private void DrawEditorMode(CanvasDrawingSession ds, float w, float h)
        {
            float plotX = EditorPadX;
            float plotW = w - EditorPadX * 2;
            float plotTop = RulerHeight + 8.0f;
            float plotH = h - plotTop - PaddingBottom;
            float centerY = plotTop + plotH * 0.5f;
            double totalSec = Math.Max(0.0, _bufferedDuration.TotalSeconds);

            Color rulerTickColor = _isDarkTheme ? Color.FromArgb(0x32, 255, 255, 255) : Color.FromArgb(0x2A, 0, 0, 0);
            Color rulerTextColor = _isDarkTheme ? Color.FromArgb(0x8A, 225, 228, 236) : Color.FromArgb(0x8A, 60, 64, 74);
            Color dimMaskColor = _isDarkTheme ? Color.FromArgb(0x78, 8, 9, 12) : Color.FromArgb(0x45, 220, 224, 232);
            Color inactiveBarColor = _isDarkTheme ? Color.FromArgb(0x40, 185, 192, 208) : Color.FromArgb(0x4A, 115, 122, 138);
            Color activeBarColor = _isDarkTheme ? Color.FromArgb(0xFF, 0xFF, 0x3B, 0x62) : Color.FromArgb(0xFF, 0xBE, 0x12, 0x3C);
            Color selectionBandFill = _isDarkTheme ? Color.FromArgb(0x28, 0xE1, 0x1D, 0x48) : Color.FromArgb(0x1C, 0xE1, 0x1D, 0x48);
            Color handleColor = Color.FromArgb(0xFF, 0xE1, 0x1D, 0x48);
            Color playheadColor = _isDarkTheme ? Color.FromArgb(0xF0, 255, 255, 255) : Color.FromArgb(0xF0, 0x18, 0x18, 0x1B);

            // 1. 全体タイムルーラー（00:00 → 末尾）
            DrawFullTimeRuler(ds, plotX, plotW, totalSec, rulerTickColor, rulerTextColor);

            if (totalSec <= 0.1 || _peaks.Length == 0) return;

            double startRatio = Math.Clamp(_selectionStartFromStartSec / totalSec, 0.0, 1.0);
            double endRatio = Math.Clamp(_selectionEndFromStartSec / totalSec, startRatio, 1.0);
            double headFromStartSec = Math.Clamp(totalSec - _displayHeadFromEndSec, 0.0, totalSec);
            double headRatio = Math.Clamp(headFromStartSec / totalSec, 0.0, 1.0);

            float selLeftX = plotX + (float)(startRatio * plotW);
            float selRightX = plotX + (float)(endRatio * plotW);
            float selW = Math.Max(4.0f, selRightX - selLeftX);

            // 2. 選択範囲のハイライト帯
            ds.FillRoundedRectangle(selLeftX, plotTop, selW, plotH, 6.0f, 6.0f, selectionBandFill);

            // 3. 全体波形バー（ダイナミックコントラスト補正付き）
            int barCount = Math.Clamp((int)(plotW / 4.2f), 50, 220);
            float step = plotW / barCount;
            float barW = Math.Clamp(step * 0.55f, 2.0f, 2.8f);
            float maxHalfH = plotH * 0.42f;

            ComputeVisibleRange(0, _peaks.Length - 1, out float visMin, out float visRange);

            for (int i = 0; i < barCount; i++)
            {
                double r = (i + 0.5) / barCount;
                int idx = Math.Clamp((int)(r * (_peaks.Length - 1)), 0, _peaks.Length - 1);
                float halfH = ComputeShapedHalfHeight(_peaks[idx], visMin, visRange, maxHalfH);
                float bx = plotX + i * step + (step - barW) * 0.5f;
                bool inside = r >= startRatio && r <= endRatio;
                ds.FillRoundedRectangle(bx, centerY - halfH, barW, halfH * 2.0f, barW * 0.5f, barW * 0.5f, inside ? activeBarColor : inactiveBarColor);
            }

            // 4. 選択範囲外を暗くマスクし、切り出し区間をくっきり際立たせる
            if (selLeftX > plotX)
            {
                ds.FillRoundedRectangle(plotX, plotTop, selLeftX - plotX, plotH, 6.0f, 6.0f, dimMaskColor);
            }
            if (selRightX < plotX + plotW)
            {
                ds.FillRoundedRectangle(selRightX, plotTop, (plotX + plotW) - selRightX, plotH, 6.0f, 6.0f, dimMaskColor);
            }

            // 5. 選択枠の上下ライン
            ds.DrawLine(selLeftX, plotTop, selRightX, plotTop, handleColor, 2.2f);
            ds.DrawLine(selLeftX, plotTop + plotH, selRightX, plotTop + plotH, handleColor, 2.2f);

            // 6. 再生ヘッド
            float headX = plotX + (float)(headRatio * plotW);
            ds.DrawLine(headX, plotTop - 4.0f, headX, plotTop + plotH + 2.0f, playheadColor, 1.8f);
            ds.FillCircle(headX, plotTop - 4.0f, 3.8f, playheadColor);

            // 7. 大きな左右トリミングハンドル（白グリップ線付き）
            DrawEditorHandle(ds, selLeftX, plotTop, plotH, handleColor, _dragMode == DragMode.EditorTrimStart);
            DrawEditorHandle(ds, selRightX, plotTop, plotH, handleColor, _dragMode == DragMode.EditorTrimEnd);

            // 8. ハンドル操作中の浮遊時刻チップ
            if (_dragMode == DragMode.EditorTrimStart)
            {
                DrawFloatingTimeChip(ds, selLeftX, plotTop + 4.0f, w, FormatMmSs(_selectionStartFromStartSec));
            }
            else if (_dragMode == DragMode.EditorTrimEnd)
            {
                DrawFloatingTimeChip(ds, selRightX, plotTop + 4.0f, w, FormatMmSs(_selectionEndFromStartSec));
            }
        }

        private void DrawFullTimeRuler(CanvasDrawingSession ds, float plotX, float plotW, double totalSec, Color tickColor, Color textColor)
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

                if (major && totalSec >= 1.0)
                {
                    float labelX = Math.Clamp(x, plotX + 18.0f, plotX + plotW - 18.0f);
                    ds.DrawText(FormatMmSs(totalSec * r), labelX, 7.0f, textColor, _rulerTextFormat);
                }
            }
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
            ds.FillRoundedRectangle(cx - chipW * 0.5f, topY, chipW, chipH, 11.0f, 11.0f, Color.FromArgb(0xF2, 0xE1, 0x1D, 0x48));
            ds.DrawText(text, cx, topY + chipH * 0.5f, Color.FromArgb(255, 255, 255, 255), _chipTextFormat);
        }

        private static string FormatMmSs(double sec)
        {
            int s = Math.Max(0, (int)Math.Floor(sec));
            return $"{s / 60:00}:{s % 60:00}";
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
                double selLeftX = plotX + (_dragInitialSelStartSec / totalSec) * plotW;
                double selRightX = plotX + (_dragInitialSelEndSec / totalSec) * plotW;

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
                    UpdateEditorSeekFromX(x, plotX, plotW, totalSec);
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

                if (_dragMode == DragMode.EditorTrimStart)
                {
                    double r = Math.Clamp((x - plotX) / plotW, 0.0, 1.0);
                    double newStart = Math.Clamp(totalSec * r, 0.0, Math.Max(0.0, _selectionEndFromStartSec - MinTrimSpanSec));
                    _selectionStartFromStartSec = newStart;
                    _displayHeadFromEndSec = Math.Max(0.0, totalSec - newStart);
                    _targetHeadFromEndSec = _displayHeadFromEndSec;
                    EditorTrimChangedFromStart?.Invoke(_selectionStartFromStartSec, _selectionEndFromStartSec);
                }
                else if (_dragMode == DragMode.EditorTrimEnd)
                {
                    double r = Math.Clamp((x - plotX) / plotW, 0.0, 1.0);
                    double newEnd = Math.Clamp(totalSec * r, Math.Min(totalSec, _selectionStartFromStartSec + MinTrimSpanSec), totalSec);
                    _selectionEndFromStartSec = newEnd;
                    _displayHeadFromEndSec = Math.Max(0.0, totalSec - newEnd);
                    _targetHeadFromEndSec = _displayHeadFromEndSec;
                    EditorTrimChangedFromStart?.Invoke(_selectionStartFromStartSec, _selectionEndFromStartSec);
                }
                else if (_dragMode == DragMode.EditorMoveBand)
                {
                    double dx = x - _dragStartX;
                    double deltaSec = (dx / plotW) * totalSec;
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
                    UpdateEditorSeekFromX(x, plotX, plotW, totalSec);
                }
            }

            RequestRender();
            e.Handled = true;
        }

        private void UpdateEditorSeekFromX(double x, float plotX, float plotW, double totalSec)
        {
            double r = Math.Clamp((x - plotX) / plotW, 0.0, 1.0);
            double fromEnd = Math.Clamp(totalSec * (1.0 - r), 0.0, totalSec);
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
            int delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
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
