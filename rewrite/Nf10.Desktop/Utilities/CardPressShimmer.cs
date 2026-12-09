using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Nf10.Desktop.Utilities;

internal static class CardPressShimmer
{
    private static readonly TimeSpan SweepDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan FadeInAt = TimeSpan.FromMilliseconds(40);
    private static readonly CubicEase SweepEase = CreateSweepEase();

    private static CubicEase CreateSweepEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (ease.CanFreeze)
        {
            ease.Freeze();
        }

        return ease;
    }

    public static Border Create(CornerRadius radius)
    {
        var band = new Border
        {
            Width = 1,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsHitTestVisible = false,
            Background = SkeletonShimmerAnimator.BandBrush,
            RenderTransform = new TranslateTransform(-1, 0),
        };
        SkeletonShimmerAnimator.RegisterBandBrushConsumer(band);
        var overlay = new Border
        {
            IsHitTestVisible = false,
            Opacity = 0,
            CornerRadius = radius,
            ClipToBounds = true,
            Child = band,
        };
        overlay.SizeChanged += (_, _) =>
        {
            var size = overlay.RenderSize;
            overlay.Clip = size.Width >= 1 && size.Height >= 1
                ? ShimmerGeometry.CreateClip(size, overlay.CornerRadius)
                : null;
        };
        return overlay;
    }

    public static void Attach(UIElement trigger, Border overlay)
    {
        if (overlay.Child is not Border band || band.RenderTransform is not TranslateTransform translate)
            return;

        var pressed = false;
        var generation = 0;
        void ClearAnimation()
        {
            overlay.BeginAnimation(UIElement.OpacityProperty, null);
            overlay.Opacity = 0;
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.X = -Math.Max(1, band.Width);
        }
        void Stop()
        {
            generation++;
            pressed = false;
            ClearAnimation();
        }

        trigger.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (pressed || !overlay.IsLoaded || !overlay.IsVisible || !MainWindow.ShouldRunDecorativeAnimations)
                return;


            for (var current = args.OriginalSource as DependencyObject;
                 current is not null && !ReferenceEquals(current, trigger);
                 current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
            {
                if (current is ButtonBase or TextBoxBase)
                    return;
            }

            var width = overlay.ActualWidth;
            if (!double.IsFinite(width) || width <= 0)
                return;

            Stop();
            pressed = true;
            var currentGeneration = generation;
            band.Width = Math.Min(width, Math.Clamp(width * 0.32, 16, 120));
            band.Background = SkeletonShimmerAnimator.BandBrush;
            var renderSize = overlay.RenderSize;
            if (renderSize.Width >= 1 && renderSize.Height >= 1)
            {
                overlay.Clip = ShimmerGeometry.CreateClip(renderSize, overlay.CornerRadius);
            }
            translate.X = -band.Width;
            translate.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(-band.Width, width, SweepDuration)
                {
                    EasingFunction = SweepEase,
                    FillBehavior = FillBehavior.Stop,
                });
            var fade = new DoubleAnimationUsingKeyFrames
            {
                Duration = SweepDuration,
                FillBehavior = FillBehavior.Stop,
            };
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(FadeInAt), SweepEase));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(SweepDuration)));
            fade.Completed += (_, _) =>
            {
                if (generation == currentGeneration) ClearAnimation();
            };

            overlay.BeginAnimation(UIElement.OpacityProperty, fade);
        };
        trigger.PreviewMouseLeftButtonUp += (_, _) => Stop();
        trigger.MouseLeave += (_, _) => Stop();
        trigger.LostMouseCapture += (_, _) => Stop();
        overlay.IsVisibleChanged += (_, _) => { if (!overlay.IsVisible) Stop(); };
        overlay.SizeChanged += (_, _) => Stop();
        overlay.Unloaded += (_, _) => Stop();
    }
}
