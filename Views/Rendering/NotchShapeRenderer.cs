using Caiqelle.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System;
using Windows.Foundation;
using Windows.UI;

namespace Caiqelle.Views.Rendering
{
    /// <summary>
    /// ディスプレイベゼル一体型の凹カーブ（耳）付きノッチ形状、および中央配置用の角丸パネル形状を
    /// ゼロアロケーションの 3 次ベジェ曲線パスで描画するレンダラー
    /// </summary>
    public sealed class NotchShapeRenderer
    {
        // 90 度円弧の 3 次ベジェ近似係数: 4 * (sqrt(2) - 1) / 3
        private const double Kappa = 0.5522847498307936;

        private readonly Path _fillPath;
        private readonly Path _rimPath;
        private readonly Path _accentPath;

        private readonly PathGeometry _fillGeom;
        private readonly PathGeometry _rimGeom;
        private readonly PathGeometry _accentGeom;

        private readonly PathFigure _fillFigure;
        private readonly LineSegment _fillBezelLine;
        private readonly BezierSegment _fillEar1;
        private readonly LineSegment _fillSide1;
        private readonly BezierSegment _fillCorner1;
        private readonly LineSegment _fillInnerEdge;
        private readonly BezierSegment _fillCorner2;
        private readonly LineSegment _fillSide2;
        private readonly BezierSegment _fillEar2;

        private readonly PathFigure _rimFigure;
        private readonly BezierSegment _rimEar1;
        private readonly LineSegment _rimSide1;
        private readonly BezierSegment _rimCorner1;
        private readonly LineSegment _rimInnerEdge;
        private readonly BezierSegment _rimCorner2;
        private readonly LineSegment _rimSide2;
        private readonly BezierSegment _rimEar2;

        private readonly PathFigure _accentFigure;
        private readonly BezierSegment _accentEar1;
        private readonly LineSegment _accentSide1;
        private readonly BezierSegment _accentCorner1;
        private readonly LineSegment _accentInnerEdge;
        private readonly BezierSegment _accentCorner2;
        private readonly LineSegment _accentSide2;
        private readonly BezierSegment _accentEar2;

        private readonly LinearGradientBrush _fillBrush;
        private readonly LinearGradientBrush _rimBrush;
        private readonly SolidColorBrush _accentBrush;

        private readonly GradientStop _fillStop0;
        private readonly GradientStop _fillStop1;
        private readonly GradientStop _fillStop2;
        private readonly GradientStop _rimStop0;
        private readonly GradientStop _rimStop1;
        private readonly GradientStop _rimStop2;

        private bool _isDark = true;
        private QuickAccessWindowPosition _currentPosition = QuickAccessWindowPosition.Center;
        private bool _currentIsNotch = false;

        public Path AccentPath => _accentPath;

        public NotchShapeRenderer(Panel hostPanel)
        {
            _fillStop0 = new GradientStop { Offset = 0.0, Color = Color.FromArgb(0xFF, 0x05, 0x05, 0x07) };
            _fillStop1 = new GradientStop { Offset = 0.65, Color = Color.FromArgb(0xFC, 0x0E, 0x07, 0x0B) };
            _fillStop2 = new GradientStop { Offset = 1.0, Color = Color.FromArgb(0xF8, 0x24, 0x09, 0x11) };

            _fillBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0.0),
                EndPoint = new Point(0.5, 1.0)
            };
            _fillBrush.GradientStops.Add(_fillStop0);
            _fillBrush.GradientStops.Add(_fillStop1);
            _fillBrush.GradientStops.Add(_fillStop2);

            _rimStop0 = new GradientStop { Offset = 0.0, Color = Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF) };
            _rimStop1 = new GradientStop { Offset = 0.18, Color = Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF) };
            _rimStop2 = new GradientStop { Offset = 1.0, Color = Color.FromArgb(0x2C, 0xFF, 0xFF, 0xFF) };

            _rimBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0.0),
                EndPoint = new Point(0.5, 1.0)
            };
            _rimBrush.GradientStops.Add(_rimStop0);
            _rimBrush.GradientStops.Add(_rimStop1);
            _rimBrush.GradientStops.Add(_rimStop2);

            _accentBrush = new SolidColorBrush(Color.FromArgb(0x88, 0xDC, 0x14, 0x3C));

            // 塗りつぶし用クローズドシルエット
            _fillBezelLine = new LineSegment();
            _fillEar1 = new BezierSegment();
            _fillSide1 = new LineSegment();
            _fillCorner1 = new BezierSegment();
            _fillInnerEdge = new LineSegment();
            _fillCorner2 = new BezierSegment();
            _fillSide2 = new LineSegment();
            _fillEar2 = new BezierSegment();

            _fillFigure = new PathFigure { IsClosed = true, IsFilled = true };
            _fillFigure.Segments.Add(_fillBezelLine);
            _fillFigure.Segments.Add(_fillEar1);
            _fillFigure.Segments.Add(_fillSide1);
            _fillFigure.Segments.Add(_fillCorner1);
            _fillFigure.Segments.Add(_fillInnerEdge);
            _fillFigure.Segments.Add(_fillCorner2);
            _fillFigure.Segments.Add(_fillSide2);
            _fillFigure.Segments.Add(_fillEar2);

            _fillGeom = new PathGeometry();
            _fillGeom.Figures.Add(_fillFigure);

            // リム輪郭（ノッチ時はベゼル辺を開き、中央パネル時は閉じる）
            _rimEar1 = new BezierSegment();
            _rimSide1 = new LineSegment();
            _rimCorner1 = new BezierSegment();
            _rimInnerEdge = new LineSegment();
            _rimCorner2 = new BezierSegment();
            _rimSide2 = new LineSegment();
            _rimEar2 = new BezierSegment();

            _rimFigure = new PathFigure { IsClosed = false, IsFilled = false };
            _rimFigure.Segments.Add(_rimEar1);
            _rimFigure.Segments.Add(_rimSide1);
            _rimFigure.Segments.Add(_rimCorner1);
            _rimFigure.Segments.Add(_rimInnerEdge);
            _rimFigure.Segments.Add(_rimCorner2);
            _rimFigure.Segments.Add(_rimSide2);
            _rimFigure.Segments.Add(_rimEar2);

            _rimGeom = new PathGeometry();
            _rimGeom.Figures.Add(_rimFigure);

            // アクセント輪郭
            _accentEar1 = new BezierSegment();
            _accentSide1 = new LineSegment();
            _accentCorner1 = new BezierSegment();
            _accentInnerEdge = new LineSegment();
            _accentCorner2 = new BezierSegment();
            _accentSide2 = new LineSegment();
            _accentEar2 = new BezierSegment();

            _accentFigure = new PathFigure { IsClosed = false, IsFilled = false };
            _accentFigure.Segments.Add(_accentEar1);
            _accentFigure.Segments.Add(_accentSide1);
            _accentFigure.Segments.Add(_accentCorner1);
            _accentFigure.Segments.Add(_accentInnerEdge);
            _accentFigure.Segments.Add(_accentCorner2);
            _accentFigure.Segments.Add(_accentSide2);
            _accentFigure.Segments.Add(_accentEar2);

            _accentGeom = new PathGeometry();
            _accentGeom.Figures.Add(_accentFigure);

            _fillPath = new Path
            {
                Data = _fillGeom,
                Fill = _fillBrush,
                Stretch = Stretch.None,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false
            };

            _rimPath = new Path
            {
                Data = _rimGeom,
                Stroke = _rimBrush,
                StrokeThickness = 0,
                Visibility = Visibility.Collapsed,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Stretch = Stretch.None,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false
            };

            _accentPath = new Path
            {
                Data = _accentGeom,
                Stroke = _accentBrush,
                StrokeThickness = 0,
                Visibility = Visibility.Collapsed,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Stretch = Stretch.None,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false
            };

            hostPanel.Children.Clear();
            hostPanel.Children.Add(_fillPath);
            hostPanel.Children.Add(_rimPath);
            hostPanel.Children.Add(_accentPath);
        }

        public void SetHostSize(double width, double height)
        {
            _fillPath.Width = width;
            _fillPath.Height = height;
            _rimPath.Width = width;
            _rimPath.Height = height;
            _accentPath.Width = width;
            _accentPath.Height = height;
        }

        public void SetAccentStroke(Color color, double thickness)
        {
            _accentBrush.Color = color;
            _accentPath.StrokeThickness = thickness;
        }

        /// <summary>
        /// ライト／ダークモードを切り替えてノッチ／パネル背景色とリム輪郭を再適用する
        /// </summary>
        public void SetTheme(bool isDark)
        {
            _isDark = isDark;
            UpdateOrientation(_currentPosition, _currentIsNotch);
        }

        public void UpdateOrientation(QuickAccessWindowPosition position, bool isNotch)
        {
            _currentPosition = position;
            _currentIsNotch = isNotch;

            if (!isNotch)
            {
                _fillBrush.StartPoint = new Point(0.5, 0.0);
                _fillBrush.EndPoint = new Point(0.5, 1.0);
                _rimBrush.StartPoint = new Point(0.5, 0.0);
                _rimBrush.EndPoint = new Point(0.5, 1.0);

                if (_isDark)
                {
                    _fillStop0.Color = Color.FromArgb(0xF6, 0x16, 0x16, 0x1A);
                    _fillStop1.Offset = 0.55;
                    _fillStop1.Color = Color.FromArgb(0xF8, 0x13, 0x13, 0x17);
                    _fillStop2.Color = Color.FromArgb(0xFA, 0x11, 0x11, 0x15);

                    _rimStop0.Color = Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF);
                    _rimStop1.Offset = 0.35;
                    _rimStop1.Color = Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF);
                    _rimStop2.Color = Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF);
                }
                else
                {
                    // ライトモード: 清潔感のあるニュートラルライトサーフェス＋極細ヘアライン枠
                    _fillStop0.Color = Color.FromArgb(0xFC, 0xFB, 0xFB, 0xFD);
                    _fillStop1.Offset = 0.55;
                    _fillStop1.Color = Color.FromArgb(0xFA, 0xF5, 0xF6, 0xF8);
                    _fillStop2.Color = Color.FromArgb(0xFA, 0xF1, 0xF2, 0xF5);

                    _rimStop0.Color = Color.FromArgb(0x1E, 0x00, 0x00, 0x00);
                    _rimStop1.Offset = 0.35;
                    _rimStop1.Color = Color.FromArgb(0x16, 0x00, 0x00, 0x00);
                    _rimStop2.Color = Color.FromArgb(0x18, 0x00, 0x00, 0x00);
                }

                _rimFigure.IsClosed = true;
                _accentFigure.IsClosed = true;
                return;
            }

            // 画面端ノッチ（ベゼル辺オープン）
            (Point start, Point end) = position switch
            {
                QuickAccessWindowPosition.Top => (new Point(0.5, 0.0), new Point(0.5, 1.0)),
                QuickAccessWindowPosition.Bottom => (new Point(0.5, 1.0), new Point(0.5, 0.0)),
                QuickAccessWindowPosition.Left => (new Point(0.0, 0.5), new Point(1.0, 0.5)),
                QuickAccessWindowPosition.Right => (new Point(1.0, 0.5), new Point(0.0, 0.5)),
                _ => (new Point(0.5, 0.0), new Point(0.5, 1.0))
            };

            _fillBrush.StartPoint = start;
            _fillBrush.EndPoint = end;
            _rimBrush.StartPoint = start;
            _rimBrush.EndPoint = end;

            if (_isDark)
            {
                _fillStop0.Color = Color.FromArgb(0xFF, 0x05, 0x05, 0x07);
                _fillStop1.Offset = 0.65;
                _fillStop1.Color = Color.FromArgb(0xFC, 0x0C, 0x0C, 0x10);
                _fillStop2.Color = Color.FromArgb(0xFA, 0x14, 0x14, 0x18);

                _rimStop0.Color = Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF);
                _rimStop1.Offset = 0.18;
                _rimStop1.Color = Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF);
                _rimStop2.Color = Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF);
            }
            else
            {
                // ライトモード: 自然な白系フロストサーフェス＋淡いニュートラル輪郭
                _fillStop0.Color = Color.FromArgb(0xFF, 0xFC, 0xFC, 0xFE);
                _fillStop1.Offset = 0.65;
                _fillStop1.Color = Color.FromArgb(0xFE, 0xF6, 0xF7, 0xF9);
                _fillStop2.Color = Color.FromArgb(0xFC, 0xF0, 0xF2, 0xF5);

                _rimStop0.Color = Color.FromArgb(0x00, 0x00, 0x00, 0x00);
                _rimStop1.Offset = 0.18;
                _rimStop1.Color = Color.FromArgb(0x14, 0x00, 0x00, 0x00);
                _rimStop2.Color = Color.FromArgb(0x22, 0x00, 0x00, 0x00);
            }

            _rimFigure.IsClosed = false;
            _accentFigure.IsClosed = false;
        }

        public void UpdateGeometry(
            QuickAccessWindowPosition position,
            bool isNotch,
            double offsetX,
            double offsetY,
            double width,
            double height,
            double cornerRadius,
            double earRadius)
        {
            if (width <= 2 || height <= 2) return;

            double ik = 1.0 - Kappa;
            double left = offsetX;
            double top = offsetY;
            double right = offsetX + width;
            double bottom = offsetY + height;

            if (!isNotch)
            {
                double r = Math.Clamp(cornerRadius, 2.0, Math.Min(width, height) * 0.5);
                Point cBezelStart = new(left + r, top);
                Point cBezelEnd = new(right - r, top);
                Point cE1c1 = new(right - r * ik, top);
                Point cE1c2 = new(right, top + r * ik);
                Point cE1end = new(right, top + r);
                Point cS1end = new(right, bottom - r);
                Point cC1c1 = new(right, bottom - r * ik);
                Point cC1c2 = new(right - r * ik, bottom);
                Point cC1end = new(right - r, bottom);
                Point cInnerEnd = new(left + r, bottom);
                Point cC2c1 = new(left + r * ik, bottom);
                Point cC2c2 = new(left, bottom - r * ik);
                Point cC2end = new(left, bottom - r);
                Point cS2end = new(left, top + r);
                Point cE2c1 = new(left, top + r * ik);
                Point cE2c2 = new(left + r * ik, top);

                ApplyPathPoints(cBezelStart, cBezelEnd, cE1c1, cE1c2, cE1end, cS1end, cC1c1, cC1c2, cC1end, cInnerEnd, cC2c1, cC2c2, cC2end, cS2end, cE2c1, cE2c2, cBezelStart);
                return;
            }

            double nr = Math.Clamp(cornerRadius, 2.0, Math.Min(width, height) * 0.48);
            double e = Math.Clamp(earRadius, 0.0, Math.Min(width, height) * 0.45);

            if (position == QuickAccessWindowPosition.Top || position == QuickAccessWindowPosition.Bottom)
            {
                double maxSide = height - 2.0;
                if (e + nr > maxSide)
                {
                    double ratio = maxSide / (e + nr);
                    e *= ratio;
                    nr *= ratio;
                }
            }
            else
            {
                double maxSide = width - 2.0;
                if (e + nr > maxSide)
                {
                    double ratio = maxSide / (e + nr);
                    e *= ratio;
                    nr *= ratio;
                }
            }

            Point bezelStart, bezelEnd;
            Point e1c1, e1c2, e1end;
            Point s1end;
            Point c1c1, c1c2, c1end;
            Point innerEnd;
            Point c2c1, c2c2, c2end;
            Point s2end;
            Point e2c1, e2c2, e2end;

            switch (position)
            {
                case QuickAccessWindowPosition.Top:
                    bezelStart = new Point(left - e, top);
                    bezelEnd = new Point(right + e, top);
                    e1c1 = new Point(right + e * ik, top);
                    e1c2 = new Point(right, top + e * ik);
                    e1end = new Point(right, top + e);
                    s1end = new Point(right, bottom - nr);
                    c1c1 = new Point(right, bottom - nr * ik);
                    c1c2 = new Point(right - nr * ik, bottom);
                    c1end = new Point(right - nr, bottom);
                    innerEnd = new Point(left + nr, bottom);
                    c2c1 = new Point(left + nr * ik, bottom);
                    c2c2 = new Point(left, bottom - nr * ik);
                    c2end = new Point(left, bottom - nr);
                    s2end = new Point(left, top + e);
                    e2c1 = new Point(left, top + e * ik);
                    e2c2 = new Point(left - e * ik, top);
                    e2end = bezelStart;
                    break;

                case QuickAccessWindowPosition.Bottom:
                    bezelStart = new Point(right + e, bottom);
                    bezelEnd = new Point(left - e, bottom);
                    e1c1 = new Point(left - e * ik, bottom);
                    e1c2 = new Point(left, bottom - e * ik);
                    e1end = new Point(left, bottom - e);
                    s1end = new Point(left, top + nr);
                    c1c1 = new Point(left, top + nr * ik);
                    c1c2 = new Point(left + nr * ik, top);
                    c1end = new Point(left + nr, top);
                    innerEnd = new Point(right - nr, top);
                    c2c1 = new Point(right - nr * ik, top);
                    c2c2 = new Point(right, top + nr * ik);
                    c2end = new Point(right, top + nr);
                    s2end = new Point(right, bottom - e);
                    e2c1 = new Point(right, bottom - e * ik);
                    e2c2 = new Point(right + e * ik, bottom);
                    e2end = bezelStart;
                    break;

                case QuickAccessWindowPosition.Left:
                    bezelStart = new Point(left, bottom + e);
                    bezelEnd = new Point(left, top - e);
                    e1c1 = new Point(left, top - e * ik);
                    e1c2 = new Point(left + e * ik, top);
                    e1end = new Point(left + e, top);
                    s1end = new Point(right - nr, top);
                    c1c1 = new Point(right - nr * ik, top);
                    c1c2 = new Point(right, top + nr * ik);
                    c1end = new Point(right, top + nr);
                    innerEnd = new Point(right, bottom - nr);
                    c2c1 = new Point(right, bottom - nr * ik);
                    c2c2 = new Point(right - nr * ik, bottom);
                    c2end = new Point(right - nr, bottom);
                    s2end = new Point(left + e, bottom);
                    e2c1 = new Point(left + e * ik, bottom);
                    e2c2 = new Point(left, bottom + e * ik);
                    e2end = bezelStart;
                    break;

                case QuickAccessWindowPosition.Right:
                    bezelStart = new Point(right, top - e);
                    bezelEnd = new Point(right, bottom + e);
                    e1c1 = new Point(right, bottom + e * ik);
                    e1c2 = new Point(right - e * ik, bottom);
                    e1end = new Point(right - e, bottom);
                    s1end = new Point(left + nr, bottom);
                    c1c1 = new Point(left + nr * ik, bottom);
                    c1c2 = new Point(left, bottom - nr * ik);
                    c1end = new Point(left, bottom - nr);
                    innerEnd = new Point(left, top + nr);
                    c2c1 = new Point(left, top + nr * ik);
                    c2c2 = new Point(left + nr * ik, top);
                    c2end = new Point(left + nr, top);
                    s2end = new Point(right - e, top);
                    e2c1 = new Point(right - e * ik, top);
                    e2c2 = new Point(right, top - e * ik);
                    e2end = bezelStart;
                    break;

                default:
                    return;
            }

            ApplyPathPoints(bezelStart, bezelEnd, e1c1, e1c2, e1end, s1end, c1c1, c1c2, c1end, innerEnd, c2c1, c2c2, c2end, s2end, e2c1, e2c2, e2end);
        }

        private void ApplyPathPoints(
            Point bezelStart, Point bezelEnd,
            Point e1c1, Point e1c2, Point e1end,
            Point s1end,
            Point c1c1, Point c1c2, Point c1end,
            Point innerEnd,
            Point c2c1, Point c2c2, Point c2end,
            Point s2end,
            Point e2c1, Point e2c2, Point e2end)
        {
            _fillFigure.StartPoint = bezelStart;
            _fillBezelLine.Point = bezelEnd;
            _fillEar1.Point1 = e1c1; _fillEar1.Point2 = e1c2; _fillEar1.Point3 = e1end;
            _fillSide1.Point = s1end;
            _fillCorner1.Point1 = c1c1; _fillCorner1.Point2 = c1c2; _fillCorner1.Point3 = c1end;
            _fillInnerEdge.Point = innerEnd;
            _fillCorner2.Point1 = c2c1; _fillCorner2.Point2 = c2c2; _fillCorner2.Point3 = c2end;
            _fillSide2.Point = s2end;
            _fillEar2.Point1 = e2c1; _fillEar2.Point2 = e2c2; _fillEar2.Point3 = e2end;

            _rimFigure.StartPoint = bezelEnd;
            _rimEar1.Point1 = e1c1; _rimEar1.Point2 = e1c2; _rimEar1.Point3 = e1end;
            _rimSide1.Point = s1end;
            _rimCorner1.Point1 = c1c1; _rimCorner1.Point2 = c1c2; _rimCorner1.Point3 = c1end;
            _rimInnerEdge.Point = innerEnd;
            _rimCorner2.Point1 = c2c1; _rimCorner2.Point2 = c2c2; _rimCorner2.Point3 = c2end;
            _rimSide2.Point = s2end;
            _rimEar2.Point1 = e2c1; _rimEar2.Point2 = e2c2; _rimEar2.Point3 = e2end;

            _accentFigure.StartPoint = bezelEnd;
            _accentEar1.Point1 = e1c1; _accentEar1.Point2 = e1c2; _accentEar1.Point3 = e1end;
            _accentSide1.Point = s1end;
            _accentCorner1.Point1 = c1c1; _accentCorner1.Point2 = c1c2; _accentCorner1.Point3 = c1end;
            _accentInnerEdge.Point = innerEnd;
            _accentCorner2.Point1 = c2c1; _accentCorner2.Point2 = c2c2; _accentCorner2.Point3 = c2end;
            _accentSide2.Point = s2end;
            _accentEar2.Point1 = e2c1; _accentEar2.Point2 = e2c2; _accentEar2.Point3 = e2end;
        }
    }
}
