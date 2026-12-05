using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Caiqelle.Views
{
    /// <summary>
    /// UI 要素に対する Composition スプリング拡大縮小アニメーションの共通ヘルパー
    /// （Compositor 単位でアニメーションをキャッシュし、ホバー・押下時の GC 負荷を削減）
    /// </summary>
    public static class AnimationHelper
    {
        private sealed class CachedScaleAnimations
        {
            public SpringVector3NaturalMotionAnimation Hover { get; }
            public SpringVector3NaturalMotionAnimation Normal { get; }
            public SpringVector3NaturalMotionAnimation Pressed { get; }

            public CachedScaleAnimations(Compositor compositor)
            {
                Hover = Create(compositor, 1.015f, 0.72f, 22);
                Normal = Create(compositor, 1.0f, 0.78f, 26);
                Pressed = Create(compositor, 0.985f, 0.68f, 18);
            }

            private static SpringVector3NaturalMotionAnimation Create(Compositor compositor, float scale, float damping, int periodMs)
            {
                var anim = compositor.CreateSpringVector3Animation();
                anim.Target = "Scale";
                anim.FinalValue = new Vector3(scale, scale, 1.0f);
                anim.DampingRatio = damping;
                anim.Period = TimeSpan.FromMilliseconds(periodMs);
                return anim;
            }
        }

        private static readonly ConditionalWeakTable<Compositor, CachedScaleAnimations> _cache = new();

        private static void StartCachedAnimation(object sender, Func<CachedScaleAnimations, SpringVector3NaturalMotionAnimation> selector)
        {
            if (sender is UIElement element)
            {
                var visual = ElementCompositionPreview.GetElementVisual(element);
                var animations = _cache.GetValue(visual.Compositor, c => new CachedScaleAnimations(c));
                visual.CenterPoint = new Vector3(element.ActualSize.X * 0.5f, element.ActualSize.Y * 0.5f, 0);
                visual.StartAnimation("Scale", selector(animations));
            }
        }

        public static void AnimateScale(object sender, float scale, float damping, int periodMs)
        {
            if (sender is UIElement element)
            {
                var visual = ElementCompositionPreview.GetElementVisual(element);
                var animation = visual.Compositor.CreateSpringVector3Animation();
                animation.Target = "Scale";
                animation.FinalValue = new Vector3(scale, scale, 1.0f);
                animation.DampingRatio = damping;
                animation.Period = TimeSpan.FromMilliseconds(periodMs);

                visual.CenterPoint = new Vector3(element.ActualSize.X * 0.5f, element.ActualSize.Y * 0.5f, 0);
                visual.StartAnimation("Scale", animation);
            }
        }

        public static void OnPointerEnteredScale(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Control c && !c.IsEnabled) return;
            StartCachedAnimation(sender, a => a.Hover);
        }

        public static void OnPointerExitedScale(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
            => StartCachedAnimation(sender, a => a.Normal);

        public static void OnPointerPressedScale(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Control c && !c.IsEnabled) return;
            StartCachedAnimation(sender, a => a.Pressed);
        }

        public static void OnPointerReleasedScale(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Control c && !c.IsEnabled) return;
            StartCachedAnimation(sender, a => a.Hover);
        }
    }
}
