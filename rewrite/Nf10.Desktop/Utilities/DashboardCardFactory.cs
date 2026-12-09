using System;
using System.Linq;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Controls.Primitives;
using Nf10.Core.Models;
using Nf10.Desktop.Services;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop;

internal static partial class DashboardCardFactory
{
    internal const string HeroSkeletonTag = "nf10-hero-skeleton";
    internal const string LatestSkeletonTag = "nf10-latest-skeleton";
    internal const string PopularSkeletonTag = "nf10-popular-skeleton";
    internal const string LatestChapterLabelTag = "nf10-latest-chapter-label";


    internal const double CardCornerRadiusValue = 6;
    internal const double ThumbCornerRadiusValue = 4;
    internal const double BadgeCornerRadiusValue = 6;
    internal const double CardHoverScale = 1.012;


    internal const double HeroCardHoverScale = 1.008;
    internal const double CardParallaxMaxOffset = 2.0;
    private const double CardTitleFontSize = 13.5;
    private const double CardSecondaryFontSize = 11;
    private const double CardTertiaryFontSize = 10;
    private const double CardBadgeFontSize = 10;

    private static readonly CornerRadius CardCornerRadius = new(CardCornerRadiusValue);
    private static readonly CornerRadius ThumbCornerRadius = new(ThumbCornerRadiusValue);
    private static readonly CornerRadius BadgeCornerRadius = new(BadgeCornerRadiusValue);
    private static readonly ControlTemplate FlatCardButtonTemplate = CreateFrozenFlatCardButtonTemplate();
    internal static ControlTemplate SharedFlatCardButtonTemplate => FlatCardButtonTemplate;


    internal static UIElement CreateHeroItem(
        MangaCard card,
        Func<string?, UIElement> createPosterImage,
        Func<MangaCard, Task> openSeriesAsync,
        Action<string?> onHoverBackdrop,
        Action<UIElement, double> attachHoverScaleAnimation,
        Action<MangaCard>? onPrefetchSeries = null)
    {
        var button = new Button
        {
            Width = HeroCardWidth,
            Height = HeroCardHeight,
            Margin = new Thickness(0, 0, 10, 0),
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            Template = FlatCardButtonTemplate,
            Tag = card,
            ClipToBounds = true,
        };

        var heroTitle = string.IsNullOrWhiteSpace(card.Title) ? "series" : card.Title;
        AutomationProperties.SetName(button, $"Open {heroTitle}");
        AutomationProperties.SetHelpText(button, "Open series details");
        ToolTipService.SetToolTip(button, heroTitle);

        var border = new Border
        {
            CornerRadius = CardCornerRadius,
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            
            
            Child = createPosterImage(card.ImageUrl),
        }.BindTheme(Border.BorderBrushProperty, "ThemeBorder292929Brush").BindTheme(Border.BackgroundProperty, "ThemeSurface141414Brush");
        SkeletonShimmerAnimator.BindRoundedClip(border);

        button.Content = border;
        button.MouseEnter += (_, _) =>
        {
            onHoverBackdrop(card.ImageUrl);
            onPrefetchSeries?.Invoke(card);
        };
        button.Click += async (_, _) =>
        {
            onPrefetchSeries?.Invoke(card);
            await openSeriesAsync(card);
        };
        CardFocusRing.Attach(button);


        RunOnFirstCardInteraction(button, () =>
        {
            attachHoverScaleAnimation(button, HeroCardHoverScale);
            button.ClipToBounds = true;
        });
        if (border.Child is UIElement heroVisual)
        {
            LazyAttachCardHoverParallax(button, heroVisual, border, CardParallaxMaxOffset);
        }
        return button;
    }

    internal static UIElement CreateLatestCard(
        MangaCard card,
        int column,
        bool isSearchModeActive,
        string sourceLabel,
        bool hasReadProgress,
        string? continueLabel,
        string? cachedLatestChapter,
        Func<string?, UIElement> createPosterImage,
        Func<MangaCard, Task> openSeriesAsync,
        Action<UIElement, double> attachHoverScaleAnimation,
        Action<Button> attachButtonRipple,
        Func<Border> createSweepOverlay,
        Action<Button, Border> attachOverlaySweep,
        Action<TextBlock> onLatestChapterTextCreated,
        Action<MangaCard>? onPrefetchSeries = null)
    {
        var button = new Button
        {
            Height = 98,
            ClipToBounds = true,
            Padding = new Thickness(0),
            
            
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Template = FlatCardButtonTemplate,
            Tag = card,
        }.BindTheme(Button.BackgroundProperty, "ThemeSurface141414Brush").BindTheme(Button.BorderBrushProperty, "ThemeBorder232323Brush");

        var latestTitle = string.IsNullOrWhiteSpace(card.Title) ? "series" : card.Title;
        AutomationProperties.SetName(button, $"Open {latestTitle}");
        AutomationProperties.SetHelpText(button, "Open series details");

        var row = new Grid { Margin = new Thickness(10, 8, 10, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });

        var thumbnail = new Border
        {
            Width = 60,
            Height = 80,
            CornerRadius = ThumbCornerRadius,
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            Child = createPosterImage(card.ImageUrl),
            VerticalAlignment = VerticalAlignment.Center,
        }.BindTheme(Border.BorderBrushProperty, "ThemeBorder292929Brush");
        SkeletonShimmerAnimator.BindRoundedClip(thumbnail);
        Grid.SetColumn(thumbnail, 0);
        row.Children.Add(thumbnail);

        var info = new StackPanel { Margin = new Thickness(0, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top };


        var titleTb = new TextBlock
        {
            Text = card.Title ?? string.Empty,
            FontSize = CardTitleFontSize,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0),
        }.BindTheme(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");

        var titleRow = new Grid();
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleTb.MinWidth = 0;
        Grid.SetColumn(titleTb, 0);
        titleRow.Children.Add(titleTb);

        if (hasReadProgress)
        {
            var continueLabelText = string.IsNullOrWhiteSpace(continueLabel) || string.Equals(continueLabel, "Continue", StringComparison.OrdinalIgnoreCase)
                ? "Continue"
                : (continueLabel.StartsWith("Continue", StringComparison.OrdinalIgnoreCase) ? continueLabel : $"Continue {continueLabel}");
            var continueText = new TextBlock
            {
                Text = continueLabelText,
                FontSize = CardBadgeFontSize,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            }.BindTheme(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
            var continueBadge = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(8, 0, 0, 0),
                MaxWidth = 120,
                ClipToBounds = true,
                Child = continueText,
            }.BindTheme(Border.BackgroundProperty, "ThemeSurface222222Brush").BindTheme(Border.BorderBrushProperty, "ThemeBorder3A3A3ABrush");
            continueText.MaxWidth = continueBadge.MaxWidth
                - continueBadge.Padding.Left - continueBadge.Padding.Right
                - continueBadge.BorderThickness.Left - continueBadge.BorderThickness.Right;
            Grid.SetColumn(continueBadge, 1);
            titleRow.Children.Add(continueBadge);
        }

        info.Children.Add(titleRow);

        var latestChapterText = new TextBlock
        {
            Tag = LatestChapterLabelTag,
            Text = FormatLatestChapterLabel(cachedLatestChapter),
            
            FontSize = CardSecondaryFontSize,
            Margin = new Thickness(0, 4, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        }.BindTheme(TextBlock.ForegroundProperty, "ThemeTextC7C7C7Brush");

        onLatestChapterTextCreated(latestChapterText);
        info.Children.Add(latestChapterText);


        info.Children.Add(new TextBlock
        {
            Text = isSearchModeActive ? $"{sourceLabel} • Search" : sourceLabel,
            
            FontSize = CardTertiaryFontSize,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        }.BindTheme(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush"));

        var latestInfoHost = new Grid { ClipToBounds = true, MinWidth = 0 };
        latestInfoHost.Children.Add(info);
        Grid.SetColumn(latestInfoHost, 2);
        row.Children.Add(latestInfoHost);

        var contentRoot = new Grid { ClipToBounds = true };
        contentRoot.Children.Add(row);

        button.Content = contentRoot;
        button.MouseEnter += (_, _) => onPrefetchSeries?.Invoke(card);
        button.Click += async (_, _) =>
        {
            onPrefetchSeries?.Invoke(card);
            await openSeriesAsync(card);
        };
        CardFocusRing.Attach(button);


        LazyAttachCardInteractions(button, contentRoot, createSweepOverlay, attachHoverScaleAnimation, attachButtonRipple, attachOverlaySweep);
        Grid.SetColumn(button, column);
        return button;
    }

    internal static UIElement CreatePopularItem(
        int rank,
        MangaCard card,
        string sourceLabel,
        string? cachedLatestChapter,
        Func<string?, UIElement> createPosterImage,
        Func<MangaCard, Task> openSeriesAsync,
        Action<UIElement, double> attachHoverScaleAnimation,
        Action<Button> attachButtonRipple,
        Func<Border> createSweepOverlay,
        Action<Button, Border> attachOverlaySweep,
        Action<TextBlock> onLatestChapterTextCreated,
        Action<MangaCard>? onPrefetchSeries = null)
    {
        var button = new Button
        {
            ClipToBounds = true,
            MinHeight = 88,
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(10, 6, 12, 6),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Template = FlatCardButtonTemplate,
            Tag = card,
        }.BindTheme(Button.BackgroundProperty, "ThemeSurface141414Brush").BindTheme(Button.BorderBrushProperty, "ThemeBorder232323Brush");

        var popularTitle = string.IsNullOrWhiteSpace(card.Title) ? "series" : card.Title;
        AutomationProperties.SetName(button, $"Open {popularTitle}");
        AutomationProperties.SetHelpText(button, "Open series details");

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });

        var rankText = new TextBlock
        {
            Text = rank.ToString(),
            FontSize = CardTitleFontSize,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        }.BindTheme(TextBlock.ForegroundProperty, "ThemeTextCFCFCFBrush");
        Grid.SetColumn(rankText, 0);
        row.Children.Add(rankText);

        var thumb = new Border
        {
            Width = 42,
            Height = 56,
            CornerRadius = ThumbCornerRadius,
            BorderThickness = new Thickness(1),
            Child = createPosterImage(card.ImageUrl),
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
        }.BindTheme(Border.BorderBrushProperty, "ThemeBorder292929Brush");
        SkeletonShimmerAnimator.BindRoundedClip(thumb);
        Grid.SetColumn(thumb, 1);
        row.Children.Add(thumb);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var popTitle = new TextBlock
        {
            Text = card.Title ?? string.Empty,
            FontSize = CardTitleFontSize,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        }.BindTheme(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        info.Children.Add(popTitle);


        info.Children.Add(new TextBlock
        {
            Text = sourceLabel,
            FontSize = CardTertiaryFontSize,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0),
        }.BindTheme(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush"));

        var (chapterLabel, updateTime) = SplitPopularChapterMeta(
            cachedLatestChapter ?? card.LatestChapterHint);

        var latestChapterText = new TextBlock
        {
            Tag = LatestChapterLabelTag,
            Text = chapterLabel,
            FontSize = CardSecondaryFontSize,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        }.BindTheme(TextBlock.ForegroundProperty, "ThemeTextC7C7C7Brush");
        info.Children.Add(latestChapterText);
        onLatestChapterTextCreated(latestChapterText);

        if (!string.IsNullOrWhiteSpace(updateTime))
        {
            info.Children.Add(new TextBlock
            {
                Text = updateTime,
                FontSize = CardTertiaryFontSize,
                Margin = new Thickness(0, 1, 0, 0),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            }.BindTheme(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush"));
        }

        var popularInfoHost = new Grid { ClipToBounds = true, MinWidth = 0 };
        popularInfoHost.Children.Add(info);
        Grid.SetColumn(popularInfoHost, 3);
        row.Children.Add(popularInfoHost);

        var contentRoot = new Grid { ClipToBounds = true };
        contentRoot.Children.Add(row);

        button.Content = contentRoot;
        button.MouseEnter += (_, _) => onPrefetchSeries?.Invoke(card);
        button.Click += async (_, _) =>
        {
            onPrefetchSeries?.Invoke(card);
            await openSeriesAsync(card);
        };
        CardFocusRing.Attach(button);


        LazyAttachCardInteractions(button, contentRoot, createSweepOverlay, attachHoverScaleAnimation, attachButtonRipple, attachOverlaySweep);
        return button;
    }

    internal static Border CreateHistoryContinuePill(string continueLabel, Brush background, Brush border, Brush foreground)
    {
        var continueText = new TextBlock
        {
            Text = continueLabel,
            Foreground = foreground,
            FontSize = 10,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        return new Border
        {
            Background = background,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(10, 0, 10, 9),
            MaxWidth = 160,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.Hand,
            Child = continueText,
        };
    }

    internal static Border CreateBookmarkContinueChip(string continueChipText, Brush background, Brush border, Brush foreground)
    {
        return new Border
        {
            Background = background,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 0, 4),
            MaxWidth = 190,
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = continueChipText,
                Foreground = foreground,
                FontSize = 10,
                FontWeight = FontWeights.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
            },
        };
    }


    [GeneratedRegex(@"\s+(\d+\s*(?:min|mins|minute|minutes|hr|hrs|hour|hours|d|day|days|w|week|weeks|mo|month|months|y|year|years)\s*ago|\d{4}-\d{2}-\d{2}|\d{1,2}/\d{1,2}/\d{2,4})$", RegexOptions.IgnoreCase)]
    private static partial Regex PopularChapterMetaAgoRegex();

    private static string FirstNonEmptyLine(string value)
    {
        var span = value.AsSpan();
        while (!span.IsEmpty)
        {
            var breakIndex = span.IndexOfAny('\r', '\n');
            var line = (breakIndex < 0 ? span : span[..breakIndex]).Trim();
            if (!line.IsEmpty)
            {
                return line.ToString();
            }

            if (breakIndex < 0)
            {
                break;
            }

            span = span[(breakIndex + 1)..];
        }

        return value.Trim();
    }

    private static (string ChapterLabel, string? UpdateTime) SplitPopularChapterMeta(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ("Latest: ...", null);
        }

        var trimmed = raw.Trim();

        if (trimmed.Contains('\n') || trimmed.Contains('\r') || trimmed.Length > 80)
        {
            var firstLine = FirstNonEmptyLine(trimmed);
            trimmed = firstLine.Length > 64 ? firstLine[..64].TrimEnd() + "…" : firstLine;
        }


        var sepIdx = trimmed.LastIndexOf(" · ", StringComparison.Ordinal);
        if (sepIdx < 0)
        {
            sepIdx = trimmed.LastIndexOf(" - ", StringComparison.Ordinal);
        }
        if (sepIdx < 0)
        {
            sepIdx = trimmed.LastIndexOf(" | ", StringComparison.Ordinal);
        }

        string chapterPart = trimmed;
        string? timePart = null;
        if (sepIdx > 0 && sepIdx < trimmed.Length - 3)
        {
            chapterPart = trimmed[..sepIdx].Trim();
            timePart = trimmed[(sepIdx + 3)..].Trim();

            if (timePart.Length > 28 || timePart.Contains("http", StringComparison.OrdinalIgnoreCase))
            {
                chapterPart = trimmed;
                timePart = null;
            }
        }


        if (timePart is null)
        {
            var agoMatch = PopularChapterMetaAgoRegex().Match(chapterPart);
            if (agoMatch.Success)
            {
                timePart = agoMatch.Groups[1].Value.Trim();
                chapterPart = chapterPart[..agoMatch.Index].Trim();
            }
        }

        var label = FormatLatestChapterLabel(chapterPart);
        if (label.Length > 42)
        {
            label = label[..42].TrimEnd() + "…";
        }

        return (label, timePart);
    }


    internal const double HeroCardWidth = 140;
    internal const double HeroCardHeight = 200;
    internal const double HeroSkeletonWidth = HeroCardWidth;
    internal const double HeroSkeletonHeight = HeroCardHeight;


    internal static int? HeroCoverDecodePixelWidth => 384;


    internal static int? ListThumbCoverDecodePixelWidth => 96;
    internal static int? LatestThumbCoverDecodePixelWidth => 128;
    internal static int? CardCoverDecodePixelWidth => 320;


    internal static int? SeriesCoverDecodePixelWidth => 1400;


    internal static int? AnimeCardCoverDecodePixelWidth => 640;

    internal static int? HeroBackdropDecodePixelWidth => 768;

    internal static UIElement CreateHeroSkeleton()
    {
        var root = new Border
        {
            Tag = HeroSkeletonTag,
            Width = HeroSkeletonWidth,
            Height = HeroSkeletonHeight,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = CardCornerRadius,
            ClipToBounds = true,
            
            BorderThickness = new Thickness(1),
            
        }.BindTheme(Border.BorderBrushProperty, "ThemeBorder292929Brush").BindTheme(Border.BackgroundProperty, "ThemeSurface141414Brush");

        var content = new Grid { ClipToBounds = true };


        var imagePlaceholder = new Border
        {
            VerticalAlignment = VerticalAlignment.Stretch,
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush");

        content.Children.Add(imagePlaceholder);


        var shimmer = CreateSlidingHeroShimmer();
        content.Children.Add(shimmer);

        root.Child = content;
        SkeletonShimmerAnimator.BindRoundedClip(root);
        return root;
    }

    private static Border CreateSlidingHeroShimmer() =>
        SkeletonShimmerAnimator.CreateSlidingOverlay(
            CardCornerRadius, HeroSkeletonWidth, opacity: 0.52,
            panelTag: SkeletonShimmerAnimator.ShimmerPanelHero);

    private static Border CreateSlidingCardShimmer(
        CornerRadius cornerRadius,
        double sweepWidth,
        double opacity = 0.50,
        string? panelTag = null)
        => SkeletonShimmerAnimator.CreateSlidingOverlay(cornerRadius, sweepWidth, opacity, panelTag: panelTag);

    internal static UIElement CreatePopularSkeleton()
    {
        var root = new Border
        {
            Tag = PopularSkeletonTag,
            Height = 88,
            MinHeight = 88,
            MaxHeight = 88,
            Margin = new Thickness(0, 0, 0, 8),
            BorderThickness = new Thickness(1),
            CornerRadius = CardCornerRadius,
            Padding = new Thickness(0),
            ClipToBounds = true,
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface141414Brush").BindTheme(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        var row = new Grid { Margin = new Thickness(10, 6, 12, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition());

        row.Children.Add(new Border
        {
            Width = 16,
            Height = 14,
            
            CornerRadius = new CornerRadius(3),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder292929Brush"));

        var thumb = new Border
        {
            Width = 42,
            Height = 56,
            CornerRadius = ThumbCornerRadius,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
        }.BindTheme(Border.BorderBrushProperty, "ThemeBorder292929Brush").BindTheme(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush");
        Grid.SetColumn(thumb, 1);
        row.Children.Add(thumb);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new Border
        {
            Height = 14,
            MaxWidth = 160,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 0, 6),
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder292929Brush"));
        info.Children.Add(new Border
        {
            Height = 12,
            MaxWidth = 80,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 0, 4),
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush"));
        info.Children.Add(new Border
        {
            Height = 10,
            MaxWidth = 90,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(3),
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush"));
        Grid.SetColumn(info, 3);
        row.Children.Add(info);

        var content = new Grid { ClipToBounds = true };
        content.Children.Add(row);

        var shimmer = CreateSlidingCardShimmer(CardCornerRadius, sweepWidth: 280, panelTag: SkeletonShimmerAnimator.ShimmerPanelPopular);
        content.Children.Add(shimmer);

        root.Child = content;
        SkeletonShimmerAnimator.BindRoundedClip(root);
        return root;
    }

    internal static Grid CreateLatestRowGrid(int columnCount)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 8), MinHeight = 104 };
        for (var c = 0; c < columnCount; c++)
        {
            if (c > 0)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            }

            row.ColumnDefinitions.Add(new ColumnDefinition());
        }

        return row;
    }

    internal static UIElement CreateLatestSkeleton()
    {

        var root = new Border
        {
            Tag = LatestSkeletonTag,
            Height = 98,
            
            
            BorderThickness = new Thickness(1),
            CornerRadius = CardCornerRadius,
            ClipToBounds = true,
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface141414Brush").BindTheme(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        var row = new Grid { Margin = new Thickness(10, 8, 10, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });

        var thumbSkeleton = new Border
        {
            Width = 60,
            Height = 80,
            CornerRadius = ThumbCornerRadius,
            
            BorderThickness = new Thickness(1),
            
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
        }.BindTheme(Border.BorderBrushProperty, "ThemeBorder292929Brush").BindTheme(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush");
        Grid.SetColumn(thumbSkeleton, 0);
        row.Children.Add(thumbSkeleton);

        var info = new StackPanel { Margin = new Thickness(0, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        info.Children.Add(new Border
        {
            Height = 16,
            MaxWidth = 155,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 0, 6),
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder292929Brush"));
        info.Children.Add(new Border
        {
            Height = 12,
            Width = 80,
            
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 0, 4),
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush"));
        info.Children.Add(new Border
        {
            Height = 10,
            Width = 90,
            
            CornerRadius = new CornerRadius(3),
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush"));
        Grid.SetColumn(info, 2);
        row.Children.Add(info);

        var content = new Grid { ClipToBounds = true };
        content.Children.Add(row);

        var shimmer = CreateSlidingCardShimmer(CardCornerRadius, sweepWidth: 360, panelTag: SkeletonShimmerAnimator.ShimmerPanelLatest);
        content.Children.Add(shimmer);

        root.Child = content;
        SkeletonShimmerAnimator.BindRoundedClip(root);
        return root;
    }

    internal static UIElement CreateSeriesChapterSkeletonItem()
    {

        var root = new Border
        {
            Height = 72,
            Margin = new Thickness(0, 0, 0, 10),
            
            
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            ClipToBounds = true,
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface111111Brush").BindTheme(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new Border
        {
            Height = 14,
            Width = 260,
            
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 0, 6),
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder292929Brush"));
        stack.Children.Add(new Border
        {
            Height = 10,
            Width = 120,
            
            CornerRadius = new CornerRadius(3),
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush"));

        var content = new Grid { ClipToBounds = true };
        content.Children.Add(stack);
        content.Children.Add(CreateSlidingCardShimmer(new CornerRadius(10), sweepWidth: 320, opacity: 0.50));
        root.Child = content;
        SkeletonShimmerAnimator.BindRoundedClip(root);
        return root;
    }


    internal static WrapPanel CreateBookmarkSkeletonWrap(int count, Thickness? margin = null)
    {
        var wrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = margin ?? new Thickness(0, 0, 0, 4),
        };

        for (var i = 0; i < count; i++)
        {
            wrap.Children.Add(CreateBookmarkSkeleton());
        }

        return wrap;
    }


    internal static UIElement CreateBookmarkSkeleton()
    {
        var root = new Border
        {
            Width = 210,
            MinHeight = 360,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 12, 12),
            
            
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            ClipToBounds = true,
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface101010Brush").BindTheme(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        var stack = new StackPanel { Orientation = Orientation.Vertical };
        var cover = new Border
        {
            Height = 260,
            CornerRadius = new CornerRadius(9, 9, 0, 0),
            ClipToBounds = true,
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush");
        SkeletonShimmerAnimator.BindRoundedClip(cover);
        stack.Children.Add(cover);


        var meta = new StackPanel { Margin = new Thickness(10, 8, 10, 8) };
        meta.Children.Add(new Border
        {
            Height = 17,

            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 0, 2),
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder292929Brush"));
        meta.Children.Add(new Border
        {
            Height = 14,
            Width = 110,
            HorizontalAlignment = HorizontalAlignment.Left,

            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 0, 6),
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder4A4A4ABrush"));
        meta.Children.Add(new Border
        {
            Height = 18,
            Width = 96,
            HorizontalAlignment = HorizontalAlignment.Left,

            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 2, 0, 4),
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder292929Brush"));
        meta.Children.Add(new Border
        {
            Height = 18,
            Width = 120,
            HorizontalAlignment = HorizontalAlignment.Left,

            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 0, 0, 4),
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder292929Brush"));
        stack.Children.Add(meta);

        var content = new Grid { ClipToBounds = true };
        content.Children.Add(stack);
        content.Children.Add(CreateSlidingCardShimmer(new CornerRadius(9), sweepWidth: 240, opacity: 0.48, panelTag: SkeletonShimmerAnimator.ShimmerPanelBookmark));
        root.Child = content;
        SkeletonShimmerAnimator.BindRoundedClip(root);
        return root;
    }


    internal static UIElement CreateHistorySkeleton()
    {


        var root = new Border
        {
            Width = 180,
            Margin = new Thickness(0, 0, 12, 12),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(0),
            ClipToBounds = true,
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface101010Brush").BindTheme(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        var stack = new StackPanel();
        var historyCover = new Border
        {
            Height = 260,
            CornerRadius = new CornerRadius(9, 9, 0, 0),
            ClipToBounds = true,
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface141414Brush");
        SkeletonShimmerAnimator.BindRoundedClip(historyCover);
        stack.Children.Add(historyCover);

        var meta = new StackPanel { Margin = new Thickness(10, 8, 10, 9) };
        meta.Children.Add(new Border
        {
            Height = 17,

            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 0, 3),
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder292929Brush"));
        meta.Children.Add(new Border
        {
            Height = 12,
            Width = 120,
            HorizontalAlignment = HorizontalAlignment.Left,

            CornerRadius = new CornerRadius(3),
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder4A4A4ABrush"));
        stack.Children.Add(meta);

        var content = new Grid { ClipToBounds = true };
        content.Children.Add(stack);
        content.Children.Add(CreateSlidingCardShimmer(new CornerRadius(9), sweepWidth: 260, opacity: 0.48, panelTag: SkeletonShimmerAnimator.ShimmerPanelHistory));
        root.Child = content;
        SkeletonShimmerAnimator.BindRoundedClip(root);
        return root;
    }


    internal static UIElement CreateReaderPageSkeletonPanel(double pageWidth)
    {
        pageWidth = Math.Max(320, pageWidth);
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };

        for (var i = 0; i < 3; i++)
        {
            stack.Children.Add(CreateReaderPageSkeleton(pageWidth, statusText: null, aspect: i == 1 ? 1.75 : 1.55));
        }

        var root = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(12, 24, 12, 24),
            Background = Brushes.Transparent,
        };
        root.Child = stack;
        return root;
    }


    internal static FrameworkElement CreateReaderPageSkeleton(
        double pageWidth,
        string? statusText = "Loading…",
        double aspect = 1.55)
    {
        pageWidth = Math.Max(280, pageWidth);
        var height = pageWidth * Math.Clamp(aspect, 1.2, 2.2);

        var root = new Border
        {
            Width = pageWidth,
            Height = height,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 8),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center,
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface141414Brush")
         .BindTheme(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        var bones = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(24),
        };
        bones.Children.Add(new Border
        {
            Height = 12,
            Width = Math.Min(220, pageWidth * 0.55),
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10),
            Opacity = 0.55,
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder292929Brush"));
        bones.Children.Add(new Border
        {
            Height = 10,
            Width = Math.Min(160, pageWidth * 0.4),
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10),
            Opacity = 0.4,
        }.BindTheme(Border.BackgroundProperty, "ThemeBorder232323Brush"));
        bones.Children.Add(new Border
        {
            Height = 10,
            Width = Math.Min(120, pageWidth * 0.32),
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Center,
            Opacity = 0.3,
        }.BindTheme(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush"));

        var status = new TextBlock
        {
            Tag = "reader-load-status",
            Text = string.IsNullOrWhiteSpace(statusText) ? "Loading…" : statusText,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 14, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = pageWidth - 32,
        };
        status.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        bones.Children.Add(status);

        var content = new Grid { ClipToBounds = true };
        content.Children.Add(bones);

        content.Children.Add(CreateSlidingCardShimmer(new CornerRadius(6), sweepWidth: pageWidth, opacity: 0.50));
        root.Child = content;
        SkeletonShimmerAnimator.BindRoundedClip(root);
        return root;
    }


    internal static FrameworkElement CreateSynopsisSkeleton(double maxWidth = 520)
    {
        var root = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 12, 0, 0),
        };

        double[] trailingMargins = [0, 0.08, 0.22, 0.45];
        var barHosts = new Border[trailingMargins.Length];
        for (var index = 0; index < trailingMargins.Length; index++)
        {
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(11) });
            if (index < trailingMargins.Length - 1)
            {
                root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
            }

            var barHost = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(3),
                ClipToBounds = true,
                Opacity = 0.65,
            }.BindTheme(Border.BackgroundProperty, "ThemeBorder282828Brush");
            barHosts[index] = barHost;
            Grid.SetRow(barHost, index * 2);

            var bar = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                CornerRadius = new CornerRadius(3),
                ClipToBounds = true,
            };

            var shimmer = SkeletonShimmerAnimator.CreateSlidingOverlay(
                new CornerRadius(3),
                estimatedWidth: Math.Max(80, maxWidth * (1 - trailingMargins[index])),
                opacity: 0.45);

            bar.Child = shimmer;
            barHost.Child = bar;
            SkeletonShimmerAnimator.BindRoundedClip(barHost);
            root.Children.Add(barHost);
        }

        void UpdateBarWidths(double width)
        {
            var available = width > 1 ? width : maxWidth;
            for (var index = 0; index < barHosts.Length; index++)
            {
                barHosts[index].Margin = new Thickness(0, 0, Math.Max(0, available * trailingMargins[index]), 0);
            }
        }

        root.SizeChanged += (_, args) =>
        {
            if (args.WidthChanged)
            {
                UpdateBarWidths(args.NewSize.Width);
            }
        };
        UpdateBarWidths(maxWidth);

        return root;
    }

    private static string FormatLatestChapterLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return "Latest: ...";
        }

        var trimmed = label.Trim();
        if (trimmed.Equals("...", StringComparison.Ordinal))
        {
            return "Latest: ...";
        }

        if (trimmed.StartsWith("Latest:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.Equals("Latest chapter...", StringComparison.OrdinalIgnoreCase))
        {
            return "Latest: ...";
        }

        return $"Latest: {trimmed}";
    }

    private static void LazyAttachCardHoverParallax(FrameworkElement trackingSurface, UIElement visual, Border shadowHost, double maxOffset)
    {
        MouseEventHandler? onFirstEnter = null;
        onFirstEnter = (_, _) =>
        {
            if (!trackingSurface.IsMouseOver || (trackingSurface is UIElement surfaceElement && MainWindow.IsInAnimatingScrollViewer(surfaceElement)))
            {
                return;
            }

            trackingSurface.MouseEnter -= onFirstEnter!;
            AttachCardHoverParallax(trackingSurface, visual, shadowHost, maxOffset);
            if (trackingSurface.IsMouseOver)
            {
                shadowHost.Effect = null;
                shadowHost.BindTheme(Border.BorderBrushProperty, "ThemeBorder3A3A3ABrush");
                BoostCoverRenderQuality(visual);
                BoostCoverRenderQuality(trackingSurface);
            }
        };
        trackingSurface.MouseEnter += onFirstEnter;
    }

    private static void RunOnFirstCardInteraction(Button button, Action attach)
    {
        MouseEventHandler? onFirstEnter = null;
        MouseButtonEventHandler? onFirstPress = null;
        void Detach()
        {
            if (onFirstEnter is not null)
            {
                button.MouseEnter -= onFirstEnter;
            }

            if (onFirstPress is not null)
            {
                button.PreviewMouseLeftButtonDown -= onFirstPress;
            }

            onFirstEnter = null;
            onFirstPress = null;
        }

        onFirstEnter = (_, _) =>
        {
            if (!button.IsMouseOver || MainWindow.IsInAnimatingScrollViewer(button))
            {
                return;
            }

            Detach();
            attach();
        };
        onFirstPress = (_, _) =>
        {
            Detach();
            attach();
        };
        button.MouseEnter += onFirstEnter;
        button.PreviewMouseLeftButtonDown += onFirstPress;
    }

    private static void LazyAttachCardInteractions(
        Button button,
        Grid contentRoot,
        Func<Border> createSweepOverlay,
        Action<UIElement, double> attachHoverScaleAnimation,
        Action<Button> attachButtonRipple,
        Action<Button, Border> attachOverlaySweep)
    {
        RunOnFirstCardInteraction(button, () =>
        {
            attachHoverScaleAnimation(button, CardHoverScale);


            button.ClipToBounds = true;
            attachButtonRipple(button);
            var sweepOverlay = createSweepOverlay();
            contentRoot.Children.Add(sweepOverlay);
            attachOverlaySweep(button, sweepOverlay);
        });
    }

    private static void AttachCardHoverParallax(FrameworkElement trackingSurface, UIElement visual, Border shadowHost, double maxOffset)
    {
        if (!MainWindow.ShouldRunDecorativeAnimations)
        {
            return;
        }

        if (visual.RenderTransform is not TranslateTransform translate)
        {
            translate = new TranslateTransform(0, 0);
            visual.RenderTransform = translate;
        }

        var lastParallaxUpdateUtc = DateTime.MinValue;
        var lastAppliedX = 0.0;
        var lastAppliedY = 0.0;
        const double minUpdateIntervalMs = 32.0;
        const double minDelta = 0.08;

        trackingSurface.MouseMove += (_, args) =>
        {
            if (!MainWindow.ShouldRunDecorativeAnimations)
            {
                return;
            }

            if (!trackingSurface.IsVisible || !trackingSurface.IsMouseOver)
            {
                return;
            }

            if (trackingSurface.ActualWidth <= 0 || trackingSurface.ActualHeight <= 0)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if ((now - lastParallaxUpdateUtc).TotalMilliseconds < minUpdateIntervalMs)
            {
                return;
            }

            var point = args.GetPosition(trackingSurface);
            var normalizedX = (point.X / trackingSurface.ActualWidth) - 0.5;
            var normalizedY = (point.Y / trackingSurface.ActualHeight) - 0.5;

            var nextX = -normalizedX * maxOffset * 2;
            var nextY = -normalizedY * maxOffset * 2;
            if (Math.Abs(nextX - lastAppliedX) < minDelta && Math.Abs(nextY - lastAppliedY) < minDelta)
            {
                return;
            }

            lastParallaxUpdateUtc = now;
            lastAppliedX = nextX;
            lastAppliedY = nextY;
            translate.X = nextX;
            translate.Y = nextY;
        };

        trackingSurface.MouseEnter += (_, _) =>
        {

            shadowHost.Effect = null;
            shadowHost.BindTheme(Border.BorderBrushProperty, "ThemeBorder3A3A3ABrush");
            BoostCoverRenderQuality(visual);
            BoostCoverRenderQuality(trackingSurface);
        };

        trackingSurface.MouseLeave += (_, _) =>
        {
            lastParallaxUpdateUtc = DateTime.MinValue;
            lastAppliedX = 0.0;
            lastAppliedY = 0.0;

            shadowHost.BindTheme(Border.BorderBrushProperty, "ThemeBorder292929Brush");
            
            shadowHost.Effect = null;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            MainWindow.SafeBeginAnimation(translate, TranslateTransform.XProperty, new DoubleAnimation(translate.X, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
            MainWindow.SafeBeginAnimation(translate, TranslateTransform.YProperty, new DoubleAnimation(translate.Y, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        };
    }

    private static void BoostCoverRenderQuality(UIElement? root)
    {
        if (root is null)
        {
            return;
        }

        RenderOptions.SetBitmapScalingMode(root, BitmapScalingMode.Fant);
        RenderOptions.SetCachingHint(root, CachingHint.Unspecified);

        if (root is Image image)
        {
            image.CacheMode = null;
            return;
        }

        if (root is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is UIElement childElement)
                {
                    BoostCoverRenderQuality(childElement);
                }
            }
        }
    }

    private static ControlTemplate CreateFrozenFlatCardButtonTemplate()
    {

        return BuildFlatCardButtonTemplate();
    }

    internal static ControlTemplate BuildFlatCardButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));

        var borderFactory = new FrameworkElementFactory(typeof(RoundedClipBorder), "CardBorder");
        borderFactory.SetValue(Border.CornerRadiusProperty, CardCornerRadius);
        borderFactory.SetBinding(Border.BackgroundProperty,
            new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        borderFactory.SetBinding(Border.BorderBrushProperty,
            new System.Windows.Data.Binding("BorderBrush") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        borderFactory.SetBinding(Border.BorderThicknessProperty,
            new System.Windows.Data.Binding("BorderThickness") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });

        var contentPresenter = new FrameworkElementFactory(typeof(ContentPresenter));
        contentPresenter.SetValue(FrameworkElement.MarginProperty, new TemplateBindingExtension(Control.PaddingProperty));
        contentPresenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        contentPresenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Stretch);

        borderFactory.AppendChild(contentPresenter);

        var rootFactory = new FrameworkElementFactory(typeof(Grid));
        rootFactory.AppendChild(borderFactory);


        var focusRingFactory = new FrameworkElementFactory(typeof(Border), "FocusRing");
        focusRingFactory.SetValue(Border.CornerRadiusProperty, CardCornerRadius);
        focusRingFactory.SetValue(Border.BorderThicknessProperty, new Thickness(2));
        focusRingFactory.SetResourceReference(Border.BorderBrushProperty, "ThemeInputFocusBorderBrush");
        focusRingFactory.SetValue(Border.MarginProperty, new Thickness(1));
        focusRingFactory.SetValue(Border.OpacityProperty, 0.0);
        focusRingFactory.SetValue(Border.IsHitTestVisibleProperty, false);
        rootFactory.AppendChild(focusRingFactory);

        template.VisualTree = rootFactory;

        var keyboardFocusTrigger = new MultiTrigger();
        keyboardFocusTrigger.Conditions.Add(new System.Windows.Condition(UIElement.IsKeyboardFocusedProperty, true));
        keyboardFocusTrigger.Conditions.Add(new System.Windows.Condition(CardFocusRing.IsPointerHoldFocusProperty, false));
        keyboardFocusTrigger.Setters.Add(new Setter(Border.OpacityProperty, 1.0, "FocusRing"));
        template.Triggers.Add(keyboardFocusTrigger);

        return template;
    }
}

internal static class ThemeBindingExtensions
{
    public static T BindTheme<T>(this T element, DependencyProperty property, string resourceKey) where T : DependencyObject
    {
        if (element is FrameworkElement fe) fe.SetResourceReference(property, resourceKey);
        else if (element is FrameworkContentElement fce) fce.SetResourceReference(property, resourceKey);
        return element;
    }
}
