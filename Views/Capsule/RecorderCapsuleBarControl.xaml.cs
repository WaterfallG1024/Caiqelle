using Caiqelle.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System;
using Windows.Foundation;
using Windows.UI;

namespace Caiqelle.Views.Capsule
{
    /// <summary>
    /// CaiqelleBar 本体用のレコーダー専用コントロール（リアルタイム波形＋停止ボタン）。
    /// 上下配置時は横型（ScaleY）、左右配置時は縦型（ScaleX）へ切り替える。
    /// </summary>
    public sealed partial class RecorderCapsuleBarControl : UserControl
    {
        private const int BarCount = 16;
        private const double BaseBarLength = 26.0;
        private const double MinBarScale = 0.16;

        private readonly AudioRewindViewModel _viewModel;
        private readonly Rectangle[] _barsH = new Rectangle[BarCount];
        private readonly ScaleTransform[] _scalesH = new ScaleTransform[BarCount];
        private readonly Rectangle[] _barsV = new Rectangle[BarCount];
        private readonly ScaleTransform[] _scalesV = new ScaleTransform[BarCount];
        private readonly double[] _smoothedLevels = new double[BarCount];
        private readonly DispatcherQueueTimer _waveTimer;
        private bool _isVertical;

        private static readonly SolidColorBrush RecordingDotBrush = new(Color.FromArgb(255, 255, 69, 58));
        private static readonly SolidColorBrush PausedDotBrush = new(Color.FromArgb(255, 255, 159, 10));
        private static readonly SolidColorBrush FallbackActiveBarBrush = new(Color.FromArgb(235, 255, 255, 255));
        private static readonly SolidColorBrush FallbackPausedBarBrush = new(Color.FromArgb(140, 255, 255, 255));

        private static Brush ResolveBarBrush(bool isPaused)
        {
            string key = isPaused ? "CapsuleTextTertiaryBrush" : "CapsuleTextPrimaryBrush";
            if (Application.Current?.Resources.TryGetValue(key, out var obj) == true && obj is Brush brush)
            {
                return brush;
            }
            return isPaused ? FallbackPausedBarBrush : FallbackActiveBarBrush;
        }

        private static Brush ActiveBarBrush => ResolveBarBrush(false);
        private static Brush PausedBarBrush => ResolveBarBrush(true);

        public event Action? WaveAreaClicked;
        public event Action? StopClicked;

        public RecorderCapsuleBarControl(AudioRewindViewModel viewModel)
        {
            _viewModel = viewModel;
            this.InitializeComponent();

            for (int i = 0; i < BarCount; i++)
            {
                var scaleH = new ScaleTransform { ScaleX = 1.0, ScaleY = MinBarScale };
                var rectH = new Rectangle
                {
                    Width = 3,
                    Height = BaseBarLength,
                    RadiusX = 1.5,
                    RadiusY = 1.5,
                    Fill = ActiveBarBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = scaleH
                };
                _barsH[i] = rectH;
                _scalesH[i] = scaleH;
                WaveformBarsPanelH.Children.Add(rectH);

                var scaleV = new ScaleTransform { ScaleX = MinBarScale, ScaleY = 1.0 };
                var rectV = new Rectangle
                {
                    Width = BaseBarLength,
                    Height = 3,
                    RadiusX = 1.5,
                    RadiusY = 1.5,
                    Fill = ActiveBarBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = scaleV
                };
                _barsV[i] = rectV;
                _scalesV[i] = scaleV;
                WaveformBarsPanelV.Children.Add(rectV);
            }

            _waveTimer = DispatcherQueue.CreateTimer();
            _waveTimer.Interval = TimeSpan.FromMilliseconds(50);
            _waveTimer.Tick += OnWaveTimerTick;

            this.Loaded += (_, _) => _waveTimer.Start();
            this.Unloaded += (_, _) => _waveTimer.Stop();
        }

        public void SetOrientation(bool isVertical)
        {
            _isVertical = isVertical;
            HorizontalLayoutRoot.Visibility = isVertical ? Visibility.Collapsed : Visibility.Visible;
            VerticalLayoutRoot.Visibility = isVertical ? Visibility.Visible : Visibility.Collapsed;
        }

        public void StartAnimation()
        {
            if (!_waveTimer.IsRunning)
            {
                _waveTimer.Start();
            }
        }

        public void StopAnimation()
        {
            if (_waveTimer.IsRunning)
            {
                _waveTimer.Stop();
            }
        }

        private void OnWaveTimerTick(DispatcherQueueTimer sender, object args)
        {
            bool isRecording = _viewModel.IsRecorderRecording;
            bool showStop = isRecording && _viewModel.HasSavableRecordingData;
            Visibility stopVis = showStop ? Visibility.Visible : Visibility.Collapsed;
            if (StopButtonH.Visibility != stopVis) StopButtonH.Visibility = stopVis;
            if (StopButtonV.Visibility != stopVis) StopButtonV.Visibility = stopVis;

            bool isPaused = _viewModel.IsRecorderPaused;
            var dotBrush = isPaused ? PausedDotBrush : RecordingDotBrush;
            var barBrush = isPaused ? PausedBarBrush : ActiveBarBrush;

            RecDotH.Fill = dotBrush;
            RecDotV.Fill = dotBrush;

            float[] peaks = isPaused
                ? Array.Empty<float>()
                : _viewModel.GetRecentWaveformPeaks(BarCount);

            for (int i = 0; i < BarCount; i++)
            {
                double target = 0.0;
                if (peaks.Length > 0)
                {
                    int idx = Math.Min(peaks.Length - 1, (int)((double)i / BarCount * peaks.Length));
                    target = Math.Clamp(peaks[idx] * 2.2, 0.0, 1.0);
                }

                double prev = _smoothedLevels[i];
                double next = target > prev
                    ? prev + (target - prev) * 0.55
                    : prev + (target - prev) * 0.28;
                _smoothedLevels[i] = next;

                double scaleVal = MinBarScale + (1.0 - MinBarScale) * next;
                if (_isVertical)
                {
                    _scalesV[i].ScaleX = scaleVal;
                    _barsV[i].Fill = barBrush;
                }
                else
                {
                    _scalesH[i].ScaleY = scaleVal;
                    _barsH[i].Fill = barBrush;
                }
            }
        }

        private void WaveAreaGrid_Tapped(object sender, TappedRoutedEventArgs e)
        {
            WaveAreaClicked?.Invoke();
        }

        private void StopButton_Click(object sender, RoutedEventArgs e)
        {
            StopClicked?.Invoke();
        }
    }
}
