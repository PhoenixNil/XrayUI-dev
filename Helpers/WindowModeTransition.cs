using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace XrayUI.Helpers
{
    /// <summary>
    /// View switches that come with a window resize, animated on the composition thread.
    /// Main and mini views scale up as they fade in. The tray overview and node list trade places
    /// sideways, one sliding out as the other slides in.
    /// </summary>
    internal static class WindowModeTransition
    {
        private static readonly Vector3 ShrunkScale = new(0.9f, 0.9f, 1f);
        private static readonly TimeSpan InDuration = TimeSpan.FromMilliseconds(160);

        // The old view is gone before the new one shows. The tray panel's window changes height in
        // the gap between the two; see TrayPanelWindow.RefitWhenDrawn.
        public static readonly TimeSpan SlideOutDuration = TimeSpan.FromMilliseconds(60);
        private static readonly TimeSpan SlideInDelay = TimeSpan.FromMilliseconds(75);
        private static readonly TimeSpan SlideInDuration = TimeSpan.FromMilliseconds(180);

        /// <summary>
        /// Stage a panel in its hidden (invisible + shrunk) state synchronously, so it
        /// doesn't flash at full opacity when its bound Visibility flips to Visible.
        /// </summary>
        public static void PrepareHidden(FrameworkElement element)
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.Opacity = 0f;
            visual.Scale = ShrunkScale;
        }

        public static void FadeIn(FrameworkElement element)
        {
            // The window just resized; force a layout pass so CenterPoint uses the
            // panel's new size rather than the stale pre-resize one.
            element.UpdateLayout();

            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.CenterPoint = new Vector3(
                (float)(element.ActualWidth  / 2),
                (float)(element.ActualHeight / 2),
                0f);
            var ease = visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));
            AnimateEntrance(visual, "Scale", ShrunkScale, Vector3.One, ease, InDuration, delay: TimeSpan.Zero);
        }

        /// <summary>Slides and fades the element in from <paramref name="fromX"/>.</summary>
        public static void SlideIn(UIElement element, float fromX)
        {
            // Layout owns Offset, so animate Translation independently.
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            // A cubic ease-out. The curve above covers more than half its way in the first frame:
            // fine for a slight scale, but a slide would be over before anyone saw it.
            var ease = visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 0.61f), new Vector2(0.36f, 1f));
            AnimateEntrance(visual, "Translation", new Vector3(fromX, 0f, 0f), Vector3.Zero, ease, SlideInDuration, SlideInDelay);
        }

        /// <summary>Has the element slide and fade out towards <paramref name="toX"/> whenever it is
        /// collapsed or unloaded. XAML keeps it on screen for that long, out of the layout and out
        /// of reach of input.</summary>
        public static void SetSlideOut(UIElement element, float toX)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var compositor = ElementCompositionPreview.GetElementVisual(element).Compositor;

            // No first keyframes: a view hidden while still coming in leaves from where it is.
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.InsertKeyFrame(1f, 0f, compositor.CreateLinearEasingFunction());
            fade.Duration = SlideOutDuration;

            var motion = compositor.CreateVector3KeyFrameAnimation();
            motion.Target = "Translation";
            motion.InsertKeyFrame(1f, new Vector3(toX, 0f, 0f), compositor.CreateLinearEasingFunction());
            motion.Duration = SlideOutDuration;

            var exit = compositor.CreateAnimationGroup();
            exit.Add(fade);
            exit.Add(motion);
            ElementCompositionPreview.SetImplicitHideAnimation(element, exit);
        }

        private static void AnimateEntrance(Visual visual, string property, Vector3 from, Vector3 to,
            CompositionEasingFunction ease, TimeSpan duration, TimeSpan delay)
        {
            var compositor = visual.Compositor;

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f, ease);
            fade.Duration = duration;
            fade.DelayTime = delay;
            fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;

            var motion = compositor.CreateVector3KeyFrameAnimation();
            motion.InsertKeyFrame(0f, from);
            motion.InsertKeyFrame(1f, to, ease);
            motion.Duration = duration;
            motion.DelayTime = delay;
            motion.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;

            visual.StartAnimation("Opacity", fade);
            visual.StartAnimation(property, motion);
        }
    }
}
