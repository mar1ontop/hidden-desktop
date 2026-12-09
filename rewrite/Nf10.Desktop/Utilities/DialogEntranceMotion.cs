using System;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Media;
using Nf10.Desktop.Services;

namespace Nf10.Desktop.Utilities;

internal static class DialogEntranceMotion
{
    private static readonly Duration EntranceDuration = TimeSpan.FromMilliseconds(200);
    private static IEasingFunction? _cachedEasing;

    private static IEasingFunction ResolveEasing()
    {
        if (_cachedEasing is null)
        {
            _cachedEasing = Application.Current?.TryFindResource("EaseOutCubic") as IEasingFunction;
        }

        return _cachedEasing ?? new CubicEase { EasingMode = EasingMode.EaseOut };
    }

    public static void Play(
        FrameworkElement target,
        ScaleTransform? scale = null,
        TranslateTransform? translate = null,
        double translateFromY = 0)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (UserPreferencesService.Instance.ReduceMotion)
        {
            target.BeginAnimation(UIElement.OpacityProperty, null);
            target.Opacity = 1;
            SetFinal(scale, ScaleTransform.ScaleXProperty, 1);
            SetFinal(scale, ScaleTransform.ScaleYProperty, 1);
            SetFinal(translate, TranslateTransform.YProperty, 0);
            return;
        }

        var easing = ResolveEasing();
        target.Opacity = 0;
        target.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, EntranceDuration)
        {
            EasingFunction = easing,
        });

        Animate(scale, ScaleTransform.ScaleXProperty, 0.96, 1, easing);
        Animate(scale, ScaleTransform.ScaleYProperty, 0.96, 1, easing);
        Animate(translate, TranslateTransform.YProperty, translateFromY, 0, easing);
    }

    private static void Animate(Animatable? target, DependencyProperty property, double from, double to, IEasingFunction easing)
    {
        if (target is null)
        {
            return;
        }

        target.BeginAnimation(property, null);
        target.SetValue(property, from);
        target.BeginAnimation(property, new DoubleAnimation(from, to, EntranceDuration)
        {
            EasingFunction = easing,
        });
    }

    private static void SetFinal(Animatable? target, DependencyProperty property, double value)
    {
        if (target is null)
        {
            return;
        }

        target.BeginAnimation(property, null);
        target.SetValue(property, value);
    }
}
