using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Effects;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Reflection;
using WinForms = System.Windows.Forms;
using Nf10.Core.Bridge;
using Nf10.Core.Models;
using Nf10.Core.Services;
using Nf10.Desktop.Services;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop;

public partial class MainWindow
{
    private bool _heroRailSuppressNextClick;

private void EnsureHeroAutoScrollRunning()
    {
        if (_isWindowClosed || !TryGetActiveHorizontalAutoScrollRail(out var scrollViewer, out _, out _, out _))
        {
            StopHeroAutoScroll();
            return;
        }

        var sw = scrollViewer.ScrollableWidth;
        if (!double.IsFinite(sw) || sw <= 1)
        {
            if (scrollViewer.ActualWidth <= 0)
            {
                StopHeroAutoScroll();
                return;
            }


            if (!_heroAutoScrollLayoutNudgeQueued)
            {
                _heroAutoScrollLayoutNudgeQueued = true;
                Dispatcher.BeginInvoke(() =>
                {
                    _heroAutoScrollLayoutNudgeQueued = false;
                    if (_isWindowClosed ||
                        !TryGetActiveHorizontalAutoScrollRail(out var sv, out _, out _, out _))
                    {
                        return;
                    }

                    if (sv.ScrollableWidth > 1)
                    {
                        ResumeHeroAutoScroll();
                    }
                }, DispatcherPriority.ContextIdle);
            }

            return;
        }

        ResumeHeroAutoScroll();
    }

    private void ShowDashboardEmptyState(string? title = null, string? detail = null, bool isError = false, (string Label, Action Handler)? action = null)
    {
        StopHeroAutoScroll();
        _heroManualScrollTimer?.Stop();
        _heroManualScrollTimer = null;

        _latestItems.Clear();
        _popularItems.Clear();
        UiCts.CancelAndClear(ref _populateLatestChapterLabelsCts);
        UiCts.CancelAndClear(ref _animeSeasonLabelEnrichmentCts);
        _latestChapterTextBlocks.Clear();
        if (HeroRailPanel is not null)
        {
            HeroRailPanel.Children.Clear();
        }
        if (HeroRailContainer is not null)
        {
            HeroRailContainer.Visibility = Visibility.Collapsed;
        }
        SetHeroBackdrop(null);
        if (TopLoadingBar is not null)
        {
            TopLoadingBar.Visibility = Visibility.Collapsed;
        }


        if (LatestPanel is not null)
        {
            ScrollViewer.SetVerticalScrollBarVisibility(LatestPanel, ScrollBarVisibility.Auto);
        }
        if (PopularPanel is not null)
        {
            ScrollViewer.SetVerticalScrollBarVisibility(PopularPanel, ScrollBarVisibility.Auto);
        }

        bool hasFailKeyword = !string.IsNullOrWhiteSpace(detail) && detail.IndexOf("fail", StringComparison.OrdinalIgnoreCase) >= 0;
        var resolvedIsError = isError || (!string.IsNullOrWhiteSpace(title) &&
            (title == UiCopy.HomeFeedErrorTitle || hasFailKeyword));
        var emptyPanel = EmptyStatePanelFactory.CreateInline(
            title ?? UiCopy.HomeFeedEmptyTitle,
            detail ?? UiCopy.HomeFeedEmptyDetail(SiteNameHelper.FormatDisplayName(_currentSite)),
            isError: resolvedIsError,
            action: action);
        _latestItems.Add(emptyPanel);

        var popularNote = new TextBlock
        {
            Text = "No popular titles right now.",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 8, 2, 0),
            Opacity = 0.85,
        };
        popularNote.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        _popularItems.Add(popularNote);
    }

    private void UpdateSearchProgressIndicator()
    {
        if (SearchProgressTrack is null || SearchProgressFill is null)
        {
            return;
        }

        double progress;
        if (_searchTotalSources > 0)
        {
            progress = Math.Clamp((double)_searchCompletedSources / Math.Max(1, _searchTotalSources), 0, 1);
        }
        else
        {
            progress = _searchInProgress ? 0.08 : 0.0;
        }

        var target = SearchProgressTrack.ActualWidth * progress;

        SearchProgressFill.Width = target;
    }

    private int BeginViewTransition()
    {
        return ++_viewTransitionVersion;
    }

    private static int GetDashboardSectionOrder(DashboardSectionMode section) => section switch
    {
        DashboardSectionMode.Home => 0,
        DashboardSectionMode.Bookmarks => 1,
        DashboardSectionMode.History => 2,
        DashboardSectionMode.Downloaded => 3,
        DashboardSectionMode.Insights => 4,
        _ => 0,
    };

    private void PrepareViewTransitionDirection(DashboardSectionMode nextSection, int? overrideDirection = null)
    {
        if (overrideDirection is int direction)
        {
            _viewTransitionDirection = direction;
            return;
        }

        var delta = GetDashboardSectionOrder(nextSection) - GetDashboardSectionOrder(_dashboardSection);
        _viewTransitionDirection = delta switch
        {
            > 0 => 1,
            < 0 => -1,
            _ => 0,
        };
    }

    private static TranslateTransform EnsureElementTranslateTransform(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform existing)
        {
            return existing;
        }

        var created = new TranslateTransform();
        element.RenderTransform = created;
        return created;
    }

    private void AnimateViewDirectionalEnter(UIElement element, TranslateTransform? translate, int direction, int durationMs = UiMotionViewMs)
    {
        if (!ShouldAnimateViewTransition(true))
        {
            ResetTranslateY(translate);
            if (translate is not null)
            {
                translate.BeginAnimation(TranslateTransform.XProperty, null);
                translate.X = 0;
            }

            return;
        }

        translate ??= EnsureElementTranslateTransform(element);
        translate.BeginAnimation(TranslateTransform.XProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);

        var fromX = direction > 0 ? UiMotionDirectionalOffset : direction < 0 ? -UiMotionDirectionalOffset : 0;
        var fromY = direction == 0 ? UiMotionEntryOffset : 4;

        translate.X = fromX;
        translate.Y = fromY;

        var ease = Application.Current?.FindResource("EaseOutCubic") as CubicEase
            ?? new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(durationMs);

        if (Math.Abs(fromX) > 0.01)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fromX, 0, duration)
            {
                EasingFunction = ease,
            });
        }

        if (Math.Abs(fromY) > 0.01)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, duration)
            {
                EasingFunction = ease,
            });
        }
    }

    private void MarkSeriesDrillInTransition()
    {
        _viewTransitionDirection = 1;
    }

    private void MarkSeriesBackTransition()
    {
        _viewTransitionDirection = -1;
    }


    private static CubicEase EaseInCubic()
    {
        return new CubicEase { EasingMode = EasingMode.EaseIn };
    }

    private static void FadeInElement(UIElement element, int durationMs = UiMotionViewMs)
    {


        var from = element.Opacity;
        try { element.BeginAnimation(OpacityProperty, null); } catch { }
        element.Visibility = Visibility.Visible;
        element.Opacity = 1;
        var ease = Application.Current?.FindResource("EaseOutCubic") as CubicEase
            ?? new CubicEase { EasingMode = EasingMode.EaseOut };
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(from < 0.01 ? 0 : from, 1, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        });
    }

    private void FadeOutElement(
        UIElement element,
        int transitionVersion,
        Action? afterCollapse = null,
        int durationMs = UiMotionNormalMs)
    {
        if (element.Visibility != Visibility.Visible)
        {
            try { element.BeginAnimation(OpacityProperty, null); } catch { }
            element.Opacity = 0;
            element.Visibility = Visibility.Collapsed;
            if (transitionVersion == _viewTransitionVersion)
            {
                afterCollapse?.Invoke();
            }
            return;
        }


        var from = element.Opacity;
        try { element.BeginAnimation(OpacityProperty, null); } catch { }
        element.Opacity = from;

        var fade = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        fade.Completed += (_, _) =>
        {


            if (transitionVersion != _viewTransitionVersion)
            {
                return;
            }

            try { element.BeginAnimation(OpacityProperty, null); } catch { }
            element.Visibility = Visibility.Collapsed;
            element.Opacity = 0;
            afterCollapse?.Invoke();
        };
        element.BeginAnimation(OpacityProperty, fade);
    }

    private static void ShowElementInstant(UIElement element)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Visibility = Visibility.Visible;
        element.Opacity = 1;
    }

    private void EnsureDashboardChromeVisible()
    {

        if (!ShouldShowHomeDashboardChrome())
        {

            if (IsSeriesViewActive() || IsInsightsViewActive() || IsProfileViewActive() || _isBookmarksDashboardActive || _isSearchModeActive)
            {
                HideHeroRailInstant();
                StopHeroAutoScroll();
            }

            return;
        }

        ShowElementInstant(DashboardGrid);
        ResetTranslateY(DashboardGridTranslate);
        if (HeroRailPanel.Children.Count > 0)
        {
            ShowHeroRailInstant();
            ResetTranslateY(HeroRailTranslate);
            EnsureHeroAutoScrollRunning();
        }
        else
        {
            HideHeroRailInstant();
            StopHeroAutoScroll();
        }
    }

    private static void HideElementInstant(UIElement element, Action? afterCollapse = null)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 0;
        element.Visibility = Visibility.Collapsed;
        afterCollapse?.Invoke();
    }

    private static void ResetTranslateY(TranslateTransform? transform)
    {
        if (transform is null)
        {
            return;
        }

        transform.BeginAnimation(TranslateTransform.YProperty, null);
        transform.Y = 0;
    }

    private bool HasCachedHomeDashboardPanels()
    {
        return HasRenderedHomeDashboardCards();
    }

    private bool HasValidCachedHomeDashboardPanels()
    {
        if (!HasCachedHomeDashboardPanels())
        {
            return false;
        }

        var homeFingerprint = DashboardRenderer.BuildLayoutFingerprint(isSearchModeActive: false);
        return string.Equals(_lastDashboardLayoutFingerprint, homeFingerprint, StringComparison.Ordinal);
    }


    private bool HasValidCachedSearchDashboardPanels()
    {
        if (!_isSearchModeActive || IsDashboardShowingLoadingSkeletons())
        {
            return false;
        }

        if (LatestSectionTitle is null
            || !LatestSectionTitle.Text.StartsWith("Search", StringComparison.OrdinalIgnoreCase))
        {

            if (CountLatestPanelCards() <= 0 && !_searchHasRenderedResults)
            {
                return false;
            }
        }

        if (CountLatestPanelCards() > 0 || _searchHasRenderedResults)
        {
            return true;
        }

        return false;
    }

    private bool HasRenderedHomeDashboardCards()
    {
        if (IsDashboardShowingLoadingSkeletons())
        {
            return false;
        }


        if (_dashboardSection != DashboardSectionMode.Home)
        {
            return false;
        }

        if (LatestSectionTitle is null || !string.Equals(LatestSectionTitle.Text, "Latest Updates", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }


        if ((_popularItems is null || _popularItems.Count == 0) &&
            (HeroRailPanel is null || HeroRailPanel.Children.Count == 0))
        {
            return false;
        }

        return CountLatestPanelCards() > 0;
    }

    private bool HasCachedBookmarkDashboardPanels()
    {

        try
        {
            return _isBookmarksDashboardActive
                   && BookmarkCardsList.Items.Count > 0
                   && LatestSectionTitle.Text.StartsWith("Bookmarks", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private bool HasCachedHistoryDashboardPanels()
    {
        return _latestItems.Count > 0 &&
               LatestSectionTitle.Text.StartsWith("History", StringComparison.OrdinalIgnoreCase);
    }

    private bool HasCachedDownloadedDashboardPanels()
    {
        return _latestItems.Count > 0 &&
               (string.Equals(LatestSectionTitle.Text, "Downloaded Manga", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(LatestSectionTitle.Text, "Downloaded", StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldAnimateViewTransition(bool animateRequested)
    {
        return animateRequested && ShouldRunDecorativeAnimations;
    }

    private void ApplySearchLayoutForDashboardRestore()
    {
        if (_searchInProgress)
        {
            CancelActiveSearch();

        }

        if (_isSearchModeActive)
        {
            SetSearchModeLayout(active: true, animate: false);
            HideHeroRailInstant();
            StopHeroAutoScroll();
        }
        else
        {
            SetSearchModeLayout(active: false, animate: false);
        }
    }

private void StopHeroAutoScroll()
    {
        _heroAutoScrollPausedByHover = false;
        CancelHeroAutoScrollEdgeResume();
        DetachHeroAutoScrollRenderingLoop();
        _heroAutoScrollVelocity = 0;
        _heroAutoScrollLastPhysicsUtc = DateTime.MinValue;
        _heroAutoScrollLastLayoutScrollableWidth = double.NaN;
        _heroAutoScrollLastChildCount = -1;
        _heroAutoScrollSuppressLayoutNudgeUntilUtc = DateTime.MinValue;
        _heroAutoScrollLayoutNudgeQueued = false;
    }


    private static void AttachDashboardListHoverScale(UIElement element, double hoverScale)
        => AttachHoverScaleAnimation(element, hoverScale, enableHoverShadow: false);


    internal static bool IsInAnimatingScrollViewer(UIElement element)
    {
        DependencyObject? current = element;
        while (current is not null)
        {
            if (current is ScrollViewer viewer && SmoothScroll.IsAnimating(viewer))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current)
                ?? LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static void AttachHoverScaleAnimation(UIElement element, double hoverScale, bool enableHoverShadow = false)
    {

        hoverScale = Math.Clamp(hoverScale, 1.0, 1.02);
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        var scale = new ScaleTransform(1, 1);
        var existingTransform = element.RenderTransform;
        if (existingTransform is null || existingTransform == Transform.Identity)
        {
            element.RenderTransform = scale;
        }
        else
        {
            var transforms = new TransformGroup();
            transforms.Children.Add(existingTransform);
            transforms.Children.Add(scale);
            element.RenderTransform = transforms;
        }

        if (element is FrameworkElement fe)
        {
            fe.ClipToBounds = false;
        }

        element.MouseEnter += (_, _) =>
        {
            if (!ShouldRunDecorativeAnimations || IsInAnimatingScrollViewer(element))
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = 1;
                scale.ScaleY = 1;
                if (element.Effect is DropShadowEffect)
                {
                    element.Effect = null;
                }

                return;
            }

            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(hoverScale, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(hoverScale, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });

            if (enableHoverShadow && (RenderCapability.Tier >> 16) > 0)
            {
                if (element.Effect is not DropShadowEffect dropShadow)
                {
                    dropShadow = new DropShadowEffect
                    {
                        Color = Application.Current?.TryFindResource("ThemePrimaryBlackColor") is Color themeBlack ? themeBlack : Color.FromRgb(0x0A, 0x0A, 0x0A),
                        Direction = 270,
                        ShadowDepth = 0,
                        BlurRadius = 0,
                        Opacity = 0,

                        RenderingBias = RenderingBias.Performance,
                    };
                    element.Effect = dropShadow;
                }
                

                dropShadow.BeginAnimation(DropShadowEffect.BlurRadiusProperty, new DoubleAnimation(8, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
                dropShadow.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(0.22, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
                dropShadow.BeginAnimation(DropShadowEffect.ShadowDepthProperty, new DoubleAnimation(2, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            }
        };

        element.MouseLeave += (_, _) =>
        {
            if (!ShouldRunDecorativeAnimations || IsInAnimatingScrollViewer(element))
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = 1;
                scale.ScaleY = 1;
                if (element.Effect is DropShadowEffect)
                {
                    element.Effect = null;
                }

                return;
            }

            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });

            if (element.Effect is DropShadowEffect dropShadow)
            {
                var fadeAnim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
                fadeAnim.Completed += (s, ev) =>
                {
                    if (!element.IsMouseOver && element.Effect == dropShadow)
                    {
                        element.Effect = null;
                    }
                };
                dropShadow.BeginAnimation(DropShadowEffect.BlurRadiusProperty, fadeAnim);
                dropShadow.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
                dropShadow.BeginAnimation(DropShadowEffect.ShadowDepthProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            }
        };


        element.PreviewMouseDown += (_, __) =>
        {
            if (!ShouldRunDecorativeAnimations)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = 1;
                scale.ScaleY = 1;
                return;
            }

            var pressScale = hoverScale * 0.965;
            var press = new DoubleAnimation(pressScale, TimeSpan.FromMilliseconds(50)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, press);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, press.Clone());
        };
        element.PreviewMouseUp += (_, __) =>
        {
            if (!ShouldRunDecorativeAnimations)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = 1;
                scale.ScaleY = 1;
                return;
            }

            var release = new DoubleAnimation(hoverScale, TimeSpan.FromMilliseconds(110)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, release);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, release.Clone());
        };
    }

    private static void AnimatePanelFadeIn(UIElement panel, int delayMs)
    {
        if (!ShouldRunDecorativeAnimations)
        {
            panel.BeginAnimation(OpacityProperty, null);
            panel.Opacity = 1;
            return;
        }

        panel.BeginAnimation(OpacityProperty, null);
        panel.Opacity = 0;
        var translateTransform = new TranslateTransform(0, 10);
        panel.RenderTransform = new TransformGroup
        {
            Children = { panel.RenderTransform ?? new ScaleTransform(1, 1), translateTransform }
        };

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(270))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut },
        };
        var slide = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(270))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut },
        };

        panel.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        translateTransform.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
    }

    private static void AttachButtonRipple(Button button)
    {
        var pressTranslate = new TranslateTransform();
        if (button.RenderTransform is TransformGroup existingGroup)
        {
            existingGroup.Children.Add(pressTranslate);
        }
        else
        {
            var group = new TransformGroup();
            if (button.RenderTransform is not null)
            {
                group.Children.Add(button.RenderTransform);
            }
            group.Children.Add(pressTranslate);
            button.RenderTransform = group;
        }

        button.PreviewMouseLeftButtonDown += (_, _) =>
        {
            if (!ShouldRunDecorativeAnimations)
            {
                pressTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                pressTranslate.Y = 0;
                return;
            }

            pressTranslate.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(1, TimeSpan.FromMilliseconds(70))
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop,
                },
                HandoffBehavior.SnapshotAndReplace);
        };
        button.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (!ShouldRunDecorativeAnimations)
            {
                pressTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                pressTranslate.Y = 0;
                return;
            }

            pressTranslate.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(0, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            },
                HandoffBehavior.SnapshotAndReplace);
        };
    }

    private static Border CreateSweepOverlay() =>
        Utilities.CardPressShimmer.Create(new CornerRadius(6));

    private static void AttachOverlaySweep(UIElement trigger, Border overlay) =>
        Utilities.CardPressShimmer.Attach(trigger, overlay);

    private static void AnimateHeroItemEntry(UIElement item, int itemIndex)
    {
        if (itemIndex > 26 || !ShouldRunDecorativeAnimations)
        {
            item.BeginAnimation(OpacityProperty, null);
            if (item.RenderTransform is ScaleTransform settledScale)
            {
                settledScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                settledScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                settledScale.ScaleX = 1;
                settledScale.ScaleY = 1;
            }
            item.Opacity = 1;
            return;
        }

        item.BeginAnimation(OpacityProperty, null);
        item.Opacity = 0;
        var delay = TimeSpan.FromMilliseconds(Math.Min(260, Math.Max(0, itemIndex) * 20));

        if (item.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform(1, 1);
            item.RenderTransformOrigin = new Point(0.5, 0.5);
            item.RenderTransform = scale;
        }

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        scale.ScaleX = 0.984;
        scale.ScaleY = 0.984;

        var opacityEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var transformEase = new BackEase { Amplitude = 0.15, EasingMode = EasingMode.EaseOut };
        item.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(UiMotionViewMs))
        {
            BeginTime = delay,
            EasingFunction = opacityEase,
        });

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.984, 1, TimeSpan.FromMilliseconds(UiMotionViewMs + 10))
        {
            BeginTime = delay,
            EasingFunction = transformEase,
        });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.984, 1, TimeSpan.FromMilliseconds(UiMotionViewMs + 10))
        {
            BeginTime = delay,
            EasingFunction = transformEase,
        });

    }

    private static void AnimateLatestRowEntry(UIElement row, int rowIndex)
    {
        if (rowIndex > 24 || !ShouldRunDecorativeAnimations)
        {
            row.BeginAnimation(OpacityProperty, null);
            row.Opacity = 1;
            row.RenderTransform = null;
            return;
        }

        row.BeginAnimation(OpacityProperty, null);
        row.Opacity = 0;
        var translate = new TranslateTransform(0, UiMotionEntryOffset);
        var scale = new ScaleTransform(0.96, 0.96);
        row.RenderTransform = new TransformGroup { Children = { translate, scale } };

        var delayMs = Math.Min(rowIndex * 24, 300);
        var opacityEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var transformEase = new BackEase { Amplitude = 0.15, EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(UiMotionNormalMs - 10))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = opacityEase,
        };
        var slide = new DoubleAnimation(UiMotionEntryOffset, 0, TimeSpan.FromMilliseconds(UiMotionNormalMs - 10))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = transformEase,
        };

        var scaleAnim = new DoubleAnimation(0.96, 1.0, TimeSpan.FromMilliseconds(UiMotionNormalMs - 10))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs + 40),
            EasingFunction = transformEase,
        };

        row.BeginAnimation(OpacityProperty, fade);
        translate.BeginAnimation(TranslateTransform.YProperty, slide);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim.Clone());
    }

    private static void AnimatePopularItemEntry(UIElement item, int itemIndex)
    {
        if (itemIndex > 24 || !ShouldRunDecorativeAnimations)
        {
            item.BeginAnimation(OpacityProperty, null);
            item.Opacity = 1;
            return;
        }

        item.BeginAnimation(OpacityProperty, null);
        item.Opacity = 0;

        var translate = new TranslateTransform(0, UiMotionEntryOffset);
        if (item.RenderTransform is Transform existing && !(existing is MatrixTransform matrix && matrix.Matrix.IsIdentity))
        {
            item.RenderTransform = new TransformGroup
            {
                Children = { existing, translate }
            };
        }
        else
        {
            item.RenderTransform = translate;
        }

        var delayMs = Math.Min(itemIndex * 18, 300);
        var opacityEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var transformEase = new BackEase { Amplitude = 0.15, EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(UiMotionNormalMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = opacityEase,
        };
        var slide = new DoubleAnimation(UiMotionEntryOffset, 0, TimeSpan.FromMilliseconds(UiMotionNormalMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = transformEase,
        };


        var scale = new ScaleTransform(0.96, 0.96);
        if (item.RenderTransform is TransformGroup existingGroup && !existingGroup.IsFrozen)
        {
            existingGroup.Children.Add(scale);
        }
        else
        {
            item.RenderTransform = new TransformGroup { Children = { translate, scale } };
        }

        var scaleAnim = new DoubleAnimation(0.96, 1.0, TimeSpan.FromMilliseconds(UiMotionNormalMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs + 30),
            EasingFunction = transformEase,
        };

        item.BeginAnimation(OpacityProperty, fade);
        translate.BeginAnimation(TranslateTransform.YProperty, slide);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim.Clone());
    }

    private void AnimatePopularHeaderUnderlineSweep()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isWindowClosed || !IsLoaded || !ShouldRunDecorativeAnimations)
            {
                return;
            }

            var trackWidth = PopularHeaderUnderlineTrack.ActualWidth;
            if (trackWidth <= 24)
            {
                return;
            }

            var sweepWidth = Math.Clamp(trackWidth * 0.26, 74, 138);
            PopularHeaderUnderlineSweep.Width = sweepWidth;

            if (PopularHeaderUnderlineSweep.RenderTransform is not TranslateTransform tx)
            {
                tx = new TranslateTransform(-sweepWidth, 0);
                PopularHeaderUnderlineSweep.RenderTransform = tx;
            }

            tx.BeginAnimation(TranslateTransform.XProperty, null);
            PopularHeaderUnderlineSweep.BeginAnimation(OpacityProperty, null);

            var move = new DoubleAnimation(-sweepWidth, trackWidth, TimeSpan.FromMilliseconds(560))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };

            var fade = new DoubleAnimationUsingKeyFrames();
            fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90))));
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420))));
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(560))));

            PopularHeaderUnderlineSweep.BeginAnimation(OpacityProperty, fade);
            tx.BeginAnimation(TranslateTransform.XProperty, move);
        }), DispatcherPriority.Loaded);
    }

    private int BeginSourceTransition()
    {
        return ++_sourceTransitionVersion;
    }

    private void CancelSourceTransitionAnimations()
    {

        var dashOpacity = DashboardGrid.Opacity;
        var heroOpacity = HeroRailContainer.Opacity;
        var pillOpacity = SourcePillText.Opacity;
        var sourcePillOpacity = SourcePillBorder.Opacity;

        DashboardGrid.BeginAnimation(OpacityProperty, null);
        HeroRailContainer.BeginAnimation(OpacityProperty, null);
        SourcePillText.BeginAnimation(OpacityProperty, null);
        SourcePillBorder.BeginAnimation(OpacityProperty, null);
        _sourcePillLifetimeVersion++;
        CompleteActiveSourceElementTransition(completed: false);

        DashboardGrid.Opacity = dashOpacity;
        HeroRailContainer.Opacity = heroOpacity;
        SourcePillText.Opacity = pillOpacity;
        SourcePillBorder.Opacity = sourcePillOpacity;

        if (DashboardGrid.RenderTransform is TranslateTransform dashboardTranslate)
        {
            dashboardTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        }

        if (HeroRailContainer.RenderTransform is TranslateTransform heroTranslate)
        {
            heroTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        }

        if (SourcePillText.RenderTransform is TranslateTransform pillTranslate)
        {
            pillTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        }
    }

    private static TranslateTransform EnsureSourceTranslateTransform(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform transform)
        {
            return transform;
        }

        transform = new TranslateTransform();
        element.RenderTransform = transform;
        return transform;
    }

    private void ResetSourceContentVisualState()
    {
        var dashboardTransform = EnsureSourceTranslateTransform(DashboardGrid);
        var heroTransform = EnsureSourceTranslateTransform(HeroRailContainer);
        try { DashboardGrid.BeginAnimation(OpacityProperty, null); } catch { }
        try { HeroRailContainer.BeginAnimation(OpacityProperty, null); } catch { }

        if (DashboardGrid.Visibility != Visibility.Visible
            && !IsSeriesViewActive()
            && !IsInsightsViewActive()
            && !IsProfileViewActive())
        {
            DashboardGrid.Visibility = Visibility.Visible;
        }

        if (DashboardGrid.Visibility == Visibility.Visible)
        {
            DashboardGrid.Opacity = 1;
        }

        dashboardTransform.X = 0;
        heroTransform.X = 0;

        SyncDashboardChromeForCurrentSection();
    }

    private async Task AnimateSourceHeaderTransitionAsync(int direction, int transitionVersion)
    {
        var transform = EnsureSourceTranslateTransform(SourcePillText);


        var announcedSource = _currentSite;

        if (!ShouldRunDecorativeAnimations)
        {
            if (transitionVersion != _sourceTransitionVersion)
            {
                return;
            }

            UpdateSourceHeaderForSource(announcedSource, announce: false);
            transform.X = 0;
            SourcePillText.Opacity = 1;
            return;
        }

        var shift = 14 * direction;
        var fadedOut = await AnimateSourceElementAsync(SourcePillText, transform, 0, -shift, 1, 0, 150, transitionVersion);
        if (!fadedOut || transitionVersion != _sourceTransitionVersion)
        {
            return;
        }

        UpdateSourceHeaderForSource(announcedSource, announce: true);
        await AnimateSourceElementAsync(SourcePillText, transform, shift, 0, 0, 1, 150, transitionVersion);
    }

    private Task<bool> AnimateSourceElementAsync(
        UIElement element,
        TranslateTransform transform,
        double fromX,
        double toX,
        double fromOpacity,
        double toOpacity,
        int durationMs,
        int transitionVersion)
    {
        if (transitionVersion != _sourceTransitionVersion)
        {
            return Task.FromResult(false);
        }

        if (!ShouldRunDecorativeAnimations)
        {
            transform.X = toX;
            element.Opacity = toOpacity;
            return Task.FromResult(true);
        }

        CompleteActiveSourceElementTransition(completed: false);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _activeSourceElementTransitionCompletion = tcs;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        element.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.X = fromX;
        element.Opacity = fromOpacity;

        var move = new DoubleAnimation(fromX, toX, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        var fade = new DoubleAnimation(fromOpacity, toOpacity, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        fade.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_activeSourceElementTransitionCompletion, tcs)
                || transitionVersion != _sourceTransitionVersion)
            {
                tcs.TrySetResult(false);
                return;
            }

            _activeSourceElementTransitionCompletion = null;
            try
            {
                element.BeginAnimation(OpacityProperty, null);
                element.Opacity = toOpacity;
                transform.BeginAnimation(TranslateTransform.XProperty, null);
                transform.X = toX;
            }
            catch { }
            tcs.TrySetResult(true);
        };

        transform.BeginAnimation(TranslateTransform.XProperty, move, HandoffBehavior.SnapshotAndReplace);
        element.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        return tcs.Task;
    }

    private void CompleteActiveSourceElementTransition(bool completed)
    {
        var completion = _activeSourceElementTransitionCompletion;
        _activeSourceElementTransitionCompletion = null;
        completion?.TrySetResult(completed);
    }

    private static int GetSourceOrder(string site)
    {

        return site switch
        {
            "all" => 0,
            "asurascans" => 1,
            "flamecomics" => 2,
            "manhuafast" => 3,
            "manhwatop" => 4,
            "mangapill" => 5,
            "mangabuddy" => 6,
            "mgeko" => 7,
            "manhuaus" => 8,
            "qimanhwa" => 9,
            "weebcentral" => 10,
            "manhwahub" => 11,
            "omegascans" => 12,
            "manhwaraw" => 13,
            _ => 100 + Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(site ?? string.Empty) % 1000),
        };
    }

    private static readonly Regex ChapterLabelInTitleRegex = new(
        @"(?:^|[\s|\-–—])(?:chapter|ch\.?)\s*(\d+(?:\.\d+)?(?:\s*(?:v|vol\.?)\s*\d+)?[^\|]*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private void OnHeroRailMouseEnter(object sender, MouseEventArgs e)
    {
        PauseHeroAutoScrollForHover();
    }

    private void OnHeroRailMouseLeave(object sender, MouseEventArgs e)
    {
        if (!_heroRailDragScrolling && !IsHeroManualInteractionCooldownActive())
        {
            EnsureHeroAutoScrollRunning();
        }
    }

    private void OnHeroRailPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (HeroRailScrollViewer.ScrollableWidth <= 0.5)
        {
            return;
        }

        var wheelNotches = -e.Delta / (double)Mouse.MouseWheelDeltaForOneLine;
        if (Math.Abs(wheelNotches) < 0.001)
        {
            return;
        }

        MarkHeroManualInteraction();
        var step = Math.Clamp(HeroRailScrollViewer.ViewportWidth * 0.18, 56.0, 180.0) * wheelNotches;
        SmoothScroll.ScrollByHorizontal(HeroRailScrollViewer, step);
        e.Handled = true;
    }

    private void OnHeroRailPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (HeroRailScrollViewer.ScrollableWidth <= 0.5)
        {
            return;
        }

        _heroRailDragPending = true;
        _heroRailDragScrolling = false;
        _heroRailDragStart = e.GetPosition(HeroRailScrollViewer);
        _heroRailDragStartOffset = HeroRailScrollViewer.HorizontalOffset;
    }

    private void OnHeroRailPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (!_heroRailDragScrolling)
        {
            if (!_heroRailDragPending)
            {
                return;
            }

            var position = e.GetPosition(HeroRailScrollViewer);
            var deltaX = position.X - _heroRailDragStart.X;
            var deltaY = position.Y - _heroRailDragStart.Y;
            if (Math.Abs(deltaX) < HeroRailDragThreshold && Math.Abs(deltaY) < HeroRailDragThreshold)
            {
                return;
            }

            _heroRailDragPending = false;
            _heroRailDragScrolling = true;
            HeroRailScrollViewer.CaptureMouse();
            MarkHeroManualInteraction();
        }

        var current = e.GetPosition(HeroRailScrollViewer);
        var dragDelta = _heroRailDragStart.X - current.X;
        var target = Math.Clamp(_heroRailDragStartOffset + dragDelta, 0, HeroRailScrollViewer.ScrollableWidth);
        HeroRailScrollViewer.ScrollToHorizontalOffset(target);
    }

    private void OnHeroRailPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_heroRailDragPending && !_heroRailDragScrolling)
        {
            _heroRailDragPending = false;
            return;
        }

        EndHeroRailDragScroll();
    }

    private void OnHeroRailLostMouseCapture(object sender, MouseEventArgs e)
    {
        EndHeroRailDragScroll();
    }

    private void EndHeroRailDragScroll()
    {
        _heroRailDragPending = false;
        if (!_heroRailDragScrolling)
        {
            return;
        }

        _heroRailDragScrolling = false;
        if (HeroRailScrollViewer.IsMouseCaptured)
        {
            HeroRailScrollViewer.ReleaseMouseCapture();
        }

        SmoothScroll.ResetTarget(HeroRailScrollViewer);


        _heroRailSuppressNextClick = true;
        Dispatcher.BeginInvoke(() => _heroRailSuppressNextClick = false, DispatcherPriority.ApplicationIdle);

        MarkHeroManualInteraction();
    }

    private void OnHeroScrollLeftClick(object sender, RoutedEventArgs e)
    {
        MarkHeroManualInteraction();
        StopHeroManualScrollAnimation();
        SmoothScroll.ScrollByHorizontal(HeroRailScrollViewer, -480);
    }

    private void OnHeroScrollRightClick(object sender, RoutedEventArgs e)
    {
        MarkHeroManualInteraction();
        StopHeroManualScrollAnimation();
        SmoothScroll.ScrollByHorizontal(HeroRailScrollViewer, 480);
    }

    private DispatcherTimer? _heroManualScrollTimer;
    private EventHandler? _heroManualScrollTickHandler;

    private void StopHeroManualScrollAnimation()
    {
        if (_heroManualScrollTimer is null)
        {
            return;
        }

        if (_heroManualScrollTickHandler is not null)
        {
            _heroManualScrollTimer.Tick -= _heroManualScrollTickHandler;
            _heroManualScrollTickHandler = null;
        }

        _heroManualScrollTimer.Stop();
        _heroManualScrollTimer = null;
    }

    private void AnimateHeroScrollTo(double target)
    {
        MarkHeroManualInteraction();
        StopHeroManualScrollAnimation();
        var current = HeroRailScrollViewer.HorizontalOffset;
        var delta = target - current;
        if (Math.Abs(delta) > 0.5)
        {
            SmoothScroll.ScrollByHorizontal(HeroRailScrollViewer, delta);
        }
    }

    private int _heroBackdropLoadVersion;

    private void RefreshHomeHeroBackdropFromPayload()
    {
        if (_dashboardSection != DashboardSectionMode.Home || _isSearchModeActive)
        {
            return;
        }

        var payload = _homePayload ?? _currentPayload;
        if (payload is null)
        {
            return;
        }

        var popular = payload.Popular ?? [];
        var updated = payload.Updated ?? [];
        var backdropCard = popular.FirstOrDefault() ?? updated.FirstOrDefault();
        SetHeroBackdrop(backdropCard?.ImageUrl);
    }

    private (double ResetRadius, double StartRadius, double SettledRadius) GetHeroBackdropBlurProfile()
    {
        var applyResult = GraphicsAccelerationService.LastApplyResult;

        if (!applyResult.HardwareApplied)
        {
            return (ResetRadius: 8, StartRadius: 12, SettledRadius: 8);
        }

        if (applyResult.RenderingTier <= 1)
        {
            return (ResetRadius: 12, StartRadius: 18, SettledRadius: 12);
        }

        return (ResetRadius: 18, StartRadius: 24, SettledRadius: 16);
    }

    private void ApplyHeroBackdropRenderQuality()
    {


        HeroBackdropImage.CacheMode = new BitmapCache { RenderAtScale = 0.5 };
        RenderOptions.SetCachingHint(HeroBackdropImage, CachingHint.Cache);
        RenderOptions.SetBitmapScalingMode(HeroBackdropImage, BitmapScalingMode.HighQuality);
        HeroBackdropImage.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false)
            {
                if (HeroBackdropImage.RenderTransform is ScaleTransform st)
                {
                    st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                }
            }
            else
            {
                AnimateHeroBackdropDynamicMotion();
            }
        };
    }

    private string? _currentHeroBackdropUrl;
    private CancellationTokenSource? _heroBackdropLoadCts;

    private async void SetHeroBackdrop(string? imageUrl)
    {
        if (HeroBackdropImage is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(imageUrl))
        {
            ++_heroBackdropLoadVersion;
            var pending = Interlocked.Exchange(ref _heroBackdropLoadCts, null);
            try { pending?.Cancel(); } catch { }
            _currentHeroBackdropUrl = null;
            HeroBackdropImage.BeginAnimation(UIElement.OpacityProperty, null);
            HeroBackdropImage.Opacity = 0;
            HeroBackdropImage.Visibility = Visibility.Collapsed;
            HeroBackdropImage.Source = null;
            HeroBackdropImage.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            HeroBackdropImage.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            HeroBackdropOutgoingImage.BeginAnimation(UIElement.OpacityProperty, null);
            HeroBackdropOutgoingImage.Opacity = 0;
            HeroBackdropOutgoingImage.Visibility = Visibility.Collapsed;
            HeroBackdropOutgoingImage.Source = null;
            return;
        }

        if (string.Equals(_currentHeroBackdropUrl, imageUrl, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _currentHeroBackdropUrl = imageUrl;
        var version = ++_heroBackdropLoadVersion;
        var loadCts = new CancellationTokenSource();
        UiCts.CancelAndReplace(ref _heroBackdropLoadCts, loadCts);

        try
        {
            var bitmap = await ImageCacheService.Instance.GetBitmapAsync(
                imageUrl,
                480,
                "hero-backdrop",
                loadCts.Token);
            if (bitmap is null && version == _heroBackdropLoadVersion)
            {


                ImageCacheService.Instance.InvalidateUrl(imageUrl);
                bitmap = await ImageCacheService.Instance.GetBitmapAsync(
                    imageUrl,
                    480,
                    "hero-backdrop",
                    loadCts.Token);
            }
            if (loadCts.IsCancellationRequested
                || version != _heroBackdropLoadVersion
                || _isWindowClosed)
            {
                return;
            }

            if (bitmap is null)
            {
                _currentHeroBackdropUrl = null;
                return;
            }

            if (HeroBackdropImage.Effect is null)
            {
                HeroBackdropImage.Effect = new BlurEffect
                {
                    Radius = 24,
                    RenderingBias = RenderingBias.Performance,
                    KernelType = KernelType.Gaussian,
                };
            }

            var outgoingSource = HeroBackdropImage.Source;
            var outgoingOpacity = HeroBackdropImage.Visibility == Visibility.Visible
                ? Math.Clamp(HeroBackdropImage.Opacity, 0, 0.22)
                : 0;
            HeroBackdropImage.BeginAnimation(UIElement.OpacityProperty, null);

            if (outgoingSource is not null && outgoingOpacity > 0.001)
            {
                HeroBackdropOutgoingImage.BeginAnimation(UIElement.OpacityProperty, null);
                HeroBackdropOutgoingImage.Source = outgoingSource;
                HeroBackdropOutgoingImage.Visibility = Visibility.Visible;
                HeroBackdropOutgoingImage.Opacity = outgoingOpacity;
                ConfigureHeroBackdropBlur(HeroBackdropOutgoingImage, GetHeroBackdropBlurProfile().SettledRadius);

                var outgoingFade = new DoubleAnimation(outgoingOpacity, 0, TimeSpan.FromMilliseconds(560))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                    FillBehavior = FillBehavior.Stop,
                };
                outgoingFade.Completed += (_, _) =>
                {
                    if (version == _heroBackdropLoadVersion && HeroBackdropOutgoingImage.Source == outgoingSource)
                    {
                        HeroBackdropOutgoingImage.Opacity = 0;
                        HeroBackdropOutgoingImage.Visibility = Visibility.Collapsed;
                        HeroBackdropOutgoingImage.Source = null;
                    }
                };
                HeroBackdropOutgoingImage.BeginAnimation(UIElement.OpacityProperty, outgoingFade, HandoffBehavior.SnapshotAndReplace);
            }

            HeroBackdropImage.Source = bitmap;
            HeroBackdropImage.Visibility = Visibility.Visible;
            AnimateHeroBackdropDynamicMotion();

            if (UserPreferencesService.Instance.ReduceMotion)
            {
                HeroBackdropImage.Opacity = 0.22;
            }
            else
            {
                HeroBackdropImage.Opacity = 0;
                var fade = new DoubleAnimation(0, 0.22, TimeSpan.FromMilliseconds(560))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                };
                HeroBackdropImage.BeginAnimation(UIElement.OpacityProperty, fade);
                AnimateHeroBackdropBlurSettle();
            }
        }
        catch
        {
            if (!loadCts.IsCancellationRequested
                && version == _heroBackdropLoadVersion
                && !_isWindowClosed)
            {
                _currentHeroBackdropUrl = null;
            }
        }
        finally
        {
            if (ReferenceEquals(_heroBackdropLoadCts, loadCts))
            {
                _heroBackdropLoadCts = null;
            }

            loadCts.Dispose();
        }
    }

    private void AnimateHeroBackdropBlurSettle()
    {
        if (ShouldPauseGpuRendering() || UserPreferencesService.Instance.ReduceMotion)
        {
            if (HeroBackdropImage.Effect is BlurEffect blurStill)
            {
                blurStill.BeginAnimation(BlurEffect.RadiusProperty, null);
                blurStill.Radius = GetHeroBackdropBlurProfile().SettledRadius;
            }

            return;
        }

        if (HeroBackdropImage.Effect is not BlurEffect blur)
        {
            return;
        }

        var blurProfile = GetHeroBackdropBlurProfile();

        blur.BeginAnimation(BlurEffect.RadiusProperty, null);
        blur.Radius = blurProfile.StartRadius;

        var settle = new DoubleAnimation(blurProfile.StartRadius, blurProfile.SettledRadius, TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        blur.BeginAnimation(BlurEffect.RadiusProperty, settle);
    }

    private static void ConfigureHeroBackdropBlur(Image image, double radius)
    {
        if (image.Effect is not BlurEffect blur)
        {
            blur = new BlurEffect { RenderingBias = RenderingBias.Performance, KernelType = KernelType.Gaussian };
            image.Effect = blur;
        }

        blur.BeginAnimation(BlurEffect.RadiusProperty, null);
        blur.Radius = radius;
    }

    private void AnimateHeroBackdropDynamicMotion()
    {
        if (HeroBackdropImage.RenderTransform is not ScaleTransform scale)
        {
            return;
        }

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        if (!UserPreferencesService.Instance.EnableAnimatedHeroBackdrop
            || !ShouldRunDecorativeAnimations
            || HeroBackdropImage.Visibility != Visibility.Visible
            || !HeroBackdropImage.IsVisible)
        {
            scale.ScaleX = 1;
            scale.ScaleY = 1;
            return;
        }

        var duration = TimeSpan.FromSeconds(16);
        var scaleAnimation = new DoubleAnimation(1.015, 1.045, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnimation);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimation.Clone());
    }

    private void OnHeroBackdropPresentationChanged()
    {
        AnimateHeroBackdropDynamicMotion();
    }

    private void LoadBookmarkCollections()
    {
        try
        {
            var path = ProjectPaths.ConfigPath(ResolveRepoRoot());
            if (!System.IO.File.Exists(path)
                || !BoundedFileReader.TryReadUtf8Text(path, 256 * 1024, out var json))
            {
                return;
            }

            var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (parsed != null && parsed.TryGetValue("bookmark_collections", out var el) && el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    if (item.GetString() is { } s && !string.IsNullOrWhiteSpace(s))
                    {
                        _bookmarkCustomSections.Add(s);
                    }
                }
            }
        }
        catch { }
    }

    private void SaveBookmarkCollections()
    {
        try
        {
            var path = ProjectPaths.ConfigPath(ResolveRepoRoot());
            var parsed = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            if (System.IO.File.Exists(path))
            {
                if (!BoundedFileReader.TryReadUtf8Text(path, 256 * 1024, out var json))
                {
                    AppLogger.Warn("bookmarks", "Bookmark collections were not saved because config.json is unreadable or exceeds its size limit.");
                    return;
                }

                parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            }

            parsed["bookmark_collections"] = JsonSerializer.SerializeToElement(_bookmarkCustomSections.ToList());
            var newJson = JsonSerializer.Serialize(parsed, new JsonSerializerOptions { WriteIndented = true });

            AtomicFileWriter.WriteTextAtomic(path, newJson, createBackup: true);
        }
        catch { }
    }

    private IReadOnlyList<BookmarkRow> LoadBookmarkRows(Nf10.Core.Models.AppMediaMode? mode = null)
    {
        try
        {
            if (_bookmarkCustomSections.Count == 0)
            {
                LoadBookmarkCollections();
            }

            var root = ResolveRepoRoot();
            ProjectPaths.EnsureDataLayout(root);
            var mediaMode = mode ?? UserPreferencesService.Instance.AppMediaMode;
            var fullPath = ProjectPaths.BookmarksPathForMode(root, mediaMode);
            if (!File.Exists(fullPath))
            {
                try
                {
                    using var fs = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    var bytes = System.Text.Encoding.UTF8.GetBytes("[]");
                    fs.Write(bytes, 0, bytes.Length);
                }
                catch (IOException)
                {
                }

                if (!File.Exists(fullPath))
                {
                    return [];
                }
            }

            List<BookmarkRow>? rows;
            if (!BookmarkFileStorage.TryReadRows(fullPath, out rows))
            {
                AppLogger.Warn("bookmarks", "Bookmark file is unreadable, malformed, or exceeds safe limits; using in-memory fallback if available.");
                return FallbackBookmarkRowsFromMemory();
            }

            if (rows is null)
            {
                return FallbackBookmarkRowsFromMemory();
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return rows
                .Select(NormalizeBookmarkRow)
                .Where(r => r is not null)
                .Select(r => r!)
                .Where(r => SiteNameHelper.IsSupportedSite(r.Site))
                .Where(r => SiteNameHelper.SiteBelongsToMode(r.Site, mediaMode))
                .Where(r => seen.Add(BuildBookmarkKey(r)))
                .OrderBy(GetBookmarkSection, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            AppLogger.Error("bookmarks", "LoadBookmarkRows failed; using in-memory fallback if available.", ex);
            return FallbackBookmarkRowsFromMemory();
        }
    }

    private IReadOnlyList<BookmarkRow> FallbackBookmarkRowsFromMemory()
    {
        if (_bookmarkRowsCache is { Count: > 0 })
        {
            return CloneBookmarkRows(_bookmarkRowsCache);
        }

        if (_bookmarkRows is { Count: > 0 })
        {
            return CloneBookmarkRows(_bookmarkRows);
        }

        return [];
    }

    private void SaveBookmarkRows(IReadOnlyList<BookmarkRow> rows, Nf10.Core.Models.AppMediaMode? mode = null)
    {
        if (!TrySaveBookmarkRows(rows, out var error, mode))
        {
            if (StatusTextBlock is not null)
            {
                StatusTextBlock.Text = $"Failed to save bookmarks: {UiCopy.SanitizeDetail(error)}";
            }
        }
    }

    private bool TrySaveBookmarkRows(IReadOnlyList<BookmarkRow> rows, out string error, Nf10.Core.Models.AppMediaMode? mode = null)
    {
        error = string.Empty;
        try
        {
            var root = ResolveRepoRoot();
            ProjectPaths.EnsureDataLayout(root);
            var mediaMode = mode ?? UserPreferencesService.Instance.AppMediaMode;
            var fullPath = ProjectPaths.BookmarksPathForMode(root, mediaMode);
            var normalizedRows = rows
                .Select(NormalizeBookmarkRow)
                .Where(r => r is not null)
                .Select(r => r!)
                .Where(r => SiteNameHelper.IsSupportedSite(r.Site))
                .Where(r => SiteNameHelper.SiteBelongsToMode(r.Site, mediaMode))
                .ToList();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            normalizedRows = normalizedRows
                .Where(r => seen.Add(BuildBookmarkKey(r)))
                .OrderBy(GetBookmarkSection, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var json = JsonSerializer.Serialize(normalizedRows, new JsonSerializerOptions { WriteIndented = true });
            AtomicFileWriter.WriteTextAtomic(fullPath, json, createBackup: true);

            if (!File.Exists(fullPath) || new FileInfo(fullPath).Length <= 0)
            {
                error = "bookmarks file was not written";
                AppLogger.Error("bookmarks", $"TrySaveBookmarkRows: empty or missing file at {fullPath}");
                return false;
            }

            if (mode is null || mode == UserPreferencesService.Instance.AppMediaMode)
            {
                _bookmarkRowsCache = CloneBookmarkRows(normalizedRows);
                _bookmarkRowsCachedAtUtc = DateTime.UtcNow;
            }


            if (ShouldQueueBookmarkCloudSync(mediaMode))
            {
                QueueBookmarkCloudSync(json);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            AppLogger.Error("bookmarks", "Failed to save bookmarks.", ex);
            return false;
        }
    }


    /// <summary>
    /// Cloud bookmarks are one table keyed by site and series. Manga, anime, and light novels all queue a sync.
    /// The flush uploads the union of the three local files.
    /// </summary>
    internal static bool ShouldQueueBookmarkCloudSync(Nf10.Core.Models.AppMediaMode mode) =>
        mode is Nf10.Core.Models.AppMediaMode.Manga
            or Nf10.Core.Models.AppMediaMode.Anime
            or Nf10.Core.Models.AppMediaMode.LightNovel;

    private static void QueueBookmarkCloudSync(string bookmarksJson)
    {


        _ = bookmarksJson;
        BookmarkSyncOutbox.MarkDirty();
        _ = BookmarkSyncOutbox.FlushAsync();
    }

    private static BookmarkRow? NormalizeBookmarkRow(BookmarkRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.Id) || string.IsNullOrWhiteSpace(row.Title))
        {
            return null;
        }

        var section = string.IsNullOrWhiteSpace(row.Section) ? row.Collection : row.Section;
        section = string.IsNullOrWhiteSpace(section) ? "Unsorted" : section.Trim();

        return new BookmarkRow
        {
            Id = row.Id.Trim(),
            Title = row.Title.Trim(),
            Site = NormalizeSiteTag(row.Site),
            Image = row.Image,
            Collection = section,
            Section = section,
            LatestChapter = string.IsNullOrWhiteSpace(row.LatestChapter) ? null : row.LatestChapter.Trim(),
            ChapterCount = Math.Max(0, row.ChapterCount),
            UnreadCount = Math.Max(0, row.UnreadCount),
            LastCheckedUtc = row.LastCheckedUtc,
        };
    }

    private static MangaCard ToMangaCard(BookmarkRow row)
    {
        return new MangaCard
        {
            Id = row.Id,
            Title = row.Title,
            ImageUrl = row.Image ?? string.Empty,
            Source = NormalizeSiteTag(row.Site),
        };
    }

    private void UpdateCloudflareStateUi()
    {
        if (string.Equals(_currentSite, "all", StringComparison.OrdinalIgnoreCase))
        {
            CloudflareStateText.Text = "CF status: choose source";
            CloudflareStateText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeAccentRedBrush");
            CloudflareButton.IsEnabled = false;
            return;
        }

        if (string.IsNullOrWhiteSpace(SiteNameHelper.GetBaseUrl(_currentSite)))
        {
            CloudflareStateText.Text = "CF not configured for this adapter";
            CloudflareStateText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
            CloudflareButton.IsEnabled = false;
            return;
        }

        CloudflareButton.IsEnabled = true;
        if (_cloudflareVerifiedAtUtc.TryGetValue(_currentSite, out var stamp) && DateTime.TryParse(stamp, out var verifiedAt))
        {
            CloudflareStateText.Text = $"CF verified {verifiedAt.ToLocalTime():MM-dd HH:mm}";
            CloudflareStateText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextE8E8E8Brush");
        }
        else
        {
            CloudflareStateText.Text = "CF not verified";
            CloudflareStateText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeAccentRedBrush");
        }
    }

    private void SaveCloudflareState()
    {
        try
        {
            var dir = Path.GetDirectoryName(_cloudflareStateFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            AtomicFileWriter.WriteJsonAtomic(
                _cloudflareStateFilePath,
                _cloudflareVerifiedAtUtc,
                new JsonSerializerOptions { WriteIndented = true },
                createBackup: true);
        }
        catch
        {

        }
    }

    private void SaveCurrentSessionSnapshot()
    {
        try
        {
            var viewMode = SeriesGrid.Visibility == Visibility.Visible
                ? "series"
                : _dashboardSection switch
                {
                    DashboardSectionMode.Bookmarks => "bookmarks",
                    DashboardSectionMode.History => "history",
                    DashboardSectionMode.Insights => "insights",
                    _ => "home",
                };

            AttachSeriesChapterScrollViewer();

            var state = new SessionResumeService.SessionState
            {
                CurrentSite = _currentSite,
                ViewMode = viewMode,
                SearchQuery = SearchTextBox.Text?.Trim() ?? string.Empty,
                IsSearchModeActive = _isSearchModeActive,
                SearchAllSourcesEnabled = IsSearchAllSourcesEnabled(),
                SearchSourceFilter = _searchSourceFilter,
                LatestScrollOffset = _latestPanelScrollViewer?.VerticalOffset ?? 0,
                PopularScrollOffset = _popularPanelScrollViewer?.VerticalOffset ?? 0,
                BookmarkScrollOffset = BookmarkCardsScrollViewer?.VerticalOffset ?? 0,
                SeriesChapterScrollOffset = _seriesChapterScrollViewer?.VerticalOffset ?? 0,
                ActiveSeriesSite = _activeSeriesSite,
                ActiveSeriesId = _activeSeriesDetails?.Id,
            };

            SessionResumeService.Instance.SaveState(state);
        }
        catch
        {

        }
    }

    private async Task RestoreSessionAfterFirstPaintAsync()
    {
        try
        {
            await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            await TryRestoreSessionAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("mainwindow", $"Deferred session restore failed: {ex.Message}");
        }
    }
}
