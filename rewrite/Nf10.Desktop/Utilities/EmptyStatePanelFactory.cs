using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;


internal static class EmptyStatePanelFactory
{
    private static readonly Thickness DefaultMargin = new(2, 8, 2, 0);
    private static readonly Geometry ErrorIconGeometry = FreezeIcon("M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm1 15h-2v-2h2v2zm0-4h-2V7h2v6z");
    private static readonly Geometry SearchIconGeometry = FreezeIcon("M15.5 14h-.79l-.28-.27A6.471 6.471 0 0 0 16 9.5 6.5 6.5 0 1 0 9.5 16c1.61 0 3.09-.59 4.23-1.57l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0C7.01 14 5 11.99 5 9.5S7.01 5 9.5 5 14 7.01 14 9.5 11.99 14 9.5 14z");

    private static Geometry FreezeIcon(string data)
    {
        var geometry = Geometry.Parse(data);
        if (geometry.CanFreeze)
        {
            geometry.Freeze();
        }

        return geometry;
    }

    public static FrameworkElement CreateOfflineMain(
        (string Label, Action Handler)? viewDownloadsAction = null)
        => CreateCenteredEmptyState(
            eyebrow: "Offline",
            title: UiCopy.OfflineHomeTitle,
            detail: UiCopy.OfflineHomeDetail,
            action: viewDownloadsAction);


    public static FrameworkElement CreateDownloadedEmpty(
        (string Label, Action Handler)? action = null)
        => CreateCenteredEmptyState(
            eyebrow: "Downloaded",
            title: UiCopy.DownloadedEmptyTitle,
            detail: UiCopy.DownloadedEmptyDetail,
            action: action);

    private static FrameworkElement CreateCenteredEmptyState(
        string eyebrow,
        string title,
        string detail,
        (string Label, Action Handler)? action = null)
    {

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 440,
        };

        var eyebrowBlock = new TextBlock
        {
            Text = eyebrow,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10),
        };
        eyebrowBlock.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        stack.Children.Add(eyebrowBlock);

        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        stack.Children.Add(titleBlock);

        var detailBlock = new TextBlock
        {
            Text = detail,
            FontSize = 13,
            LineHeight = 20,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, action.HasValue ? 18 : 0),
        };
        detailBlock.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
        stack.Children.Add(detailBlock);

        if (action.HasValue)
        {
            var act = action.Value;
            var primary = new Button
            {
                Content = act.Label,
                Padding = new Thickness(18, 9, 18, 9),
                FontSize = 13,
                Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Center,
                MinWidth = 140,
            };
            primary.SetResourceReference(FrameworkElement.StyleProperty, "LatestAuxActionButtonStyle");
            primary.Click += (_, __) => act.Handler();
            stack.Children.Add(primary);
        }

        var border = new Border
        {
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(28, 40, 28, 40),
            Margin = new Thickness(2, 20, 2, 16),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            Child = stack,
        };
        border.SetResourceReference(Border.BackgroundProperty, "ThemeSurface0A0A0ABrush");

        AutomationProperties.SetName(border, title);
        AutomationProperties.SetHelpText(border, detail);

        if (!UserPreferencesService.Instance.ReduceMotion && !MainWindow.GlobalAnimationsPaused)
        {
            border.Opacity = 0.0;
            MainWindow.SafeBeginAnimation(border, UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            border.Opacity = 1.0;
        }

        return border;
    }

    public static FrameworkElement CreateInline(
        string title,
        string? detail = null,
        Thickness? margin = null,
        bool isError = false,
        (string Label, Action Handler)? action = null,
        string? illustrationPackUri = null,
        bool centerContent = false)
    {
        var resolvedTitle = string.IsNullOrWhiteSpace(title) ? "Nothing here" : title.Trim();

        var stack = new StackPanel
        {
            HorizontalAlignment = centerContent ? HorizontalAlignment.Center : HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
        };

        if (!string.IsNullOrWhiteSpace(illustrationPackUri))
        {
            try
            {
                var image = new Image
                {
                    Source = new BitmapImage(new Uri(illustrationPackUri, UriKind.Absolute)),
                    Width = centerContent ? 280 : 220,
                    Height = centerContent ? 280 : 220,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = centerContent ? HorizontalAlignment.Center : HorizontalAlignment.Left,
                    Margin = new Thickness(0, 0, 0, 14),
                    SnapsToDevicePixels = true,
                    UseLayoutRounding = true,
                };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                stack.Children.Add(image);
            }
            catch
            {
                stack.Children.Add(CreateIcon(isError));
            }
        }
        else
        {
            stack.Children.Add(CreateIcon(isError));
        }

        var titleBlock = CreateTitleText(resolvedTitle, isError);
        if (centerContent)
        {
            titleBlock.TextAlignment = TextAlignment.Center;
            titleBlock.HorizontalAlignment = HorizontalAlignment.Stretch;
            titleBlock.FontSize = 18;
        }

        stack.Children.Add(titleBlock);

        if (!string.IsNullOrWhiteSpace(detail))
        {
            var detailBlock = CreateDetailText(detail.Trim());
            if (centerContent)
            {
                detailBlock.TextAlignment = TextAlignment.Center;
                detailBlock.HorizontalAlignment = HorizontalAlignment.Stretch;
                detailBlock.MaxWidth = 420;
            }

            stack.Children.Add(detailBlock);
        }

        bool hasAction = action.HasValue;
        if (!isError && !LooksLikeErrorDetail(detail) && !hasAction && string.IsNullOrWhiteSpace(illustrationPackUri))
        {
            var hint = new TextBlock
            {
                Text = "Try refreshing the source or switching feeds.",
                FontSize = 11,
                Margin = new Thickness(0, 8, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.85,
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
            stack.Children.Add(hint);
        }

        if (hasAction && action is { } act)
        {
            var actionBtn = new Button
            {
                Content = act.Label,
                Margin = new Thickness(0, 16, 0, 0),
                HorizontalAlignment = centerContent ? HorizontalAlignment.Center : HorizontalAlignment.Left,
                Padding = new Thickness(18, 8, 18, 8),
                MinHeight = 32,
                FontSize = 12,
                Cursor = Cursors.Hand,
            };
            actionBtn.SetResourceReference(FrameworkElement.StyleProperty, "LatestAuxActionButtonStyle");
            actionBtn.Click += (_, __) => act.Handler();
            stack.Children.Add(actionBtn);
        }

        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(centerContent ? 24 : 18, centerContent ? 22 : 16, centerContent ? 24 : 18, centerContent ? 22 : 16),
            Margin = margin ?? DefaultMargin,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            ClipToBounds = true,
            Child = stack,
        };
        border.SetResourceReference(Border.BackgroundProperty, "ThemeSurface101010Brush");
        border.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        AutomationProperties.SetName(border, resolvedTitle);
        AutomationProperties.SetHelpText(border, detail ?? (isError ? "Error state" : "Empty state"));

        if (!UserPreferencesService.Instance.ReduceMotion && !MainWindow.GlobalAnimationsPaused)
        {
            border.Opacity = 0.0;
            MainWindow.SafeBeginAnimation(border, UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            border.Opacity = 1.0;
        }

        return border;
    }

    private static bool LooksLikeErrorDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return false;
        return detail.Contains("fail", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("error", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("could not", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("unable", StringComparison.OrdinalIgnoreCase);
    }

    private static FrameworkElement CreateIcon(bool isError)
    {
        var badge = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 10),
        };
        badge.SetResourceReference(Border.BackgroundProperty, "ThemeSurface141414Brush");
        badge.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder282828Brush");
        badge.BorderThickness = new Thickness(1);

        var path = new System.Windows.Shapes.Path
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
        };

        if (isError)
        {
            path.Data = ErrorIconGeometry;
            path.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "ThemeStatusErrorBrush");
        }
        else
        {
            path.Data = SearchIconGeometry;
            path.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "ThemeTextCFCFCFBrush");
        }

        badge.Child = path;
        return badge;
    }

    private static TextBlock CreateTitleText(string title, bool isError)
    {
        var block = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Left,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 2, 0, 0),
        };
        block.SetResourceReference(
            TextBlock.ForegroundProperty,
            isError ? "ThemeStatusErrorBrush" : "ThemeTextF2F2F2Brush");
        return block;
    }

    private static TextBlock CreateDetailText(string detail)
    {
        var block = new TextBlock
        {
            Text = detail,
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Left,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
        return block;
    }
}
