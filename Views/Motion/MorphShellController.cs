using Caiqelle.Services;
using Caiqelle.Views.Rendering;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using System;
using System.Diagnostics;
using System.Numerics;
using Windows.Foundation;

namespace Caiqelle.Views.Motion
{
    /// <summary>
    /// 割り込み可能な物理スプリングによるサイズ・角丸・凹カーブ耳の伸縮と、
    /// 画面上下左右ノッチ・中央パネル配置に応じたアンカー追従・出現／収納アニメーションを駆動するコントローラー
    /// </summary>
    public sealed class MorphShellController
    {
        public const float HostWidthDip = 620f;
        public const float HostHeightDip = 708f;
        private const float DefaultEarRadiusDip = 0f; // フローティングウィンドウ側はくびれ（凹カーブ耳）なし

        private readonly FrameworkElement _shellElement;
        private readonly FrameworkElement _contentHost;
        private readonly NotchShapeRenderer _notchRenderer;
        private readonly Compositor _compositor;
        private readonly Visual _shellVisual;
        private readonly Visual _contentClipVisual;
        private readonly CompositionRoundedRectangleGeometry _clipGeometry;
        private readonly CompositionGeometricClip _contentClip;

        private QuickAccessWindowPosition _position = QuickAccessWindowPosition.Center;

        private float _curWidth = 580f;
        private float _curHeight = 412f;
        private float _curCornerRadius = 18f;
        private float _curEarRadius = 0f;

        private float _targetWidth = 580f;
        private float _targetHeight = 412f;
        private float _targetCornerRadius = 18f;
        private float _targetEarRadius = 0f;

        private float _velWidth;
        private float _velHeight;
        private float _velCorner;
        private float _velEar;

        private const float SpringOmega = 22f;
        private const float SpringDamping = 0.80f;

        private bool _isMorphLoopActive;
        private long _lastTickTimestamp;
        private int _appearHideGen;

        public event Action<Rect, double>? GeometrySettled;

        private bool IsNotchPosition => _position != QuickAccessWindowPosition.Center;

        public Rect CurrentVisualLocalRect
        {
            get
            {
                var offset = ComputeAnchorOffset(_curWidth, _curHeight);
                if (!IsNotchPosition)
                {
                    return new Rect(offset.X, offset.Y, _curWidth, _curHeight);
                }

                double e = _curEarRadius;
                if (_position == QuickAccessWindowPosition.Top || _position == QuickAccessWindowPosition.Bottom)
                {
                    return new Rect(Math.Max(0, offset.X - e), offset.Y, _curWidth + e * 2.0, _curHeight);
                }
                return new Rect(offset.X, Math.Max(0, offset.Y - e), _curWidth, _curHeight + e * 2.0);
            }
        }

        public double CurrentCornerRadius => _curCornerRadius;

        public MorphShellController(FrameworkElement shellElement, Panel backdropHost, FrameworkElement contentHost)
        {
            _shellElement = shellElement;
            _contentHost = contentHost;

            _shellVisual = ElementCompositionPreview.GetElementVisual(_shellElement);
            _compositor = _shellVisual.Compositor;
            ElementCompositionPreview.SetIsTranslationEnabled(_shellElement, true);

            _notchRenderer = new NotchShapeRenderer(backdropHost);
            _notchRenderer.SetHostSize(HostWidthDip, HostHeightDip);

            _contentClipVisual = ElementCompositionPreview.GetElementVisual(_contentHost);
            _clipGeometry = _compositor.CreateRoundedRectangleGeometry();
            _contentClip = _compositor.CreateGeometricClip(_clipGeometry);
            _contentClipVisual.Clip = _contentClip;
        }

        public void SetTheme(bool isDark, Windows.UI.Color? accentColor = null)
        {
            _notchRenderer.SetTheme(isDark, accentColor);
        }

        public void SetPosition(QuickAccessWindowPosition position, bool immediate = true)
        {
            _position = position;
            bool isNotch = IsNotchPosition;
            _notchRenderer.UpdateOrientation(position, isNotch);
            _targetEarRadius = isNotch ? DefaultEarRadiusDip : 0f;

            if (immediate)
            {
                ApplyGeometryImmediate(_targetWidth, _targetHeight, _targetCornerRadius);
            }
            else
            {
                _curEarRadius = _targetEarRadius;
                RenderCurrentGeometry();
                GeometrySettled?.Invoke(CurrentVisualLocalRect, _curCornerRadius);
            }
        }

        private static bool IsOsAnimationsEnabled()
        {
            try
            {
                return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
            }
            catch
            {
                return true;
            }
        }

        public void TransitionTo(float width, float height, float cornerRadius, bool immediate = false)
        {
            _targetWidth = MathF.Max(200f, width);
            _targetHeight = MathF.Max(120f, height);
            _targetCornerRadius = MathF.Max(4f, cornerRadius);
            _targetEarRadius = IsNotchPosition ? DefaultEarRadiusDip : 0f;

            if (immediate || !IsOsAnimationsEnabled())
            {
                ApplyGeometryImmediate(_targetWidth, _targetHeight, _targetCornerRadius);
                return;
            }

            StartMorphLoop();
        }

        public void ApplyGeometryImmediate(float width, float height, float cornerRadius)
        {
            StopMorphLoop();
            _curWidth = _targetWidth = MathF.Max(200f, width);
            _curHeight = _targetHeight = MathF.Max(120f, height);
            _curCornerRadius = _targetCornerRadius = MathF.Max(4f, cornerRadius);
            _curEarRadius = _targetEarRadius = IsNotchPosition ? DefaultEarRadiusDip : 0f;
            _velWidth = 0f;
            _velHeight = 0f;
            _velCorner = 0f;
            _velEar = 0f;

            RenderCurrentGeometry();
            GeometrySettled?.Invoke(CurrentVisualLocalRect, _curCornerRadius);
        }

        public void PlayAppear(Action? onCompleted = null)
        {
            int gen = ++_appearHideGen;
            if (!IsOsAnimationsEnabled())
            {
                _shellVisual.Opacity = 1f;
                _shellVisual.Scale = Vector3.One;
                _shellVisual.Properties.InsertVector3("Translation", Vector3.Zero);
                onCompleted?.Invoke();
                return;
            }
            UpdateShellCenterPoint();

            Vector3 startTrans;
            Vector3 startScale;
            switch (_position)
            {
                case QuickAccessWindowPosition.Top:
                    startTrans = new Vector3(0f, -46f, 0f);
                    startScale = new Vector3(0.88f, 0.72f, 1f);
                    break;
                case QuickAccessWindowPosition.Bottom:
                    startTrans = new Vector3(0f, 46f, 0f);
                    startScale = new Vector3(0.88f, 0.72f, 1f);
                    break;
                case QuickAccessWindowPosition.Left:
                    startTrans = new Vector3(-46f, 0f, 0f);
                    startScale = new Vector3(0.72f, 0.88f, 1f);
                    break;
                case QuickAccessWindowPosition.Right:
                    startTrans = new Vector3(46f, 0f, 0f);
                    startScale = new Vector3(0.72f, 0.88f, 1f);
                    break;
                default:
                    startTrans = new Vector3(0f, 14f, 0f);
                    startScale = new Vector3(0.90f, 0.90f, 1f);
                    break;
            }

            var transSpring = _compositor.CreateSpringVector3Animation();
            transSpring.InitialValue = startTrans;
            transSpring.FinalValue = Vector3.Zero;
            transSpring.DampingRatio = 0.74f;
            transSpring.Period = TimeSpan.FromMilliseconds(42);

            var scaleSpring = _compositor.CreateSpringVector3Animation();
            scaleSpring.InitialValue = startScale;
            scaleSpring.FinalValue = Vector3.One;
            scaleSpring.DampingRatio = 0.76f;
            scaleSpring.Period = TimeSpan.FromMilliseconds(40);

            var opAnim = _compositor.CreateScalarKeyFrameAnimation();
            opAnim.InsertKeyFrame(0f, 0f);
            opAnim.InsertKeyFrame(1f, 1f);
            opAnim.Duration = TimeSpan.FromMilliseconds(150);

            var batch = _compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            if (onCompleted != null)
            {
                batch.Completed += (_, _) =>
                {
                    if (_appearHideGen == gen)
                    {
                        onCompleted();
                    }
                };
            }
            _shellVisual.StartAnimation("Translation", transSpring);
            _shellVisual.StartAnimation("Scale", scaleSpring);
            _shellVisual.StartAnimation("Opacity", opAnim);
            batch.End();
        }

        public void PlayHide(Action onCompleted)
        {
            int gen = ++_appearHideGen;
            if (!IsOsAnimationsEnabled())
            {
                _shellVisual.Opacity = 0f;
                onCompleted();
                return;
            }
            UpdateShellCenterPoint();

            Vector3 endTrans;
            Vector3 endScale;
            switch (_position)
            {
                case QuickAccessWindowPosition.Top:
                    endTrans = new Vector3(0f, -44f, 0f);
                    endScale = new Vector3(0.88f, 0.72f, 1f);
                    break;
                case QuickAccessWindowPosition.Bottom:
                    endTrans = new Vector3(0f, 44f, 0f);
                    endScale = new Vector3(0.88f, 0.72f, 1f);
                    break;
                case QuickAccessWindowPosition.Left:
                    endTrans = new Vector3(-44f, 0f, 0f);
                    endScale = new Vector3(0.72f, 0.88f, 1f);
                    break;
                case QuickAccessWindowPosition.Right:
                    endTrans = new Vector3(44f, 0f, 0f);
                    endScale = new Vector3(0.72f, 0.88f, 1f);
                    break;
                default:
                    endTrans = new Vector3(0f, 12f, 0f);
                    endScale = new Vector3(0.90f, 0.90f, 1f);
                    break;
            }

            var hideEase = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.55f, 0f), new Vector2(1f, 0.45f));

            var transAnim = _compositor.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(1f, endTrans, hideEase);
            transAnim.Duration = TimeSpan.FromMilliseconds(175);

            var scaleAnim = _compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(1f, endScale, hideEase);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(175);

            var opAnim = _compositor.CreateScalarKeyFrameAnimation();
            opAnim.InsertKeyFrame(1f, 0f, hideEase);
            opAnim.Duration = TimeSpan.FromMilliseconds(145);

            var batch = _compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                if (_appearHideGen == gen)
                {
                    onCompleted();
                }
            };
            _shellVisual.StartAnimation("Translation", transAnim);
            _shellVisual.StartAnimation("Scale", scaleAnim);
            _shellVisual.StartAnimation("Opacity", opAnim);
            batch.End();
        }

        public void CancelAppearHide()
        {
            _appearHideGen++;
            _shellVisual.StopAnimation("Translation");
            _shellVisual.StopAnimation("Scale");
            _shellVisual.StopAnimation("Opacity");
            _shellVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            _shellVisual.Scale = Vector3.One;
            _shellVisual.Opacity = 1f;
        }

        public void AnimateLayerVisibility(FrameworkElement layer, bool visible, bool immediate = false)
        {
            var visual = ElementCompositionPreview.GetElementVisual(layer);
            float cx = (float)(layer.ActualWidth > 1 ? layer.ActualWidth * 0.5 : _targetWidth * 0.5);
            float cy = (float)(layer.ActualHeight > 1 ? layer.ActualHeight * 0.5 : _targetHeight * 0.5);
            visual.CenterPoint = new Vector3(cx, cy, 0f);

            if (visible)
            {
                layer.Visibility = Visibility.Visible;
                layer.IsHitTestVisible = true;
            }
            else
            {
                layer.IsHitTestVisible = false;
            }

            if (immediate)
            {
                visual.StopAnimation("Opacity");
                visual.StopAnimation("Scale");
                visual.Opacity = visible ? 1f : 0f;
                visual.Scale = visible ? Vector3.One : new Vector3(0.96f, 0.96f, 1f);
                if (!visible) layer.Visibility = Visibility.Collapsed;
                return;
            }

            var opAnim = _compositor.CreateScalarKeyFrameAnimation();
            opAnim.Duration = TimeSpan.FromMilliseconds(visible ? 200 : 115);
            if (visible) opAnim.DelayTime = TimeSpan.FromMilliseconds(35);
            opAnim.InsertKeyFrame(1f, visible ? 1f : 0f);

            var scaleSpring = _compositor.CreateSpringVector3Animation();
            scaleSpring.FinalValue = visible ? Vector3.One : new Vector3(0.96f, 0.96f, 1f);
            scaleSpring.DampingRatio = 0.82f;
            scaleSpring.Period = TimeSpan.FromMilliseconds(46);

            if (!visible)
            {
                var batch = _compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                batch.Completed += (_, _) =>
                {
                    if (!layer.IsHitTestVisible)
                    {
                        layer.Visibility = Visibility.Collapsed;
                    }
                };
                visual.StartAnimation("Opacity", opAnim);
                visual.StartAnimation("Scale", scaleSpring);
                batch.End();
            }
            else
            {
                visual.StartAnimation("Opacity", opAnim);
                visual.StartAnimation("Scale", scaleSpring);
            }
        }

        public void StopMorphLoop()
        {
            if (!_isMorphLoopActive) return;
            _isMorphLoopActive = false;
            CompositionTarget.Rendering -= OnMorphRendering;
        }

        private void StartMorphLoop()
        {
            if (_isMorphLoopActive) return;
            _isMorphLoopActive = true;
            _lastTickTimestamp = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnMorphRendering;
        }

        private void OnMorphRendering(object? sender, object e)
        {
            long now = Stopwatch.GetTimestamp();
            float dt = (float)((now - _lastTickTimestamp) / (double)Stopwatch.Frequency);
            _lastTickTimestamp = now;
            dt = Math.Clamp(dt, 0.001f, 0.033f);

            float subDt = dt * 0.5f;
            for (int i = 0; i < 2; i++)
            {
                StepSpring(ref _curWidth, ref _velWidth, _targetWidth, SpringOmega, SpringDamping, subDt);
                StepSpring(ref _curHeight, ref _velHeight, _targetHeight, SpringOmega, SpringDamping, subDt);
                StepSpring(ref _curCornerRadius, ref _velCorner, _targetCornerRadius, SpringOmega, 0.88f, subDt);
                StepSpring(ref _curEarRadius, ref _velEar, _targetEarRadius, SpringOmega, 0.88f, subDt);
            }

            bool settled =
                MathF.Abs(_curWidth - _targetWidth) < 0.1f && MathF.Abs(_velWidth) < 0.5f &&
                MathF.Abs(_curHeight - _targetHeight) < 0.1f && MathF.Abs(_velHeight) < 0.5f &&
                MathF.Abs(_curCornerRadius - _targetCornerRadius) < 0.05f && MathF.Abs(_velCorner) < 0.5f &&
                MathF.Abs(_curEarRadius - _targetEarRadius) < 0.05f && MathF.Abs(_velEar) < 0.5f;

            if (settled)
            {
                _curWidth = _targetWidth;
                _curHeight = _targetHeight;
                _curCornerRadius = _targetCornerRadius;
                _curEarRadius = _targetEarRadius;
                _velWidth = 0f;
                _velHeight = 0f;
                _velCorner = 0f;
                _velEar = 0f;
                RenderCurrentGeometry();
                StopMorphLoop();
                GeometrySettled?.Invoke(CurrentVisualLocalRect, _curCornerRadius);
                return;
            }

            RenderCurrentGeometry();
        }

        private static void StepSpring(ref float value, ref float velocity, float target, float omega, float damping, float dt)
        {
            float displacement = value - target;
            float acceleration = -(omega * omega) * displacement - (2f * damping * omega) * velocity;
            velocity += acceleration * dt;
            value += velocity * dt;
        }

        private void RenderCurrentGeometry()
        {
            float w = MathF.Max(200f, _curWidth);
            float h = MathF.Max(120f, _curHeight);
            bool isNotch = IsNotchPosition;
            float r = Math.Clamp(_curCornerRadius, 4f, MathF.Min(w, h) * 0.45f);
            float e = isNotch ? Math.Clamp(_curEarRadius, 0f, MathF.Min(w, h) * 0.40f) : 0f;

            var offset = ComputeAnchorOffset(w, h);
            _notchRenderer.UpdateGeometry(_position, isNotch, offset.X, offset.Y, w, h, r, e);

            _contentHost.Width = w;
            _contentHost.Height = h;
            Canvas.SetLeft(_contentHost, offset.X);
            Canvas.SetTop(_contentHost, offset.Y);

            if (!isNotch)
            {
                _clipGeometry.Offset = Vector2.Zero;
                _clipGeometry.Size = new Vector2(w, h);
                _clipGeometry.CornerRadius = new Vector2(r, r);
                return;
            }

            // ノッチ時はベゼル吸着辺がフラットになるようクリップ矩形を r だけベゼル側へオフセットする
            switch (_position)
            {
                case QuickAccessWindowPosition.Top:
                    _clipGeometry.Offset = new Vector2(0f, -r);
                    _clipGeometry.Size = new Vector2(w, h + r);
                    break;
                case QuickAccessWindowPosition.Bottom:
                    _clipGeometry.Offset = Vector2.Zero;
                    _clipGeometry.Size = new Vector2(w, h + r);
                    break;
                case QuickAccessWindowPosition.Left:
                    _clipGeometry.Offset = new Vector2(-r, 0f);
                    _clipGeometry.Size = new Vector2(w + r, h);
                    break;
                case QuickAccessWindowPosition.Right:
                    _clipGeometry.Offset = Vector2.Zero;
                    _clipGeometry.Size = new Vector2(w + r, h);
                    break;
                default:
                    _clipGeometry.Offset = Vector2.Zero;
                    _clipGeometry.Size = new Vector2(w, h);
                    break;
            }
            _clipGeometry.CornerRadius = new Vector2(r, r);
        }

        private Vector2 ComputeAnchorOffset(float width, float height)
        {
            return _position switch
            {
                QuickAccessWindowPosition.Top => new Vector2((HostWidthDip - width) * 0.5f, 0f),
                QuickAccessWindowPosition.Bottom => new Vector2((HostWidthDip - width) * 0.5f, HostHeightDip - height),
                QuickAccessWindowPosition.Left => new Vector2(0f, (HostHeightDip - height) * 0.5f),
                QuickAccessWindowPosition.Right => new Vector2(HostWidthDip - width, (HostHeightDip - height) * 0.5f),
                _ => new Vector2((HostWidthDip - width) * 0.5f, (HostHeightDip - height) * 0.5f)
            };
        }

        private void UpdateShellCenterPoint()
        {
            _shellVisual.CenterPoint = _position switch
            {
                QuickAccessWindowPosition.Top => new Vector3(HostWidthDip * 0.5f, 0f, 0f),
                QuickAccessWindowPosition.Bottom => new Vector3(HostWidthDip * 0.5f, HostHeightDip, 0f),
                QuickAccessWindowPosition.Left => new Vector3(0f, HostHeightDip * 0.5f, 0f),
                QuickAccessWindowPosition.Right => new Vector3(HostWidthDip, HostHeightDip * 0.5f, 0f),
                _ => new Vector3(HostWidthDip * 0.5f, HostHeightDip * 0.5f, 0f)
            };
        }
    }
}
