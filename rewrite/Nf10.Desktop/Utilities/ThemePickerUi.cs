using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Nf10.Desktop.Services;

namespace Nf10.Desktop.Utilities;

internal readonly record struct ThemePresetCardParts(Button Button, TextBlock Label, Border Ring, TextBlock Check);

internal static class ThemePickerUi
{
    private static readonly Style BareButtonStyle = CreateBareButtonStyle();

    internal static ThemePresetCardParts CreatePresetCard(string preset, string displayName, RoutedEventHandler onClick)
    {
        var colors = ThemeService.GetPreviewColors(preset);
        var mock = new Grid { Width = 96, Height = 54 };
        mock.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        mock.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        mock.Children.Add(new Border { Background = Freeze(colors.Background) });

        var body = new Grid { Background = Freeze(colors.Surface) };
        Grid.SetColumn(body, 1);
        body.Children.Add(new Border
        {
            Height = 6,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Freeze(colors.Accent),
        });
        body.Children.Add(new Border
        {
            Height = 4,
            Width = 34,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 8, 0, 0),
            CornerRadius = new CornerRadius(2),
            Background = Freeze(colors.Text),
            Opacity = 0.9,
        });
        mock.Children.Add(body);

        var clipHost = new Border
        {
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = mock,
        };
        clipHost.SizeChanged += (_, _) =>
        {
            var clip = new RectangleGeometry(
                new Rect(0, 0, clipHost.ActualWidth, clipHost.ActualHeight),
                8,
                8);
            if (clip.CanFreeze)
            {
                clip.Freeze();
            }

            clipHost.Clip = clip;
        };

        var check = new TextBlock
        {
            Text = "✓",
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 5, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        check.SetResourceReference(TextBlock.ForegroundProperty, "ThemeAccentBrush");

        var face = new Grid();
        face.Children.Add(clipHost);
        face.Children.Add(check);

        var ring = new Border
        {
            Width = 100,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true,
            Child = face,
        };
        ring.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder292929Brush");
        ring.SetResourceReference(Border.BackgroundProperty, "ThemeSurface141414Brush");

        var label = new TextBlock
        {
            Text = displayName,
            FontSize = 11,
            Margin = new Thickness(0, 6, 0, 0),
            MaxWidth = 100,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextCFCFCFBrush");

        var stack = new StackPanel { Width = 100 };
        stack.Children.Add(ring);
        stack.Children.Add(label);

        var button = new Button
        {
            Content = stack,
            Tag = preset,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 8, 8),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = displayName,
            Style = BareButtonStyle,
        };
        AutomationProperties.SetName(button, displayName);
        button.Click += onClick;
        return new ThemePresetCardParts(button, label, ring, check);
    }

    internal static void ApplyPresetSelection(ThemePresetCardParts card, bool selected)
    {
        card.Ring.BorderThickness = new Thickness(selected ? 2 : 1);
        card.Ring.SetResourceReference(Border.BorderBrushProperty, selected ? "ThemeAccentBrush" : "ThemeBorder292929Brush");
        card.Label.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        card.Label.SetResourceReference(TextBlock.ForegroundProperty, selected ? "ThemeAccentBrush" : "ThemeTextCFCFCFBrush");
        card.Check.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static Button CreateAccentSwatch(string hex, bool selected, RoutedEventHandler onClick)
    {
        var color = Parse(hex);
        var dot = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = new SolidColorBrush(color), // theme-audit: swatch paints the accent the user picked
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (selected)
        {
            dot.Child = new TextBlock
            {
                Text = "✓",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = CheckBrush(color),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
        }

        var ring = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(selected ? 2 : 1),
            Background = Brushes.Transparent,
            Child = dot,
        };
        ring.SetResourceReference(
            Border.BorderBrushProperty,
            selected ? "ThemeTextF2F2F2Brush" : "ThemeBorder292929Brush");

        var button = new Button
        {
            Content = ring,
            Tag = hex,
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 8, 8),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = hex,
            Style = BareButtonStyle,
        };
        AutomationProperties.SetName(button, "Accent " + hex);
        button.Click += onClick;
        return button;
    }

    internal static Button CreateCustomAccentButton(bool open, RoutedEventHandler onClick)
    {
        var plus = CreateCenteredPlus();
        var ring = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(open ? 2 : 1),
            Child = plus,
        };
        ring.SetResourceReference(Border.BackgroundProperty, "ThemeSurface202020Brush");
        ring.SetResourceReference(Border.BorderBrushProperty, open ? "ThemeAccentBrush" : "ThemeBorder4A4A4ABrush");

        var button = new Button
        {
            Content = ring,
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 8, 8),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = "Custom accent",
            Style = BareButtonStyle,
        };
        AutomationProperties.SetName(button, "Custom accent color");
        button.Click += onClick;
        return button;
    }

    private static Grid CreateCenteredPlus()
    {
        var plus = new Grid
        {
            Width = 12,
            Height = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        var horizontal = new Border
        {
            Height = 1.5,
            CornerRadius = new CornerRadius(1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var vertical = new Border
        {
            Width = 1.5,
            CornerRadius = new CornerRadius(1),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        horizontal.SetResourceReference(Border.BackgroundProperty, "ThemeTextF2F2F2Brush");
        vertical.SetResourceReference(Border.BackgroundProperty, "ThemeTextF2F2F2Brush");
        plus.Children.Add(horizontal);
        plus.Children.Add(vertical);
        return plus;
    }

    private static Style CreateBareButtonStyle()
    {
        var template = new ControlTemplate(typeof(Button));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        template.VisualTree = presenter;

        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
        style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(Control.CursorProperty, System.Windows.Input.Cursors.Hand));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    private static Brush CheckBrush(Color color)
    {
        var luminance = (0.2126 * color.R) + (0.7152 * color.G) + (0.0722 * color.B);
        return luminance > 150 ? Brushes.Black : Brushes.White;
    }

    // theme-audit: Frozen swatch of a preset accent hex.
    private static SolidColorBrush Freeze(string hex)
    {
        var brush = new SolidColorBrush(Parse(hex));
        if (brush.CanFreeze)
        {
            brush.Freeze();
        }

        return brush;
    }

    private static Color Parse(string hex)
    {
        if (ThemeService.TryNormalizeHex(hex, out var normalized))
        {
            try
            {
                return (Color)ColorConverter.ConvertFromString(normalized);
            }
            catch
            {
            }
        }

        return ThemeService.ResourceColor("ThemeAccentColor");
    }
}
