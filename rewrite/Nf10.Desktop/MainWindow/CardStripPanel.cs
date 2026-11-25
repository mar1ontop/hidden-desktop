using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop;

internal enum CardStripKind
{
    History,
    Bookmark,
}

internal sealed class CardStripPanel : StackPanel
{
    public static readonly DependencyProperty StripKindProperty = DependencyProperty.Register(
        nameof(StripKind),
        typeof(CardStripKind),
        typeof(CardStripPanel),
        new PropertyMetadata(CardStripKind.History, OnStripKindChanged));

    private object? _builtSource;
    private CardStripKind _builtKind;

    public CardStripPanel()
    {
        Orientation = Orientation.Horizontal;
        DataContextChanged += (_, _) => Rebuild();
        Loaded += (_, _) => Rebuild();
    }

    private static void OnStripKindChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is CardStripPanel panel)
        {
            panel.Rebuild();
        }
    }

    public CardStripKind StripKind
    {
        get => (CardStripKind)GetValue(StripKindProperty);
        set => SetValue(StripKindProperty, value);
    }

    private void Rebuild()
    {
        if (Window.GetWindow(this) is not MainWindow owner)
        {
            return;
        }

        if (ReferenceEquals(_builtSource, DataContext) && _builtKind == StripKind && Children.Count > 0)
        {
            return;
        }

        owner.ReleaseRealizedStrip(this);
        Children.Clear();
        _builtSource = DataContext;
        _builtKind = StripKind;

        if (DataContext is not IEnumerable rows)
        {
            return;
        }

        foreach (var row in rows)
        {
            if (row is null)
            {
                continue;
            }

            var card = owner.CreateDashboardStripCard(StripKind, row);
            if (card is null)
            {
                continue;
            }

            SealStripCard(card);
            Children.Add(card);
        }
    }

    private static void SealStripCard(UIElement card)
    {
        if (card is not Border host || !IsRounded(host.CornerRadius))
        {
            return;
        }

        var radius = host.CornerRadius;
        foreach (var border in EnumerateLogical(host).OfType<Border>())
        {
            if (ReferenceEquals(border, host))
            {
                continue;
            }

            var current = border.CornerRadius;
            if (current.BottomLeft != 0 || current.BottomRight != 0 || current.TopLeft <= 0 || current.TopRight <= 0)
            {
                continue;
            }

            if (Math.Abs(current.TopLeft - radius.TopLeft) < 0.1
                && Math.Abs(current.TopRight - radius.TopRight) < 0.1)
            {
                continue;
            }

            border.CornerRadius = new CornerRadius(radius.TopLeft, radius.TopRight, 0, 0);
        }

        foreach (var border in EnumerateLogical(host).OfType<Border>())
        {
            if (!IsRounded(border.CornerRadius))
            {
                continue;
            }

            if (ReferenceEquals(border, host) || border.Child is Panel or Image)
            {
                SkeletonShimmerAnimator.BindRoundedClip(border);
            }
        }

        ContainOverflowText(host);
    }

    private static void ContainOverflowText(Border host)
    {
        foreach (var node in EnumerateLogical(host))
        {
            if (node is Border border && border.Child is TextBlock text && IsFinitePositive(border.MaxWidth))
            {
                var inner = border.MaxWidth
                    - border.Padding.Left - border.Padding.Right
                    - border.BorderThickness.Left - border.BorderThickness.Right;
                if (inner > 1 && (double.IsNaN(text.MaxWidth) || text.MaxWidth > inner))
                {
                    text.MaxWidth = inner;
                }

                text.TextTrimming = TextTrimming.CharacterEllipsis;
                if (text.TextWrapping != TextWrapping.Wrap)
                {
                    text.TextWrapping = TextWrapping.NoWrap;
                }

                border.ClipToBounds = true;
            }

            if (node is TextBlock block && block.TextWrapping == TextWrapping.Wrap && IsFinitePositive(block.MaxHeight))
            {
                block.TextTrimming = TextTrimming.CharacterEllipsis;
                block.ClipToBounds = true;
            }
        }
    }

    private static bool IsRounded(CornerRadius radius) =>
        radius.TopLeft > 0 || radius.TopRight > 0 || radius.BottomRight > 0 || radius.BottomLeft > 0;

    private static bool IsFinitePositive(double value) => double.IsFinite(value) && value > 0;

    private static IEnumerable<DependencyObject> EnumerateLogical(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject node)
            {
                continue;
            }

            foreach (var nested in EnumerateLogical(node))
            {
                yield return nested;
            }
        }
    }
}

internal static class VisualTreeQueries
{
    public static ScrollViewer? FindScrollViewer(DependencyObject? root)
    {
        if (root is null)
        {
            return null;
        }

        if (root is ScrollViewer viewer)
        {
            return viewer;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, index));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
