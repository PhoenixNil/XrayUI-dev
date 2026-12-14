using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace XrayUI.Helpers
{
    /// <summary>
    /// The incoming view fades in on the composition thread while the window resizes.
    /// Main and mini views scale up. The tray overview and node list slide in.
    /// </summary>
    internal static class WindowModeTransition
    {
        private static readonly Vector3 ShrunkScale = new(0.9f, 0.9f, 1f);
        private static readonly TimeSpan InDuration = TimeSpan.FromMilliseconds(160);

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
            AnimateEntrance(visual, "Scale", ShrunkScale, Vector3.One);
        }

        public static void SlideIn(UIElement element, float fromX)
        {
            // Layout owns Offset, so animate Translation independently.
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            AnimateEntrance(visual, "Translation", new Vector3(fromX, 0f, 0f), Vector3.Zero);
        }

        private static void AnimateEntrance(Visual visual, string property, Vector3 from, Vector3 to)
        {
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f, ease);
            fade.Duration = InDuration;

            var motion = compositor.CreateVector3KeyFrameAnimation();
            motion.InsertKeyFrame(0f, from);
            motion.InsertKeyFrame(1f, to, ease);
            motion.Duration = InDuration;

            visual.StartAnimation("Opacity", fade);
            visual.StartAnimation(property, motion);
        }
    }
}
