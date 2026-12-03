using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Automation;
using System.IO;
using System.Diagnostics;
using Nf10.Desktop.Controls;
using Nf10.Desktop.Services;
using Nf10.Desktop.Services.Ambient;
using Nf10.Desktop.Utilities;
using System.Runtime.Versioning;

namespace Nf10.Desktop;

[SupportedOSPlatform("windows")]
public partial class SettingsWindow : Window
{
    private bool _suppressPreferenceEvents = true;
    private bool _isClosed;
    private bool _isClosing;
    private readonly Dictionary<FrameworkElement, double> _settingsSectionExpandedHeights = new();
    private readonly Dictionary<FrameworkElement, int> _settingsSectionAnimationTokens = new();
    private readonly Dictionary<string, ThemePresetCardParts> _themePresetButtons = new(StringComparer.OrdinalIgnoreCase);
    private int _databaseStatusGeneration;
    private int _offlineStorageUsageGeneration;
    private System.Threading.CancellationTokenSource? _offlineStorageUsageCts;
    private bool _isSignInInProgress;
    private bool? _lastAppliedLocalOnlyMode;

    public SettingsWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this);
        Deactivated += (_, _) =>
        {
            ReleaseColorWheelCapture();
            ReleaseAccentColorWheelCapture();
        };
        Closed += (_, _) => 
        {
            _isClosed = true;
            System.Threading.Interlocked.Increment(ref _databaseStatusGeneration);
            try { _offlineStorageUsageCts?.Cancel(); } catch { }
            ReleaseColorWheelCapture();
            ReleaseAccentColorWheelCapture();
            ThemeService.ThemeChanged -= OnThemeChanged;
            UserPreferencesService.Instance.PreferencesChanged -= OnExternalPreferencesChanged;
            ImageCacheService.Instance.CacheSizeEstimateUpdated -= OnCacheSizeEstimateUpdated;
            OfflineSyncQueue.Instance.QueueChanged -= OnOfflineSyncQueueChanged;
        };
        ThemeService.ThemeChanged += OnThemeChanged;
        UserPreferencesService.Instance.PreferencesChanged += OnExternalPreferencesChanged;
        ImageCacheService.Instance.CacheSizeEstimateUpdated += OnCacheSizeEstimateUpdated;
        OfflineSyncQueue.Instance.QueueChanged += OnOfflineSyncQueueChanged;
    }

    public void ShowPrivacyTerms()
    {
        Loaded += (_, _) => Dispatcher.BeginInvoke(RevealPrivacyTerms, System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private void RevealPrivacyTerms()
    {
        if (_isClosed || _isClosing)
        {
            return;
        }

        if (PrivacyDetailsPanel is not null)
        {
            PrivacyDetailsPanel.Visibility = Visibility.Visible;
        }

        if (PrivacyShowMoreButton is not null)
        {
            PrivacyShowMoreButton.Content = "Show less";
            try
            {
                AutomationProperties.SetName(PrivacyShowMoreButton, "Show less privacy and data details");
            }
            catch { }
        }

        SelectSettingsTab("privacy");

        try { PrivacySectionContent?.BringIntoView(); } catch { }
    }

    private void OnOfflineSyncQueueChanged()
    {
        if (_isClosed || _isClosing)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(OnOfflineSyncQueueChanged);
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        UpdateSyncStatusLabels();
    }

    private void OnCacheSizeEstimateUpdated()
    {
        if (_isClosed || _isClosing)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(OnCacheSizeEstimateUpdated);
            }
            catch (InvalidOperationException)
            {

            }

            return;
        }

        UpdateLabels();
    }

    private void OnThemeChanged()
    {
        if (_isClosed || _isClosing)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(OnThemeChanged);
            }
            catch (InvalidOperationException)
            {

            }

            return;
        }

        LoadCurrentThemeIntoUI();
        RefreshThemePresetHighlights();
    }

    private void OnExternalPreferencesChanged()
    {
        if (ShouldIgnorePreferenceChange()) return;


        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(OnExternalPreferencesChanged);
            }
            catch
            {

            }
            return;
        }

        var prefs = UserPreferencesService.Instance;
        var localOnlyModeChanged = _lastAppliedLocalOnlyMode != prefs.EnableLocalOnlyMode;
        WithSuppressedPreferenceEvents(() =>
        {

            if (ReaderScrollSpeedSlider != null) ReaderScrollSpeedSlider.Value = prefs.ReaderScrollMultiplier;
            if (MinimizeToTrayCheckBox != null) MinimizeToTrayCheckBox.IsChecked = prefs.MinimizeToTray;
            if (SessionResumeCheckBox != null) SessionResumeCheckBox.IsChecked = prefs.EnableSessionResume;
            if (EnableLocalOnlyModeCheckBox != null) EnableLocalOnlyModeCheckBox.IsChecked = prefs.EnableLocalOnlyMode;
            if (ReadingInsightsCheckBox != null) ReadingInsightsCheckBox.IsChecked = prefs.EnableReadingInsights;
            if (ShowReadingStreakPopupCheckBox != null) ShowReadingStreakPopupCheckBox.IsChecked = !prefs.SuppressReadingStreakPopup;
            if (EnableDiscordRichPresenceCheckBox != null) EnableDiscordRichPresenceCheckBox.IsChecked = prefs.EnableDiscordRichPresence;
            if (ShowSourceHealthCheckBox != null) ShowSourceHealthCheckBox.IsChecked = prefs.ShowSourceHealthPanel;
            if (EnableHardwareAccelerationCheckBox != null) EnableHardwareAccelerationCheckBox.IsChecked = prefs.EnableHardwareAcceleration;
            if (EnableAutomaticUpdatesCheckBox != null) EnableAutomaticUpdatesCheckBox.IsChecked = prefs.EnableAutomaticUpdates;
            if (EnableFastStartupCheckBox != null) EnableFastStartupCheckBox.IsChecked = prefs.EnableFastStartup;
            if (EnableExtendedSplashWarmupCheckBox != null) EnableExtendedSplashWarmupCheckBox.IsChecked = prefs.EnableExtendedSplashWarmup;
            if (EnableAdultSourcesCheckBox != null) EnableAdultSourcesCheckBox.IsChecked = prefs.EnableAdultSources;
            if (EnableArtworkBackdropCheckBox != null) EnableArtworkBackdropCheckBox.IsChecked = prefs.EnableArtworkBackdrop;
            if (EnableAnimatedHeroBackdropCheckBox != null) EnableAnimatedHeroBackdropCheckBox.IsChecked = prefs.EnableAnimatedHeroBackdrop;
            if (EnableReaderFocusModeCheckBox != null) EnableReaderFocusModeCheckBox.IsChecked = prefs.EnableReaderFocusMode;
            if (AutoHideReaderCursorCheckBox != null) AutoHideReaderCursorCheckBox.IsChecked = prefs.AutoHideReaderCursor;
            if (AutoHideCursorDistanceSlider != null) AutoHideCursorDistanceSlider.Value = prefs.ReaderCursorRevealDistance;
            UpdateAutoHideCursorDistanceVisibility(prefs.AutoHideReaderCursor);
            if (LightNovelFontSizeSlider != null) LightNovelFontSizeSlider.Value = prefs.LightNovelFontSize;
            if (LightNovelLineWidthSlider != null) LightNovelLineWidthSlider.Value = prefs.LightNovelLineWidth;
            if (LightNovelNarratorSpeedSlider != null) LightNovelNarratorSpeedSlider.Value = prefs.LightNovelNarratorSpeed;
            if (LightNovelNarratorPauseSlider != null) LightNovelNarratorPauseSlider.Value = prefs.LightNovelNarratorParagraphPauseSeconds;
            if (LightNovelNarratorVolumeSlider != null) LightNovelNarratorVolumeSlider.Value = prefs.LightNovelNarratorVolume;
            if (LightNovelNarratorPrefetchCheckBox != null) LightNovelNarratorPrefetchCheckBox.IsChecked = prefs.LightNovelNarratorPrefetchParagraphs;
            RefreshLightNovelNarratorUi();
            if (EnableReaderAmbientModeCheckBox != null) EnableReaderAmbientModeCheckBox.IsChecked = prefs.EnableReaderAmbientMode;
            if (ReduceMotionCheckBox != null) ReduceMotionCheckBox.IsChecked = prefs.ReduceMotion;
            if (ShowCardPointerFocusRingCheckBox != null) ShowCardPointerFocusRingCheckBox.IsChecked = prefs.ShowCardPointerFocusRing;
            if (EnableSmoothScrollingCheckBox != null) EnableSmoothScrollingCheckBox.IsChecked = prefs.EnableSmoothScrolling;
            if (EnableReaderPageVirtualizationCheckBox != null)
                EnableReaderPageVirtualizationCheckBox.IsChecked = prefs.EnableReaderPageVirtualization;
            if (EnableAnimeIntroAutoSkipCheckBox != null)
                EnableAnimeIntroAutoSkipCheckBox.IsChecked = prefs.EnableAnimeIntroAutoSkip;
            if (PreferredAnimeAudioComboBox != null)
                PreferredAnimeAudioComboBox.SelectedIndex = string.Equals(prefs.PreferredAnimeAudio, "dub", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            if (EnableNewChapterNotificationsCheckBox != null)
                EnableNewChapterNotificationsCheckBox.IsChecked = prefs.EnableNewChapterNotifications;

        MainWindow.GlobalAnimationsPaused = prefs.ReduceMotion;

        if (PrefersReducedMotion)
        {
            SetSettingsSectionCardsVisibleWithoutAnimation();
            SetSettingsSectionsWithoutAnimation();
        }

        if (AmbientIntensitySlider != null) AmbientIntensitySlider.Value = prefs.AmbientIntensity;
            if (AmbientSaturationSlider != null) AmbientSaturationSlider.Value = prefs.AmbientSaturation;
            if (AmbientBrightnessSlider != null) AmbientBrightnessSlider.Value = prefs.AmbientBrightness;
            if (EnableDynamicAmbientMotionCheckBox != null)
                EnableDynamicAmbientMotionCheckBox.IsChecked = prefs.EnableDynamicAmbientMotion;
            UpdateDynamicAmbientStylesVisibility(prefs.EnableDynamicAmbientMotion);
            SelectDynamicAmbientShapeStyleInUi(prefs.DynamicAmbientShapeStyle);
            if (AmbientUseLookaheadMixingCheckBox != null)
                AmbientUseLookaheadMixingCheckBox.IsChecked = prefs.AmbientUseLookaheadMixing;
            if (AmbientReactsToScrollCheckBox != null)
                AmbientReactsToScrollCheckBox.IsChecked = prefs.AmbientReactsToScroll;
            if (AmbientTransitionMixAmountSlider != null)
                AmbientTransitionMixAmountSlider.Value = prefs.AmbientTransitionMixAmount;


            if (ReaderSideColorTextBox != null)
            {
                var side = NormalizeHexColor(prefs.ReaderSideColor);
                ReaderSideColorTextBox.Text = side;
                ApplyColorPreview(side);
            }

            UpdateAmbientSliderValueTexts();
        });

        UpdateOptionalFeatureHints();
        UpdateMediaModeSpecificSettingsUi();
        UpdateLocalOnlyModeUi(prefs.EnableLocalOnlyMode);
        _lastAppliedLocalOnlyMode = prefs.EnableLocalOnlyMode;
        if (localOnlyModeChanged)
        {
            UpdateSyncStatusLabels();
            _ = UpdateDatabaseSectionStatus();
        }
        UpdateLabels();
        UpdateHardwareAccelerationStatus();
        UpdateAutomaticUpdatesStatus();

        LoadCurrentThemeIntoUI();
        RefreshThemePresetHighlights();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        var cache = ImageCacheService.Instance;
        var prefs = Nf10.Desktop.Services.UserPreferencesService.Instance;

        if (!PrefersReducedMotion && TryFindResource("SettingsWindowEntrance") is Storyboard entrance)
        {
            entrance.Begin(this);
        }
        else
        {
            Opacity = 1;
        }
        _suppressPreferenceEvents = true;
        var cacheLimitMb = cache.MaxCacheBytes / (1024.0 * 1024.0);
        CacheSizeSlider.Value = Math.Max(CacheSizeSlider.Minimum, Math.Min(CacheSizeSlider.Maximum, cacheLimitMb));
        ReaderScrollSpeedSlider.Value = prefs.ReaderScrollMultiplier;
        StartupRegistrationService.ReconcileRegistryOnLoad();
        var startupEnabled = StartupRegistrationService.IsEnabled();
        prefs.SyncStartWithWindowsFromRegistry(startupEnabled);
        StartWithWindowsCheckBox.IsChecked = startupEnabled;
        MinimizeToTrayCheckBox.IsChecked = prefs.MinimizeToTray;
        SessionResumeCheckBox.IsChecked = prefs.EnableSessionResume;
        if (EnableLocalOnlyModeCheckBox != null)
            EnableLocalOnlyModeCheckBox.IsChecked = prefs.EnableLocalOnlyMode;
        ReadingInsightsCheckBox.IsChecked = prefs.EnableReadingInsights;
        if (ShowReadingStreakPopupCheckBox != null)
            ShowReadingStreakPopupCheckBox.IsChecked = !prefs.SuppressReadingStreakPopup;
        EnableDiscordRichPresenceCheckBox.IsChecked = prefs.EnableDiscordRichPresence;
        ShowSourceHealthCheckBox.IsChecked = prefs.ShowSourceHealthPanel;
        EnableHardwareAccelerationCheckBox.IsChecked = prefs.EnableHardwareAcceleration;
        EnableAutomaticUpdatesCheckBox.IsChecked = prefs.EnableAutomaticUpdates;


        var fastStartup = prefs.EnableFastStartup;
        var extendedWarmup = prefs.EnableExtendedSplashWarmup;
        if (fastStartup && extendedWarmup)
        {
            fastStartup = false;
            prefs.EnableFastStartup = false;
        }

        EnableFastStartupCheckBox.IsChecked = fastStartup;
        EnableExtendedSplashWarmupCheckBox.IsChecked = extendedWarmup;
        EnableAdultSourcesCheckBox.IsChecked = prefs.EnableAdultSources;
        EnableArtworkBackdropCheckBox.IsChecked = prefs.EnableArtworkBackdrop;
        if (EnableAnimatedHeroBackdropCheckBox != null)
            EnableAnimatedHeroBackdropCheckBox.IsChecked = prefs.EnableAnimatedHeroBackdrop;

        if (EnableReaderFocusModeCheckBox != null)
            EnableReaderFocusModeCheckBox.IsChecked = prefs.EnableReaderFocusMode;
        if (AutoHideReaderCursorCheckBox != null)
            AutoHideReaderCursorCheckBox.IsChecked = prefs.AutoHideReaderCursor;
        if (AutoHideCursorDistanceSlider != null)
            AutoHideCursorDistanceSlider.Value = prefs.ReaderCursorRevealDistance;
        UpdateAutoHideCursorDistanceVisibility(prefs.AutoHideReaderCursor);
        if (LightNovelFontSizeSlider != null)
            LightNovelFontSizeSlider.Value = prefs.LightNovelFontSize;
        if (LightNovelLineWidthSlider != null)
            LightNovelLineWidthSlider.Value = prefs.LightNovelLineWidth;

        var ambientMode = prefs.EnableReaderAmbientMode;
        EnableReaderAmbientModeCheckBox.IsChecked = ambientMode;
        if (AmbientModeAdvancedCheckBox != null)
            AmbientModeAdvancedCheckBox.IsChecked = false;
        ReduceMotionCheckBox.IsChecked = prefs.ReduceMotion;
        ShowCardPointerFocusRingCheckBox.IsChecked = prefs.ShowCardPointerFocusRing;
        MainWindow.GlobalAnimationsPaused = prefs.ReduceMotion;
        EnableSmoothScrollingCheckBox.IsChecked = prefs.EnableSmoothScrolling;
        if (EnableReaderPageVirtualizationCheckBox != null)
            EnableReaderPageVirtualizationCheckBox.IsChecked = prefs.EnableReaderPageVirtualization;
        if (EnableAnimeIntroAutoSkipCheckBox != null)
            EnableAnimeIntroAutoSkipCheckBox.IsChecked = prefs.EnableAnimeIntroAutoSkip;
        if (PreferredAnimeAudioComboBox != null)
            PreferredAnimeAudioComboBox.SelectedIndex = string.Equals(prefs.PreferredAnimeAudio, "dub", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (EnableNewChapterNotificationsCheckBox != null)
            EnableNewChapterNotificationsCheckBox.IsChecked = prefs.EnableNewChapterNotifications;


        AmbientIntensitySlider.Value = prefs.AmbientIntensity;
        AmbientSaturationSlider.Value = prefs.AmbientSaturation;
        AmbientBrightnessSlider.Value = prefs.AmbientBrightness;
        if (EnableDynamicAmbientMotionCheckBox != null)
            EnableDynamicAmbientMotionCheckBox.IsChecked = prefs.EnableDynamicAmbientMotion;
        UpdateDynamicAmbientStylesVisibility(prefs.EnableDynamicAmbientMotion);
        SelectDynamicAmbientShapeStyleInUi(prefs.DynamicAmbientShapeStyle);
        if (AmbientUseLookaheadMixingCheckBox != null)
            AmbientUseLookaheadMixingCheckBox.IsChecked = prefs.AmbientUseLookaheadMixing;
        if (AmbientReactsToScrollCheckBox != null)
            AmbientReactsToScrollCheckBox.IsChecked = prefs.AmbientReactsToScroll;
        if (AmbientTransitionMixAmountSlider != null)
            AmbientTransitionMixAmountSlider.Value = prefs.AmbientTransitionMixAmount;

        UpdateAmbientSliderValueTexts();

        if (AmbientUseLookaheadMixingCheckBox != null)
        {
            AmbientUseLookaheadMixingCheckBox.Checked += OnLookaheadMixingChanged;
            AmbientUseLookaheadMixingCheckBox.Unchecked += OnLookaheadMixingChanged;
        }

        if (AmbientReactsToScrollCheckBox != null)
        {
            AmbientReactsToScrollCheckBox.Checked += OnAmbientScrollReactionChanged;
            AmbientReactsToScrollCheckBox.Unchecked += OnAmbientScrollReactionChanged;
        }

        var sideColor = NormalizeHexColor(prefs.ReaderSideColor);
        if (ReaderSideColorTextBox != null)
        {
            ReaderSideColorTextBox.Text = sideColor;
        }

        ApplyColorPreview(sideColor);

        UpdateOptionalFeatureHints();
        UpdateMediaModeSpecificSettingsUi();

        _suppressPreferenceEvents = false;

        UpdateLocalOnlyModeUi(prefs.EnableLocalOnlyMode);
        _lastAppliedLocalOnlyMode = prefs.EnableLocalOnlyMode;
        UpdateSyncStatusLabels();
        UpdateLabels();
        RefreshOfflineStorageUsageAsync();
        UpdateHardwareAccelerationStatus();
        UpdateAutomaticUpdatesStatus();
        InitializeSettingsSections();
        if (!PrefersReducedMotion)
        {
            AnimateSettingsSectionCardsEntrance();
        }
        else
        {
            SetSettingsSectionCardsVisibleWithoutAnimation();
        }
        _ = UpdateDatabaseSectionStatus();
    }

    private void UpdateOptionalFeatureHints()
    {
        UpdateAmbientConfigPanelVisibility();
        UpdateReaderSideColorControlsAvailability();
    }

    private void UpdateMediaModeSpecificSettingsUi()
    {
        var mode = UserPreferencesService.Instance.AppMediaMode;
        var animeMode = mode == Nf10.Core.Models.AppMediaMode.Anime;

        if (ActivityTrackingHeader != null)
        {
            ActivityTrackingHeader.Text = animeMode ? "Watching activity" : "Reading activity";
        }

        if (ActivityInsightsLabel != null)
        {
            ActivityInsightsLabel.Text = animeMode ? "Track watching insights" : "Track reading insights";
        }

        if (ReadingInsightsCheckBox != null)
        {
            AutomationProperties.SetName(ReadingInsightsCheckBox, animeMode
                ? "Track watching insights"
                : "Track reading insights");
        }

        if (ActivityInsightsHintText != null)
        {
            ActivityInsightsHintText.Text = animeMode
                ? "Builds weekly and monthly trends, watching streaks, and peak viewing times from your local activity."
                : "Builds weekly and monthly trends, reading streaks, and peak reading times from your local activity.";
        }

        if (ActivityStreakPopupLabel != null)
        {
            ActivityStreakPopupLabel.Text = animeMode
                ? "Show watching streak popup on startup"
                : "Show reading streak popup on startup";
        }

        if (ShowReadingStreakPopupCheckBox != null)
        {
            AutomationProperties.SetName(ShowReadingStreakPopupCheckBox, animeMode
                ? "Show watching streak popup on startup"
                : "Show reading streak popup on startup");
        }

        if (ContentNotificationsHeader != null)
        {
            ContentNotificationsHeader.Text = animeMode ? "Episode notifications" : "Notifications";
        }

        if (NewContentNotificationsLabel != null)
        {
            NewContentNotificationsLabel.Text = animeMode ? "New episode notifications" : "New chapter notifications";
        }

        if (NewChapterNotificationsHintText != null)
        {
            NewChapterNotificationsHintText.Text = animeMode
                ? "Shows a tray popup when a bookmarked series gets a new episode."
                : "Shows a tray popup when a bookmarked series gets a new chapter.";
        }

        if (EnableNewChapterNotificationsCheckBox != null)
        {
            AutomationProperties.SetName(EnableNewChapterNotificationsCheckBox, animeMode
                ? "New episode notifications"
                : "New chapter notifications");
        }

        if (DiscordRichPresenceHintText != null)
        {
            DiscordRichPresenceHintText.Text = animeMode
                ? "Shows your current anime or episode through the default Hidden Discord app."
                : "Shows your current manga or chapter through the default Hidden Discord app.";
        }

        if (UsageSectionContent != null)
        {
            _settingsSectionExpandedHeights[UsageSectionContent] = MeasureSectionHeight(UsageSectionContent);
        }
    }

    private bool CheckAmbientModeActiveForSideColor()
    {
        var isAmbient = EnableReaderAmbientModeCheckBox?.IsChecked == true;
        var isDynamic = EnableDynamicAmbientMotionCheckBox?.IsChecked == true;
        if (isAmbient || isDynamic)
        {
            var modeName = (isAmbient && isDynamic)
                ? "Ambient Mode and Dynamic Animated Ambient Mode are"
                : isAmbient
                    ? "Ambient Mode is"
                    : "Dynamic Animated Ambient Mode is";
            DarkMessageBox.Show(
                this,
                "Ambient Mode Active",
                $"{modeName} currently enabled.\n\nYou cannot change the side background color while ambient lighting is active. Please turn off Ambient Mode first.",
                "OK");
            return true;
        }
        return false;
    }

    private void UpdateReaderSideColorControlsAvailability()
    {
        var ambientActive = EnableReaderAmbientModeCheckBox?.IsChecked == true
            || EnableDynamicAmbientMotionCheckBox?.IsChecked == true;

        if (ReaderSideColorAmbientWarningText != null)
        {
            ReaderSideColorAmbientWarningText.Visibility = ambientActive ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ambientActive)
        {
            CollapseColorWheelPicker();
        }
    }

    private void CollapseColorWheelPicker()
    {
        if (ToggleColorWheelBtn?.IsChecked == true)
        {
            WithSuppressedPreferenceEvents(() => ToggleColorWheelBtn.IsChecked = false);
        }

        if (ColorWheelContainer != null)
        {
            ColorWheelContainer.Visibility = Visibility.Collapsed;
        }

        ReleaseColorWheelCapture();
    }

    private void ReleaseColorWheelCapture()
    {
        if (!_isPickingColor)
        {
            return;
        }

        _isPickingColor = false;
        ColorWheelImage?.ReleaseMouseCapture();
    }

    private void UpdateAmbientConfigPanelVisibility()
    {
        var ambientEnabled = IsAnyAmbientModeEnabled();
        var ambientAdvanced = AmbientModeAdvancedCheckBox?.IsChecked == true;

        if (AmbientModeAdvancedCheckBox != null)
        {
            AmbientModeAdvancedCheckBox.Visibility = ambientEnabled ? Visibility.Visible : Visibility.Collapsed;
            if (!ambientEnabled && AmbientModeAdvancedCheckBox.IsChecked == true)
            {
                WithSuppressedPreferenceEvents(() => AmbientModeAdvancedCheckBox.IsChecked = false);
            }
        }

        var showConfig = ambientEnabled && ambientAdvanced;
        if (AmbientConfigPanel != null)
        {
            AmbientConfigPanel.Visibility = showConfig ? Visibility.Visible : Visibility.Collapsed;
        }


    }

    private void OnAmbientModeAdvancedChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange()) return;
        UpdateOptionalFeatureHints();
    }

    private bool ShouldIgnorePreferenceChange() =>
        _suppressPreferenceEvents || !IsLoaded || _isClosing || _isClosed;

    private void WithSuppressedPreferenceEvents(Action action)
    {
        var restoreSuppression = _suppressPreferenceEvents;
        _suppressPreferenceEvents = true;
        try
        {
            action();
        }
        finally
        {
            _suppressPreferenceEvents = restoreSuppression;
        }
    }

    private void OnCacheSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ShouldIgnorePreferenceChange() || CacheLimitLabel == null || CacheUsageLabel == null) return;

        var mb = (long)CacheSizeSlider.Value;
        ImageCacheService.Instance.MaxCacheBytes = mb * 1024 * 1024;
        UpdateLabels();
    }

    private void OnClearCacheClick(object sender, RoutedEventArgs e)
    {
        var confirmation = DarkMessageBox.Show(this, "Clear Cache",
            "This will delete all cached manga page images. They will be re-downloaded when needed.\n\nDo you want to continue?",
            "Yes", "No");

        if (confirmation != "Yes")
        {
            return;
        }

        ApplicationCacheCoordinator.ClearAllCaches(includeUiCaches: true);
        UpdateLabels();
    }

    private async void OnResetAppDataClick(object sender, RoutedEventArgs e)
    {
        var confirmation = DarkMessageBox.Show(this, "Reset App Data",
            "This will reset Hidden to a fresh state.\n\nIt will delete bookmarks, read history, insights, offline chapters, cache, and session state.\n\nDo you want to continue?",
            "Yes", "No");

        if (confirmation != "Yes")
        {
            return;
        }

        ResetAppDataButton.IsEnabled = false;
        try
        {
            await ResetApplicationDataToFreshStateAsync();

            var restartNow = DarkMessageBox.Show(this, "Reset Complete",
                "Reset complete. Restart Hidden now to fully apply the fresh-state defaults?",
                "Yes", "No");

            if (restartNow == "Yes")
            {
                Application.Current.Shutdown();
            }
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show(this, "Reset App Data", $"Reset failed: {UiCopy.SanitizeDetail(ex.Message)}", "OK");
        }
        finally
        {
            if (!_isClosed)
            {
                ResetAppDataButton.IsEnabled = true;
            }
        }
    }

    private void OnLightNovelFontSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ShouldIgnorePreferenceChange() || LightNovelFontSizeSlider == null)
        {
            return;
        }

        var value = sender is Slider slider ? slider.Value : LightNovelFontSizeSlider.Value;
        UserPreferencesService.Instance.LightNovelFontSize = value;
        UpdateLabels();
    }

    private void OnLightNovelLineWidthChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ShouldIgnorePreferenceChange() || LightNovelLineWidthSlider == null)
        {
            return;
        }

        var value = sender is Slider slider ? slider.Value : LightNovelLineWidthSlider.Value;
        UserPreferencesService.Instance.LightNovelLineWidth = value;
        UpdateLabels();
    }

    private async void OnLightNovelNarratorInstallClick(object sender, RoutedEventArgs e)
    {
        if (LightNovelNarratorInstallButton != null)
        {
            LightNovelNarratorInstallButton.IsEnabled = false;
        }

        try
        {
            await LightNovelNarratorPrompts.InstallVoicesAsync(this);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.narrator", ex.Message);
            DarkMessageBox.Show(this, "Narrator voices", ex.Message, "OK");
        }
        finally
        {
            RefreshLightNovelNarratorUi();
            if (LightNovelNarratorInstallButton != null)
            {
                LightNovelNarratorInstallButton.IsEnabled = true;
            }
        }
    }

    private async void OnLightNovelNarratorPreviewClick(object sender, RoutedEventArgs e)
    {
        if (!LightNovelNarrator.IsInstalled)
        {
            DarkMessageBox.Show(this, "Narrator voices", "Install the voices first. You can do that from this page.", "OK");
            return;
        }

        try
        {
            if (LightNovelNarratorStatus != null)
            {
                LightNovelNarratorStatus.Text = LightNovelNarrator.IsEngineReady
                    ? "Preparing the preview…"
                    : "Loading the voice model…";
            }

            await LightNovelNarratorPrompts.PreviewSelectedAsync(
                CancellationToken.None,
                text =>
                {
                    if (LightNovelNarratorStatus != null)
                    {
                        LightNovelNarratorStatus.Text = text;
                    }
                });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.narrator", ex.Message);
            DarkMessageBox.Show(this, "Narrator voices", ex.Message, "OK");
        }
        finally
        {
            RefreshLightNovelNarratorUi();
        }
    }

    private void OnLightNovelNarratorSamplesClick(object sender, RoutedEventArgs e)
    {
        LightNovelNarratorPrompts.ShowVoiceSamples(this);
        RefreshLightNovelNarratorUi();
    }

    private async void OnLightNovelNarratorDeleteClick(object sender, RoutedEventArgs e)
    {
        if (!LightNovelNarrator.IsInstalled)
        {
            return;
        }

        var choice = DarkMessageBox.Show(
            this,
            "Delete narrator voices",
            "Remove the downloaded narrator voices from this PC? You can download them again from Settings or when you next open Light Novel mode.",
            "Delete",
            "Cancel");
        if (!string.Equals(choice, "Delete", StringComparison.Ordinal))
        {
            return;
        }

        if (LightNovelNarratorDeleteButton != null)
        {
            LightNovelNarratorDeleteButton.IsEnabled = false;
        }

        try
        {
            await LightNovelNarrator.DeleteInstalledAsync();
            UserPreferencesService.Instance.LightNovelNarratorOfferSeen = false;
            RefreshLightNovelNarratorUi();
            if (LightNovelNarratorStatus != null)
            {
                LightNovelNarratorStatus.Text = "Deleted. You’ll be asked again next time you open Light Novel mode.";
            }
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show(this, "Narrator voices", ex.Message, "OK");
        }
        finally
        {
            if (LightNovelNarratorDeleteButton != null)
            {
                LightNovelNarratorDeleteButton.IsEnabled = LightNovelNarrator.IsInstalled;
            }
        }
    }

    private void OnLightNovelNarratorVoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || LightNovelNarratorVoiceCombo?.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        UserPreferencesService.Instance.LightNovelNarratorVoice = item.Tag as string ?? UserPreferencesService.DefaultLightNovelNarratorVoice;
    }

    private void OnLightNovelNarratorSpeedChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ShouldIgnorePreferenceChange() || LightNovelNarratorSpeedSlider == null)
            return;

        UserPreferencesService.Instance.LightNovelNarratorSpeed = LightNovelNarratorSpeedSlider.Value;
        UpdateLabels();
    }

    private void OnLightNovelNarratorPauseChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ShouldIgnorePreferenceChange() || LightNovelNarratorPauseSlider == null)
            return;

        UserPreferencesService.Instance.LightNovelNarratorParagraphPauseSeconds = LightNovelNarratorPauseSlider.Value;
        UpdateLabels();
    }

    private void OnLightNovelNarratorVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ShouldIgnorePreferenceChange() || LightNovelNarratorVolumeSlider == null)
            return;

        UserPreferencesService.Instance.LightNovelNarratorVolume = LightNovelNarratorVolumeSlider.Value;
        UpdateLabels();
    }

    private void OnLightNovelNarratorPrefetchChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || LightNovelNarratorPrefetchCheckBox == null) return;
        UserPreferencesService.Instance.LightNovelNarratorPrefetchParagraphs = LightNovelNarratorPrefetchCheckBox.IsChecked == true;
    }

    private void RefreshLightNovelNarratorUi()
    {
        if (LightNovelNarratorStatus == null || LightNovelNarratorVoiceCombo == null)
        {
            return;
        }

        var installed = LightNovelNarrator.IsInstalled;
        LightNovelNarratorStatus.Text = installed
            ? "Installed on this PC. Preview plays the selected voice for 3 seconds."
            : "Not installed. Listen to voice samples and choose your default. The shared narrator model download is about 350 MB.";
        if (LightNovelNarratorInstallButton != null)
        {
            LightNovelNarratorInstallButton.Content = installed ? "Reinstall voices (~350 MB)" : "Install voices (~350 MB)";
        }

        if (LightNovelNarratorPreviewButton != null)
        {
            LightNovelNarratorPreviewButton.IsEnabled = installed;
        }

        if (LightNovelNarratorDeleteButton != null)
        {
            LightNovelNarratorDeleteButton.IsEnabled = installed;
        }

        LightNovelNarratorVoiceCombo.IsEnabled = installed;
        var preferences = UserPreferencesService.Instance;
        if (LightNovelNarratorSpeedSlider != null) LightNovelNarratorSpeedSlider.Value = preferences.LightNovelNarratorSpeed;
        if (LightNovelNarratorPauseSlider != null) LightNovelNarratorPauseSlider.Value = preferences.LightNovelNarratorParagraphPauseSeconds;
        if (LightNovelNarratorVolumeSlider != null) LightNovelNarratorVolumeSlider.Value = preferences.LightNovelNarratorVolume;
        UpdateLabels();
        if (LightNovelNarratorVoiceCombo.Items.Count == 0)
        {
            foreach (var voice in LightNovelNarrator.Voices)
            {
                LightNovelNarratorVoiceCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{voice.Name} — {voice.Kind.ToLowerInvariant()}",
                    Tag = voice.Id,
                });
            }
        }

        var selected = UserPreferencesService.Instance.LightNovelNarratorVoice;
        for (var index = 0; index < LightNovelNarratorVoiceCombo.Items.Count; index++)
        {
            if (LightNovelNarratorVoiceCombo.Items[index] is ComboBoxItem item
                && string.Equals(item.Tag as string, selected, StringComparison.Ordinal))
            {
                LightNovelNarratorVoiceCombo.SelectedIndex = index;
                return;
            }
        }
    }

    private void OnReaderScrollSpeedChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ShouldIgnorePreferenceChange() || ReaderScrollSpeedLabel == null)
        {
            return;
        }

        var value = sender is Slider slider ? slider.Value : ReaderScrollSpeedSlider.Value;
        Nf10.Desktop.Services.UserPreferencesService.Instance.ReaderScrollMultiplier = value;
        UpdateLabels();
    }

    private void OnEnableSmoothScrollingChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableSmoothScrollingCheckBox == null)
        {
            return;
        }

        Nf10.Desktop.Services.UserPreferencesService.Instance.EnableSmoothScrolling = EnableSmoothScrollingCheckBox.IsChecked == true;
    }

    private void OnEnableReaderPageVirtualizationChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableReaderPageVirtualizationCheckBox == null)
        {
            return;
        }

        Nf10.Desktop.Services.UserPreferencesService.Instance.EnableReaderPageVirtualization =
            EnableReaderPageVirtualizationCheckBox.IsChecked == true;
    }

    private void OnEnableAnimeIntroAutoSkipChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableAnimeIntroAutoSkipCheckBox == null)
        {
            return;
        }

        UserPreferencesService.Instance.EnableAnimeIntroAutoSkip =
            EnableAnimeIntroAutoSkipCheckBox.IsChecked == true;
    }

    private void OnPreferredAnimeAudioSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || PreferredAnimeAudioComboBox?.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        var tag = item.Tag as string;
        UserPreferencesService.Instance.PreferredAnimeAudio = string.Equals(tag, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
    }

    private void OnEnableNewChapterNotificationsChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableNewChapterNotificationsCheckBox == null)
        {
            return;
        }

        Nf10.Desktop.Services.UserPreferencesService.Instance.EnableNewChapterNotifications =
            EnableNewChapterNotificationsCheckBox.IsChecked == true;
    }

    private void OnStartWithWindowsChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || StartWithWindowsCheckBox == null)
        {
            return;
        }

        var enabled = StartWithWindowsCheckBox.IsChecked == true;
        if (!StartupRegistrationService.TrySetEnabled(enabled, out var error))
        {
            var safeError = UiCopy.SanitizeDetail(error);
            DarkMessageBox.Show(
                this,
                "Settings",
                string.IsNullOrWhiteSpace(safeError)
                    ? "Unable to update the startup setting."
                    : $"Unable to update the startup setting: {safeError}",
                "OK");

            WithSuppressedPreferenceEvents(() =>
            {
                StartWithWindowsCheckBox.IsChecked = StartupRegistrationService.IsEnabled();
            });
            return;
        }

        Nf10.Desktop.Services.UserPreferencesService.Instance.StartWithWindows = enabled;
    }

    private void OnMinimizeToTrayChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || MinimizeToTrayCheckBox == null)
        {
            return;
        }

        Nf10.Desktop.Services.UserPreferencesService.Instance.MinimizeToTray = MinimizeToTrayCheckBox.IsChecked == true;
    }

    private void OnSessionResumeChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || SessionResumeCheckBox == null)
        {
            return;
        }

        var enabled = SessionResumeCheckBox.IsChecked == true;
        UserPreferencesService.Instance.EnableSessionResume = enabled;
        if (!enabled)
        {
            SessionResumeService.Instance.Clear();
        }
    }

    private void OnEnableLocalOnlyModeChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableLocalOnlyModeCheckBox == null)
        {
            return;
        }

        if (App.IsSourceBuildLocalOnly)
        {
            WithSuppressedPreferenceEvents(() => EnableLocalOnlyModeCheckBox.IsChecked = true);
            UpdateLocalOnlyModeUi(enabled: true);
            return;
        }

        var enabled = EnableLocalOnlyModeCheckBox.IsChecked == true;
        UserPreferencesService.Instance.EnableLocalOnlyMode = enabled;


    }

    private void OnReadingInsightsChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || ReadingInsightsCheckBox == null)
        {
            return;
        }

        UserPreferencesService.Instance.EnableReadingInsights = ReadingInsightsCheckBox.IsChecked == true;
    }

    private void OnShowReadingStreakPopupChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || ShowReadingStreakPopupCheckBox == null)
        {
            return;
        }


        UserPreferencesService.Instance.SuppressReadingStreakPopup =
            ShowReadingStreakPopupCheckBox.IsChecked != true;
    }

    private void OnEnableDiscordRichPresenceChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableDiscordRichPresenceCheckBox == null)
        {
            return;
        }

        var enabled = EnableDiscordRichPresenceCheckBox.IsChecked == true;
        UserPreferencesService.Instance.EnableDiscordRichPresence = enabled;

        if (enabled)
        {
            DiscordRichPresenceService.Instance.Initialize();
            DiscordRichPresenceService.Instance.PublishIdlePresence();
            return;
        }

        DiscordRichPresenceService.Instance.Dispose();
    }

    private void OnEnableAdultSourcesChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableAdultSourcesCheckBox == null)
        {
            return;
        }
 
        UserPreferencesService.Instance.EnableAdultSources = EnableAdultSourcesCheckBox.IsChecked == true;
        UpdateOptionalFeatureHints();
        DarkMessageBox.Show(this, "Restart Required",
            "18+ source visibility changes take effect after you restart Hidden.",
            "OK");
    }

    private void OnEnableArtworkBackdropChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableArtworkBackdropCheckBox == null)
        {
            return;
        }

        UserPreferencesService.Instance.EnableArtworkBackdrop = EnableArtworkBackdropCheckBox.IsChecked == true;
        UpdateOptionalFeatureHints();
    }

    private void OnEnableAnimatedHeroBackdropChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableAnimatedHeroBackdropCheckBox == null)
        {
            return;
        }

        UserPreferencesService.Instance.EnableAnimatedHeroBackdrop = EnableAnimatedHeroBackdropCheckBox.IsChecked == true;
    }

    private void OnEnableReaderFocusModeChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableReaderFocusModeCheckBox == null)
        {
            return;
        }

        UserPreferencesService.Instance.EnableReaderFocusMode = EnableReaderFocusModeCheckBox.IsChecked == true;
        UpdateOptionalFeatureHints();
    }

    private void OnAutoHideReaderCursorChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || AutoHideReaderCursorCheckBox == null)
        {
            return;
        }

        var enabled = AutoHideReaderCursorCheckBox.IsChecked == true;
        UserPreferencesService.Instance.AutoHideReaderCursor = enabled;
        UpdateAutoHideCursorDistanceVisibility(enabled);
    }

    private void OnAutoHideCursorDistanceChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ShouldIgnorePreferenceChange() || AutoHideCursorDistanceLabel == null)
        {
            return;
        }

        var value = sender is Slider slider ? slider.Value : AutoHideCursorDistanceSlider.Value;
        UserPreferencesService.Instance.ReaderCursorRevealDistance = value;
        UpdateLabels();
    }

    private void UpdateAutoHideCursorDistanceVisibility(bool enabled)
    {
        if (AutoHideCursorDistancePanel != null)
        {
            AutoHideCursorDistancePanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnEnableReaderAmbientModeChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableReaderAmbientModeCheckBox == null)
        {
            return;
        }

        var isEnabled = EnableReaderAmbientModeCheckBox.IsChecked == true;
        if (!isEnabled
            && EnableDynamicAmbientMotionCheckBox?.IsChecked != true
            && AmbientModeAdvancedCheckBox != null)
        {
            WithSuppressedPreferenceEvents(() => AmbientModeAdvancedCheckBox.IsChecked = false);
        }

        UserPreferencesService.Instance.EnableReaderAmbientMode = isEnabled;
        UpdateOptionalFeatureHints();

        if (isEnabled)
            CheckAndWarnHardwareAcceleration();
    }

    private void CheckAndWarnHardwareAcceleration()
    {
        if (!UserPreferencesService.Instance.EnableHardwareAcceleration)
        {
            var result = DarkMessageBox.Show(
                this,
                "Hardware Acceleration Warning",
                "Enabling Ambient Mode without GPU hardware acceleration can cause significant performance lag. Would you like to enable GPU hardware acceleration now, or continue using CPU rendering?",
                "Enable GPU",
                "Use CPU"
            );

            if (result == "Enable GPU")
            {
                if (EnableHardwareAccelerationCheckBox != null)
                {
                    WithSuppressedPreferenceEvents(() => EnableHardwareAccelerationCheckBox.IsChecked = true);
                    UserPreferencesService.Instance.EnableHardwareAcceleration = true;
                    _ = GraphicsAccelerationService.ApplyProcessRenderMode(true);
                }
                else
                {
                    UserPreferencesService.Instance.EnableHardwareAcceleration = true;
                    _ = GraphicsAccelerationService.ApplyProcessRenderMode(true);
                }

                UpdateHardwareAccelerationStatus();
            }
        }
    }

    private bool IsAnyAmbientModeEnabled() =>
        EnableReaderAmbientModeCheckBox?.IsChecked == true
        || EnableDynamicAmbientMotionCheckBox?.IsChecked == true;

    private bool IsAmbientConfigActive()
    {
        return IsAnyAmbientModeEnabled() && AmbientModeAdvancedCheckBox?.IsChecked == true;
    }

    private void OnAmbientSettingChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ShouldIgnorePreferenceChange() || !IsAmbientConfigActive())
        {
            return;
        }

        var prefs = UserPreferencesService.Instance;
        var slider = sender as Slider ?? e.Source as Slider;

        if (slider == AmbientIntensitySlider || ReferenceEquals(sender, AmbientIntensitySlider))
        {
            prefs.AmbientIntensity = AmbientIntensitySlider.Value;
        }
        else if (slider == AmbientSaturationSlider || ReferenceEquals(sender, AmbientSaturationSlider))
        {
            prefs.AmbientSaturation = AmbientSaturationSlider.Value;
        }
        else if (slider == AmbientBrightnessSlider || ReferenceEquals(sender, AmbientBrightnessSlider))
        {
            prefs.AmbientBrightness = AmbientBrightnessSlider.Value;
        }
        else if (sender == EnableDynamicAmbientMotionCheckBox || ReferenceEquals(sender, EnableDynamicAmbientMotionCheckBox))
        {
            prefs.EnableDynamicAmbientMotion = EnableDynamicAmbientMotionCheckBox?.IsChecked == true;
        }
        else if (sender == AmbientUseLookaheadMixingCheckBox || ReferenceEquals(sender, AmbientUseLookaheadMixingCheckBox))
        {
            prefs.AmbientUseLookaheadMixing = AmbientUseLookaheadMixingCheckBox?.IsChecked == true;
        }
        else if (slider == AmbientTransitionMixAmountSlider || ReferenceEquals(sender, AmbientTransitionMixAmountSlider))
        {
            prefs.AmbientTransitionMixAmount = AmbientTransitionMixAmountSlider.Value;
        }

        UpdateAmbientSliderValueTexts();
    }

    private void OnDynamicAmbientMotionChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableDynamicAmbientMotionCheckBox == null) return;
        var prefs = UserPreferencesService.Instance;
        var isEnabled = EnableDynamicAmbientMotionCheckBox.IsChecked == true;
        prefs.EnableDynamicAmbientMotion = isEnabled;
        UpdateDynamicAmbientStylesVisibility(isEnabled);
        if (!isEnabled
            && EnableReaderAmbientModeCheckBox?.IsChecked != true
            && AmbientModeAdvancedCheckBox?.IsChecked == true)
        {
            WithSuppressedPreferenceEvents(() => AmbientModeAdvancedCheckBox.IsChecked = false);
        }

        UpdateOptionalFeatureHints();
        if (isEnabled)
        {
            CheckAndWarnHardwareAcceleration();
        }
    }

    private void UpdateDynamicAmbientStylesVisibility(bool isDynamicEnabled)
    {
        if (DynamicAmbientStylesSubPanel != null)
        {
            DynamicAmbientStylesSubPanel.Visibility = isDynamicEnabled ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void SelectDynamicAmbientShapeStyleInUi(DynamicAmbientShapeStyle style)
    {
        if (DynamicAmbientShapeStyleComboBox == null) return;
        for (int i = 0; i < DynamicAmbientShapeStyleComboBox.Items.Count; i++)
        {
            if (DynamicAmbientShapeStyleComboBox.Items[i] is ComboBoxItem item
                && item.Tag is string tagStr
                && Enum.TryParse<DynamicAmbientShapeStyle>(tagStr, out var parsed)
                && parsed == style)
            {
                DynamicAmbientShapeStyleComboBox.SelectedIndex = i;
                UpdateDynamicAmbientShapeStyleDescription(style);
                break;
            }
        }
    }

    private void OnDynamicAmbientShapeStyleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || DynamicAmbientShapeStyleComboBox == null) return;
        if (DynamicAmbientShapeStyleComboBox.SelectedItem is ComboBoxItem item
            && item.Tag is string tagStr
            && Enum.TryParse<DynamicAmbientShapeStyle>(tagStr, out var style))
        {
            var prefs = UserPreferencesService.Instance;
            prefs.DynamicAmbientShapeStyle = style;
            UpdateDynamicAmbientShapeStyleDescription(style);
        }
    }

    private void UpdateDynamicAmbientShapeStyleDescription(DynamicAmbientShapeStyle style)
    {
        if (DynamicAmbientShapeStyleDescriptionText == null) return;
        DynamicAmbientShapeStyleDescriptionText.Text = style switch
        {
            DynamicAmbientShapeStyle.OrganicFluid => "2-octave fluid domain-warped liquid plasma with rubber-band scroll elasticity.",
            DynamicAmbientShapeStyle.Metaballs => "Organic merging and splitting liquid droplets drifting in harmonic orbits.",
            DynamicAmbientShapeStyle.AuroraCurtains => "Flowing celestial ribbon waves with layered silk vertical drapes.",
            DynamicAmbientShapeStyle.CrystalCaustics => "Shimmering cellular Voronoi light web resembling aquatic refractions.",
            DynamicAmbientShapeStyle.BreathingOrbs => "Pulsing radial glowing spheres with soft harmonic inhalation cycles.",
            DynamicAmbientShapeStyle.FloatingBokeh => "Drifting luminous atmospheric bokeh discs with depth-of-field blur.",
            DynamicAmbientShapeStyle.NebulaVortex => "Polar-coordinate celestial vortex with gentle spiraling galactic dust arms.",
            DynamicAmbientShapeStyle.RippleWaves => "Concentric undulating water shockwaves with soft harmonic interference.",
            _ => "Procedural dynamic ambient lighting."
        };
    }

    private void OnLookaheadMixingChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || AmbientUseLookaheadMixingCheckBox == null) return;
        var prefs = UserPreferencesService.Instance;
        prefs.AmbientUseLookaheadMixing = AmbientUseLookaheadMixingCheckBox.IsChecked == true;

    }

    private void OnAmbientScrollReactionChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || AmbientReactsToScrollCheckBox == null) return;
        var prefs = UserPreferencesService.Instance;
        prefs.AmbientReactsToScroll = AmbientReactsToScrollCheckBox.IsChecked == true;
    }

    private void UpdateAmbientSliderValueTexts()
    {
        if (AmbientIntensitySlider != null && AmbientIntensityValueText != null)
        {
            AmbientIntensityValueText.Text = $"{(int)(AmbientIntensitySlider.Value * 100)}%";
        }

        if (AmbientSaturationSlider != null && AmbientSaturationValueText != null)
        {
            AmbientSaturationValueText.Text = $"{(int)(AmbientSaturationSlider.Value * 100)}%";
        }

        if (AmbientBrightnessSlider != null && AmbientBrightnessValueText != null)
        {
            AmbientBrightnessValueText.Text = $"{(int)(AmbientBrightnessSlider.Value * 100)}%";
        }

        if (AmbientTransitionMixAmountSlider != null && AmbientMixAmountValueText != null)
        {
            AmbientMixAmountValueText.Text = $"{(int)(AmbientTransitionMixAmountSlider.Value * 100)}%";
        }
    }

    private void OnReduceMotionChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || ReduceMotionCheckBox == null)
        {
            return;
        }

        UserPreferencesService.Instance.ReduceMotion = ReduceMotionCheckBox.IsChecked == true;
        MainWindow.GlobalAnimationsPaused = UserPreferencesService.Instance.ReduceMotion;
        if (PrefersReducedMotion)
        {
            SetSettingsSectionCardsVisibleWithoutAnimation();
            SetSettingsSectionsWithoutAnimation();
        }
        UpdateOptionalFeatureHints();
    }

    private void OnShowCardPointerFocusRingChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || ShowCardPointerFocusRingCheckBox == null)
        {
            return;
        }

        UserPreferencesService.Instance.ShowCardPointerFocusRing = ShowCardPointerFocusRingCheckBox.IsChecked == true;
    }

    private void OnReaderSideColorPreviewClick(object sender, RoutedEventArgs e)
    {
        if (CheckAmbientModeActiveForSideColor())
        {
            e.Handled = true;
            return;
        }

        if (ToggleColorWheelBtn != null)
        {
            ToggleColorWheelBtn.IsChecked = ToggleColorWheelBtn.IsChecked != true;
            OnToggleColorWheelClick(ToggleColorWheelBtn, new RoutedEventArgs());
        }
    }

    private void OnReaderSideColorTextBoxPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (CheckAmbientModeActiveForSideColor())
        {
            e.Handled = true;
            Keyboard.ClearFocus();
        }
    }

    private void OnToggleColorWheelClick(object sender, RoutedEventArgs e)
    {
        if (CheckAmbientModeActiveForSideColor())
        {
            if (ToggleColorWheelBtn != null)
            {
                WithSuppressedPreferenceEvents(() => ToggleColorWheelBtn.IsChecked = false);
            }
            if (ColorWheelContainer != null)
            {
                ColorWheelContainer.Visibility = Visibility.Collapsed;
            }
            return;
        }

        if (ToggleColorWheelBtn.IsChecked == true)
        {
            ColorWheelContainer.Visibility = Visibility.Visible;
            UpdateColorIndicatorFromHex(ReaderSideColorTextBox.Text);
        }
        else
        {
            ColorWheelContainer.Visibility = Visibility.Collapsed;
        }
    }

    private void OnColorPresetClick(object sender, RoutedEventArgs e)
    {
        if (CheckAmbientModeActiveForSideColor())
        {
            return;
        }

        if (sender is Button btn && btn.Tag is string hex)
        {
            UpdateReaderSideColor(hex);
            UpdateColorIndicatorFromHex(hex);
        }
    }

    private void UpdateReaderSideColor(string hex)
    {
        if (ShouldIgnorePreferenceChange() || ReaderSideColorTextBox == null) return;

        var normalized = NormalizeHexColor(hex);
        if (!IsValidHexColor(normalized)) return;

        WithSuppressedPreferenceEvents(() => ReaderSideColorTextBox.Text = normalized);
        ApplyColorPreview(normalized);
        UserPreferencesService.Instance.ReaderSideColor = normalized;
    }

    private void ApplyColorPreview(string hex)
    {
        if (ReaderSideColorPreview == null)
        {
            return;
        }

        try
        {
            var normalized = NormalizeHexColor(hex);
            if (!IsValidHexColor(normalized))
            {
                return;
            }

            var color = (Color)ColorConverter.ConvertFromString(normalized);
            ReaderSideColorPreview.Background = new SolidColorBrush(color); // theme-audit: preview of the saved reader side colour
        }
        catch
        {

        }
    }

    private static string NormalizeHexColor(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return string.Empty;
        }

        hex = hex.Trim();
        if (!hex.StartsWith("#", StringComparison.Ordinal))
        {
            hex = "#" + hex;
        }

        return hex;
    }

    private bool IsValidHexColor(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return false;
        hex = hex.Trim();
        if (!hex.StartsWith("#")) return false;
        if (hex.Length != 7 && hex.Length != 9) return false;

        for (int i = 1; i < hex.Length; i++)
        {
            char c = hex[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    private bool _isPickingColor;

    private void OnColorWheelMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            _isPickingColor = true;
            ColorWheelImage.CaptureMouse();
            OnColorWheelClickOrMove(e.GetPosition(ColorWheelImage));
        }
    }

    private void OnColorWheelMouseMove(object sender, MouseEventArgs e)
    {
        if (_isPickingColor && e.LeftButton == MouseButtonState.Pressed)
        {
            OnColorWheelClickOrMove(e.GetPosition(ColorWheelImage));
        }
    }

    private void OnColorWheelMouseUp(object sender, MouseButtonEventArgs e)
    {
        ReleaseColorWheelCapture();
    }

    private void OnColorWheelClickOrMove(Point pt)
    {
        if (ColorWheelImage.Source is BitmapSource bitmap
            && ColorWheelImage.ActualWidth > 0
            && ColorWheelImage.ActualHeight > 0)
        {
            double scaleX = bitmap.PixelWidth / ColorWheelImage.ActualWidth;
            double scaleY = bitmap.PixelHeight / ColorWheelImage.ActualHeight;

            int pixelX = (int)(pt.X * scaleX);
            int pixelY = (int)(pt.Y * scaleY);

            if (pixelX >= 0 && pixelX < bitmap.PixelWidth && pixelY >= 0 && pixelY < bitmap.PixelHeight)
            {
                if (TrySampleColorWheelPixel(bitmap, pixelX, pixelY, out var color))
                {
                    string hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
                    UpdateReaderSideColor(hex);
                    PositionColorIndicator(pt);
                }
            }
        }
    }

    private void PositionColorIndicator(Point pt)
    {
        Canvas.SetLeft(ColorWheelMarker, pt.X);
        Canvas.SetTop(ColorWheelMarker, pt.Y);
    }

    private void UpdateColorIndicatorFromHex(string hex)
    {
        try
        {
            if (!IsValidHexColor(hex)) return;
            var color = (Color)ColorConverter.ConvertFromString(hex);

            double r = color.R / 255.0;
            double g = color.G / 255.0;
            double b = color.B / 255.0;

            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double delta = max - min;

            double hue = 0;
            if (delta > 0.0001)
            {
                if (Math.Abs(max - r) < 0.0001)
                {
                    hue = (g - b) / delta;
                }
                else if (Math.Abs(max - g) < 0.0001)
                {
                    hue = 2.0 + (b - r) / delta;
                }
                else
                {
                    hue = 4.0 + (r - g) / delta;
                }
                hue *= 60.0;
                if (hue < 0) hue += 360.0;
            }

            double saturation = max > 0.0001 ? delta / max : 0;

            double center = 75.0;
            double radius = 73.0;

            double angleRad = hue * Math.PI / 180.0;
            double dist = saturation * radius;

            double x = center + dist * Math.Cos(angleRad);
            double y = center + dist * Math.Sin(angleRad);

            Canvas.SetLeft(ColorWheelMarker, x);
            Canvas.SetTop(ColorWheelMarker, y);
        }
        catch
        {

        }
    }

    private void OnReaderSideColorTextBoxLostFocus(object sender, RoutedEventArgs e)
    {
        var normalized = NormalizeHexColor(ReaderSideColorTextBox.Text);
        if (IsValidHexColor(normalized))
        {
            UpdateReaderSideColor(normalized);
            UpdateColorIndicatorFromHex(normalized);
            return;
        }

        var restored = NormalizeHexColor(UserPreferencesService.Instance.ReaderSideColor);
        ReaderSideColorTextBox.Text = restored;
        ApplyColorPreview(restored);
        UpdateColorIndicatorFromHex(restored);
    }

    private void OnReaderSideColorTextBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Keyboard.ClearFocus();
        }
    }

    private void OnShowSourceHealthChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || ShowSourceHealthCheckBox == null)
        {
            return;
        }

        UserPreferencesService.Instance.ShowSourceHealthPanel = ShowSourceHealthCheckBox.IsChecked == true;
    }

    private void OnEnableExtendedSplashWarmupChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableExtendedSplashWarmupCheckBox == null)
        {
            return;
        }

        var enabled = EnableExtendedSplashWarmupCheckBox.IsChecked == true;
        UserPreferencesService.Instance.EnableExtendedSplashWarmup = enabled;

        if (enabled)
        {
            WithSuppressedPreferenceEvents(() =>
            {
                if (EnableFastStartupCheckBox != null)
                {
                    EnableFastStartupCheckBox.IsChecked = false;
                }

                UserPreferencesService.Instance.EnableFastStartup = false;
            });
        }
    }

    private void OnEnableFastStartupChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableFastStartupCheckBox == null)
        {
            return;
        }

        var enabled = EnableFastStartupCheckBox.IsChecked == true;
        UserPreferencesService.Instance.EnableFastStartup = enabled;

        if (enabled)
        {
            WithSuppressedPreferenceEvents(() =>
            {
                if (EnableExtendedSplashWarmupCheckBox != null)
                {
                    EnableExtendedSplashWarmupCheckBox.IsChecked = false;
                }

                UserPreferencesService.Instance.EnableExtendedSplashWarmup = false;
            });
        }
    }

    private void OnEnableHardwareAccelerationChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableHardwareAccelerationCheckBox == null)
        {
            return;
        }

        var enabled = EnableHardwareAccelerationCheckBox.IsChecked == true;
        UserPreferencesService.Instance.EnableHardwareAcceleration = enabled;
        _ = GraphicsAccelerationService.ApplyProcessRenderMode(enabled);
        UpdateHardwareAccelerationStatus();
    }

    private void OnEnableAutomaticUpdatesChanged(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || EnableAutomaticUpdatesCheckBox == null)
        {
            return;
        }

        UserPreferencesService.Instance.EnableAutomaticUpdates = EnableAutomaticUpdatesCheckBox.IsChecked == true;
        UpdateAutomaticUpdatesStatus();
    }

    private void UpdateAutomaticUpdatesStatus()
    {
        if (AutomaticUpdatesStatusText == null)
        {
            return;
        }

        AutomaticUpdatesStatusText.Text = UserPreferencesService.Instance.EnableAutomaticUpdates
            ? "On: installed builds download and apply GitHub updates on startup. Dev builds show a download prompt only."
            : "Off: no update checks on startup. You stay on the current version until you install manually.";
    }

    private void UpdateHardwareAccelerationStatus()
    {
        if (HardwareAccelerationStatusText == null)
        {
            return;
        }

        var enabled = UserPreferencesService.Instance.EnableHardwareAcceleration;
        HardwareAccelerationStatusText.Text = GraphicsAccelerationService.BuildSettingsSummary(enabled);
    }

    private void OnSettingsSectionToggleChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not ToggleButton toggle)
        {
            return;
        }

        if (!TryResolveSectionControls(toggle, out var content, out var chevron))
        {
            return;
        }

        var expanded = toggle.IsChecked == true;
        AnimateSettingsSection(content, expanded);
        AnimateSectionChevron(chevron, expanded ? 90 : 0, PrefersReducedMotion);
    }

    private void OnPrivacyShowMoreClick(object sender, RoutedEventArgs e)
    {
        if (PrivacyDetailsPanel is null || PrivacyShowMoreButton is null)
        {
            return;
        }

        var expand = PrivacyDetailsPanel.Visibility != Visibility.Visible;
        PrivacyDetailsPanel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        PrivacyShowMoreButton.Content = expand ? "Show less" : "Show more";
        if (PrivacySectionContent is not null)
        {
            _settingsSectionExpandedHeights[PrivacySectionContent] = MeasureSectionHeight(PrivacySectionContent);
        }
        try
        {
            AutomationProperties.SetName(
                PrivacyShowMoreButton,
                expand ? "Show less privacy and data details" : "Show more privacy and data details");
        }
        catch { }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        AnimateCloseAndShutdown();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            AnimateCloseAndShutdown();
            e.Handled = true;
        }
    }

    private void AnimateCloseAndShutdown()
    {
        if (_isClosing || _isClosed)
        {
            return;
        }

        _isClosing = true;

        if (PrefersReducedMotion)
        {
            if (!_isClosed)
            {
                Close();
            }

            return;
        }

        var easeOut = FindResource("EaseOutCubic") as CubicEase ?? new CubicEase { EasingMode = EasingMode.EaseOut };
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = easeOut,
        };
        fadeOut.Completed += (_, _) =>
        {
            if (!_isClosed)
            {
                Close();
            }
        };
        BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnTitleBarMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!WindowDragHelper.ShouldBeginDrag(e))
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch
        {

        }
    }

    private void UpdateLabels()
    {
        if (CacheLimitLabel == null || CacheUsageLabel == null || ReaderScrollSpeedLabel == null)
        {
            return;
        }

        var cache = ImageCacheService.Instance;
        var limitMb = cache.MaxCacheBytes / (1024.0 * 1024.0);
        var usedBytes = cache.GetCachedCacheSizeEstimateBytes();
        var usedMb = usedBytes / (1024.0 * 1024.0);
        var scrollMultiplier = Nf10.Desktop.Services.UserPreferencesService.Instance.ReaderScrollMultiplier;

        CacheLimitLabel.Text = $"Maximum: {limitMb:N0} MB";
        CacheUsageLabel.Text = $"Currently using {usedMb:N1} MB of {limitMb:N0} MB";
        ReaderScrollSpeedLabel.Text = $"Current: {scrollMultiplier.ToString("0.0", CultureInfo.InvariantCulture)}x";
        if (AutoHideCursorDistanceLabel != null)
        {
            var revealPx = Nf10.Desktop.Services.UserPreferencesService.Instance.ReaderCursorRevealDistance;
            AutoHideCursorDistanceLabel.Text = $"Reveal after {revealPx.ToString("0", CultureInfo.InvariantCulture)} px";
        }

        if (LightNovelFontSizeLabel != null && LightNovelFontSizeSlider != null)
        {
            LightNovelFontSizeLabel.Text = $"Font size {LightNovelFontSizeSlider.Value.ToString("0", CultureInfo.InvariantCulture)}";
        }

        if (LightNovelLineWidthLabel != null && LightNovelLineWidthSlider != null)
        {
            LightNovelLineWidthLabel.Text = $"Line width {LightNovelLineWidthSlider.Value.ToString("0", CultureInfo.InvariantCulture)}";
        }

        if (LightNovelNarratorSpeedLabel != null && LightNovelNarratorSpeedSlider != null)
        {
            LightNovelNarratorSpeedLabel.Text = $"Speaking speed {LightNovelNarratorSpeedSlider.Value.ToString("0.00", CultureInfo.InvariantCulture)}×";
        }

        if (LightNovelNarratorPauseLabel != null && LightNovelNarratorPauseSlider != null)
        {
            LightNovelNarratorPauseLabel.Text = $"Paragraph pause {LightNovelNarratorPauseSlider.Value.ToString("0.0", CultureInfo.InvariantCulture)} seconds";
        }

        if (LightNovelNarratorVolumeLabel != null && LightNovelNarratorVolumeSlider != null)
        {
            LightNovelNarratorVolumeLabel.Text = $"Narrator volume {(LightNovelNarratorVolumeSlider.Value * 100).ToString("0", CultureInfo.InvariantCulture)}%";
        }
    }

    private void RefreshOfflineStorageUsageAsync()
    {
        if (_isClosed || _isClosing || OfflineStorageUsageLabel is null)
        {
            return;
        }

        var version = System.Threading.Interlocked.Increment(ref _offlineStorageUsageGeneration);
        var replacement = new System.Threading.CancellationTokenSource();
        var previous = System.Threading.Interlocked.Exchange(ref _offlineStorageUsageCts, replacement);
        try { previous?.Cancel(); } catch { }

        OfflineStorageUsageLabel.Text = "Calculating offline storage…";
        _ = LoadOfflineStorageUsageAsync(version, replacement);
    }

    private async Task LoadOfflineStorageUsageAsync(
        int version,
        System.Threading.CancellationTokenSource cts)
    {
        try
        {
            var snapshot = await OfflineStorageService.Instance.GetSnapshotAsync(cts.Token);
            if (_isClosed
                || _isClosing
                || cts.IsCancellationRequested
                || version != _offlineStorageUsageGeneration
                || OfflineStorageUsageLabel is null)
            {
                return;
            }

            OfflineStorageUsageLabel.Text = OfflineStorageService.FormatUsageSummary(snapshot);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {

        }
        catch (Exception ex)
        {
            AppLogger.Warn("settings", $"Offline storage label failed: {ex.Message}");
            if (!_isClosed
                && !_isClosing
                && version == _offlineStorageUsageGeneration
                && OfflineStorageUsageLabel is not null)
            {
                OfflineStorageUsageLabel.Text = "Offline storage unavailable";
            }
        }
        finally
        {
            _ = System.Threading.Interlocked.CompareExchange(ref _offlineStorageUsageCts, null, cts);
            cts.Dispose();
        }
    }

    private int _syncStatusFeedbackVersion;
    private bool _syncRetryInFlight;

    private static bool IsLocalOnlyModeEnabled => UserPreferencesService.Instance.EnableLocalOnlyMode;

    private void UpdateLocalOnlyModeUi(bool enabled)
    {
        enabled |= App.IsSourceBuildLocalOnly;

        if (EnableLocalOnlyModeCheckBox != null)
        {
            if (App.IsSourceBuildLocalOnly && EnableLocalOnlyModeCheckBox.IsChecked != true)
            {
                WithSuppressedPreferenceEvents(() => EnableLocalOnlyModeCheckBox.IsChecked = true);
            }
            EnableLocalOnlyModeCheckBox.IsEnabled = !App.IsSourceBuildLocalOnly;
            EnableLocalOnlyModeCheckBox.ToolTip = App.IsSourceBuildLocalOnly
                ? "Source-checkout builds always run in Local-only mode."
                : null;
        }

        if (LocalOnlyModeNotice != null)
        {
            LocalOnlyModeNotice.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        }

        if (LocalOnlyModeNoticeText != null)
        {
            LocalOnlyModeNoticeText.Text = App.IsSourceBuildLocalOnly
                ? "This source build is forced into Local-only mode. Hidden does not send account or activity data to its cloud service. Bookmarks, progress, history, insights, and settings stay on this PC. Requests to manga/anime sources, Cloudflare, Discord Rich Presence, and GitHub updates may still send connection details such as your IP address to those providers. Data synced before this mode was enabled remains in your account."
                : "Hidden does not send account or activity data to its cloud service while Local-only mode is on. Bookmarks, progress, history, insights, and settings stay on this PC. Requests to manga/anime sources, Cloudflare, Discord Rich Presence, and GitHub updates may still send connection details such as your IP address to those providers. Data synced before this mode was enabled remains in your account.";
        }

        if (StorageSectionSubtitle != null)
        {
            StorageSectionSubtitle.Text = enabled
                ? "Cloud data stays local; cache, downloads, and sources remain available."
                : "Cache, offline downloads, local-only data, and app reset.";
        }

        if (LocalOnlyModeStatusText != null)
        {
            LocalOnlyModeStatusText.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            LocalOnlyModeStatusText.Text = App.IsSourceBuildLocalOnly
                ? "Forced for source builds"
                : "Cloud sync paused";
        }

        if (PrivacySummaryText != null)
        {
            PrivacySummaryText.Text = enabled
                ? "Local-only mode is active. Hidden does not send account or activity records to its cloud service. Bookmarks, reading and watch history, insights, and settings stay on this PC. Catalog, image, video, Cloudflare, Discord Rich Presence, and update requests still go to those providers, which may receive your IP address and request details. Data synced before this mode was enabled remains in your account. Open the details for more."
                : "Hidden is a reader for manga and anime that are hosted on third-party sites. Using the app means you accept these terms. A signed-in account syncs bookmarks, reading and watch progress, and settings. We store the account, library, and reading statistics needed for that sync, plus a signup IP address used only to limit abuse. Chapter images, downloads, and crash logs stay on this PC. We collect tracking data and reserve the right to sell it should we determine that a sale is necessary. Open the details for the full terms.";
        }

        if (PrivacyTrackingDetailsText != null)
        {
            PrivacyTrackingDetailsText.Text = enabled
                ? "Local-only mode prevents Hidden from sending activity records to its cloud service. Reading and watching progress, searches, source changes, downloads, and bookmark changes may still be stored locally for history and insights. Any data synced before this mode was enabled remains in your account; turning on Local-only mode does not delete it. Requests to third-party sources, Cloudflare, Discord Rich Presence (if enabled), and GitHub updates may still disclose your IP address and request details to those providers."
                : "When you are signed in and Local-only mode is off, Hidden syncs activity data about how you use the app. Reading and watching are recorded separately. A record can include the source, series, chapter or episode, whether you finished it or left it unfinished, and how far you got. For anime, it can also include playback speed, subtitle language, and the percent watched. The record can also include searches, source changes, downloads you start, and bookmarks you add or remove. These events are stored with your account. Local-only mode stops future activity uploads but does not delete records already synced.\n\nAccount activity data may be shared or transferred as part of a business transfer where permitted by law. Hidden does not build an advertising profile from what you read for the purpose of showing advertisements inside the app.";
        }

        if (PrivacyCloudStorageDetailsText != null)
        {
            PrivacyCloudStorageDetailsText.Text = enabled
                ? "This list describes information that may be synced when you sign in with Local-only mode off. Local-only mode pauses new account sync. It does not erase account, library, community, or activity data uploaded before the mode was enabled."
                : "When signed in with Local-only mode off, the cloud may store: profile and login identifiers; bookmarks, folders, reading and watch progress; activity events; settings you choose to sync; account insights; community posts and profile fields; and signup/login IP addresses used for abuse limits.";
        }

        if (PrivacyWhyWeKeepDetailsText != null)
        {
            PrivacyWhyWeKeepDetailsText.Text = enabled
                ? "Local records support reading history, progress, and insights on this device. Cloud sync, account features, community, and activity uploads are paused. Network requests required for sources, media, Cloudflare, Discord Rich Presence (if enabled), and updates still go to those providers."
                : "• Sync: your library, progress, and settings follow you to another device when you sign in\n• Continue reading or watching: the app can reopen the chapter, page, or episode you left\n• Profile and insights: streaks, peak hours, and top series are calculated from your history\n• Community: comments and profiles need an account so they can be shown and removed\n• Abuse limits: the signup IP check blocks mass account creation\n• Product records: account activity helps measure source and feature usage\n• Stability: failed source requests help show a Cloudflare block or a dead catalog instead of an empty page.";
        }

        if (!enabled)
        {
            if (SignOutButton != null)
            {
                SignOutButton.IsEnabled = true;
                SignOutButton.ToolTip = null;
            }
            if (DeleteAccountButton != null)
            {
                DeleteAccountButton.IsEnabled = true;
                DeleteAccountButton.ToolTip = "Permanently delete your account and synced cloud data (bookmarks, history, preferences).";
            }
            if (SignInButton != null)
            {
                SignInButton.IsEnabled = true;
                SignInButton.ToolTip = null;
            }
            return;
        }

        if (SettingsDbDot != null)
        {
            SettingsDbDot.Fill = GetThemeBrush("ThemeText7A7A7ABrush");
        }

        if (SettingsDbStatusText != null)
        {
            SettingsDbStatusText.Text = "Local-only data mode - Hidden cloud database connection disabled";
        }

        if (SettingsAccountInfoText != null)
        {
            var savedUser = SupabaseApiService.Instance.CurrentUsername;
            SettingsAccountInfoText.Text = string.IsNullOrWhiteSpace(savedUser)
                ? "Cloud account access and sync are paused."
                : $"Saved account session: {UiCopy.SanitizeDetail(savedUser)}. Cloud access and sync are paused.";
        }

        if (SignOutButton != null)
        {
            SignOutButton.Visibility = string.IsNullOrWhiteSpace(SupabaseApiService.Instance.CurrentUsername)
                ? Visibility.Collapsed
                : Visibility.Visible;
            SignOutButton.IsEnabled = true;
            SignOutButton.ToolTip = "Clear the saved account session from this PC. No cloud request is made.";
        }
        if (DeleteAccountButton != null) DeleteAccountButton.Visibility = Visibility.Collapsed;
        if (SignInButton != null) SignInButton.Visibility = Visibility.Collapsed;
        if (WarningDisclaimerPanel != null) WarningDisclaimerPanel.Visibility = Visibility.Collapsed;
        SetSettingsRoleBadges(signedIn: false);
    }

    private void UpdateSyncStatusLabels()
    {
        if (SettingsSyncStatusText is null)
        {
            return;
        }

        if (IsLocalOnlyModeEnabled)
        {
            if (SettingsSyncStatusCard is not null)
            {
                SettingsSyncStatusCard.Visibility = Visibility.Visible;
            }

            SettingsSyncStatusText.Text = "Cloud sync is paused by Local-only mode. Any pending reading progress stays on this PC.";
            if (SettingsSyncDot is not null)
            {
                SettingsSyncDot.Fill = GetThemeBrush("ThemeText7A7A7ABrush");
            }

            if (SettingsSyncRetryButton is not null)
            {
                SettingsSyncRetryButton.Content = "Sync paused";
                SettingsSyncRetryButton.IsEnabled = false;
                SettingsSyncRetryButton.ToolTip = "Turn off Local-only mode to sync with your account.";
                AutomationProperties.SetHelpText(SettingsSyncRetryButton, "Cloud sync is paused while Local-only mode is enabled.");
            }

            return;
        }

        if (_syncRetryInFlight)
        {
            return;
        }

        var pending = OfflineSyncQueue.Instance.PendingCount;
        var failed = OfflineSyncQueue.Instance.LastFailedCount;


        if (pending <= 0)
        {
            if (SettingsSyncStatusCard is not null)
            {
                SettingsSyncStatusCard.Visibility = Visibility.Collapsed;
            }

            if (SettingsSyncRetryButton is not null)
            {
                SettingsSyncRetryButton.Content = "Sync now";
                SettingsSyncRetryButton.IsEnabled = true;
                SettingsSyncRetryButton.ToolTip = null;
                AutomationProperties.SetHelpText(SettingsSyncRetryButton, string.Empty);
            }

            return;
        }

        if (SettingsSyncStatusCard is not null)
        {
            SettingsSyncStatusCard.Visibility = Visibility.Visible;
        }

        if (SettingsSyncRetryButton is not null)
        {
            SettingsSyncRetryButton.Content = "Sync now";
            SettingsSyncRetryButton.IsEnabled = true;
            SettingsSyncRetryButton.ToolTip = null;
            AutomationProperties.SetHelpText(SettingsSyncRetryButton, string.Empty);
        }

        if (failed > 0)
        {
            var lastErr = OfflineSyncQueue.Instance.LastError;
            SettingsSyncStatusText.Text = string.IsNullOrWhiteSpace(lastErr)
                ? $"{pending} chapter update(s) waiting. {failed} failed last try. Tap Sync now."
                : $"{pending} waiting, {failed} failed. {lastErr} Tap Sync now.";
            if (SettingsSyncDot is not null)
            {
                if (TryFindResource("ThemeStatusErrorBrush") is System.Windows.Media.Brush errorBrush)
                {
                    SettingsSyncDot.Fill = errorBrush;
                }
            }
        }
        else
        {
            SettingsSyncStatusText.Text = $"{pending} chapter update(s) waiting to upload. Tap Sync now.";
            if (SettingsSyncDot is not null)
            {
                if (TryFindResource("ThemeTextE8E8E8Brush") is System.Windows.Media.Brush neutralBrush)
                {
                    SettingsSyncDot.Fill = neutralBrush;
                }
            }
        }
    }

    private async void OnSyncRetryClick(object sender, RoutedEventArgs e)
    {
        if (IsLocalOnlyModeEnabled)
        {
            UpdateSyncStatusLabels();
            return;
        }

        if (_syncRetryInFlight)
        {
            return;
        }

        _syncRetryInFlight = true;
        var feedbackVersion = ++_syncStatusFeedbackVersion;

        try
        {
            if (SettingsSyncStatusCard is not null)
            {
                SettingsSyncStatusCard.Visibility = Visibility.Visible;
            }

            if (SettingsSyncRetryButton is not null)
            {
                SettingsSyncRetryButton.IsEnabled = false;
                SettingsSyncRetryButton.Content = "Syncing...";
            }

            if (SettingsSyncStatusText is not null)
            {
                SettingsSyncStatusText.Text = "Uploading chapter progress to the cloud...";
            }

            if (SettingsSyncDot is not null)
            {
                if (TryFindResource("ThemeTextE8E8E8Brush") is System.Windows.Media.Brush neutralBrush)
                {
                    SettingsSyncDot.Fill = neutralBrush;
                }
            }

            AppLogger.Info("sync.ui", "User started cloud reading-history sync from Settings.");

            var result = await OfflineSyncQueue.Instance.ProcessNowAsync().ConfigureAwait(true);

            if (feedbackVersion != _syncStatusFeedbackVersion || !IsLoaded)
            {
                return;
            }

            ApplySyncRunResultToUi(result);
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync.ui", "Settings sync now failed.", ex);
            if (feedbackVersion == _syncStatusFeedbackVersion && SettingsSyncStatusText is not null)
            {
                SettingsSyncStatusText.Text = $"Sync failed: {UiCopy.SanitizeDetail(ex.Message)}";
                if (SettingsSyncDot is not null)
                {
                    if (TryFindResource("ThemeStatusErrorBrush") is System.Windows.Media.Brush errorBrush)
                    {
                        SettingsSyncDot.Fill = errorBrush;
                    }
                }
            }
        }
        finally
        {
            _syncRetryInFlight = false;
            if (SettingsSyncRetryButton is not null && IsLoaded && !IsLocalOnlyModeEnabled)
            {
                SettingsSyncRetryButton.IsEnabled = true;
                SettingsSyncRetryButton.Content = "Sync now";
            }
            else if (IsLoaded)
            {
                UpdateSyncStatusLabels();
            }
        }
    }

    private void ApplySyncRunResultToUi(OfflineSyncQueue.SyncRunResult result)
    {
        if (SettingsSyncStatusCard is null || SettingsSyncStatusText is null)
        {
            return;
        }

        if (IsLocalOnlyModeEnabled)
        {
            UpdateSyncStatusLabels();
            return;
        }

        SettingsSyncStatusCard.Visibility = Visibility.Visible;

        if (result.Offline)
        {
            SettingsSyncStatusText.Text = "Sync failed: you are offline. Reconnect and try again.";
            SetSyncDotError();
            return;
        }

        if (result.NotSignedIn)
        {
            SettingsSyncStatusText.Text = "Sync failed: sign in to upload reading history.";
            SetSyncDotError();
            return;
        }

        if (result.FullySucceeded)
        {
            var n = result.SucceededApprox;
            SettingsSyncStatusText.Text = n > 0
                ? $"Synced {n} chapter update(s). Cloud is up to date."
                : "Nothing left to sync. Cloud is up to date.";
            SetSyncDotOk();
            ScheduleHideSyncStatusCardAfterSuccess();
            return;
        }

        if (result.FailedCount > 0 || result.PendingAfter > 0)
        {
            var parts = new List<string>();
            if (result.SucceededApprox > 0)
            {
                parts.Add($"uploaded {result.SucceededApprox}");
            }

            if (result.FailedCount > 0)
            {
                parts.Add($"{result.FailedCount} failed");
            }

            if (result.PendingAfter > 0)
            {
                parts.Add($"{result.PendingAfter} still waiting");
            }

            var detail = parts.Count > 0 ? string.Join(", ", parts) : "incomplete";
            var err = string.IsNullOrWhiteSpace(result.ErrorMessage) ? "" : $" {result.ErrorMessage}";
            SettingsSyncStatusText.Text = $"Sync incomplete ({detail}).{err} Tap Sync now to retry.";
            SetSyncDotError();
            return;
        }

        SettingsSyncStatusText.Text = "Sync finished.";
        SetSyncDotOk();
        ScheduleHideSyncStatusCardAfterSuccess();
    }

    private void SetSyncDotOk()
    {
        if (SettingsSyncDot is null)
        {
            return;
        }

        if (TryFindResource("ThemeStatusOkBrush") is System.Windows.Media.Brush okBrush)
        {
            SettingsSyncDot.Fill = okBrush;
        }
    }

    private void SetSyncDotError()
    {
        if (SettingsSyncDot is null)
        {
            return;
        }

        if (TryFindResource("ThemeStatusErrorBrush") is System.Windows.Media.Brush errorBrush)
        {
            SettingsSyncDot.Fill = errorBrush;
        }
    }

    private void ScheduleHideSyncStatusCardAfterSuccess()
    {
        var version = _syncStatusFeedbackVersion;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                await Task.Delay(3200).ConfigureAwait(true);
                if (version != _syncStatusFeedbackVersion || !IsLoaded)
                {
                    return;
                }

                if (OfflineSyncQueue.Instance.PendingCount <= 0 && !_syncRetryInFlight)
                {
                    if (SettingsSyncStatusCard is not null)
                    {
                        SettingsSyncStatusCard.Visibility = Visibility.Collapsed;
                    }
                }
                else
                {
                    UpdateSyncStatusLabels();
                }
            }
            catch
            {

            }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private async void OnClearOfflineClick(object sender, RoutedEventArgs e)
    {
        var confirmation = DarkMessageBox.Show(this, "Clear offline library",
            "Delete all downloaded chapters from this PC? This cannot be undone.",
            "Yes", "No");
        if (confirmation != "Yes")
        {
            return;
        }

        try
        {
            ClearOfflineButton.IsEnabled = false;
            await OfflineStorageService.Instance.DeleteAllOfflineAsync();
            UpdateLabels();
            RefreshOfflineStorageUsageAsync();
            DarkMessageBox.Show(this, "Offline library", "Offline library cleared.", "OK");
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show(this, "Offline library", $"Clear failed: {UiCopy.SanitizeDetail(ex.Message)}", "OK");
        }
        finally
        {
            ClearOfflineButton.IsEnabled = true;
        }
    }

    private async void OnRepairOfflineClick(object sender, RoutedEventArgs e)
    {
        try
        {
            RepairOfflineButton.IsEnabled = false;
            OfflineStorageUsageLabel.Text = "Scanning offline library…";
            var report = await OfflineStorageService.Instance.ScanIntegrityAsync();
            UpdateLabels();
            RefreshOfflineStorageUsageAsync();

            if (report.IncompleteCount == 0
                && report.OrphanFoldersRecovered == 0
                && report.BrokenAnimeEntryCount == 0)
            {
                DarkMessageBox.Show(this, "Repair offline", "Offline library looks healthy.", "OK");
                return;
            }

            var repairLines = new List<string>
            {
                $"Recovered index entries: {report.OrphanFoldersRecovered}",
                $"Incomplete chapters: {report.IncompleteCount}",
                $"Removed broken anime downloads: {report.BrokenAnimeEntryCount}",
            };
            var repairGuidance = report.IncompleteCount > 0
                ? "Incomplete chapters stay listed until you re-download them from the series page."
                : report.BrokenAnimeEntryCount > 0
                    ? "Broken anime entries were removed; re-download any episode you still want offline."
                    : "Index rebuilt from folders on disk.";
            var msg = string.Join("\n", repairLines) + "\n\n" + repairGuidance;
            DarkMessageBox.Show(this, "Repair offline", msg, "OK");
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show(this, "Repair offline", $"Repair failed: {UiCopy.SanitizeDetail(ex.Message)}", "OK");
            UpdateLabels();
            RefreshOfflineStorageUsageAsync();
        }
        finally
        {
            RepairOfflineButton.IsEnabled = true;
        }
    }

    private async Task ResetApplicationDataToFreshStateAsync()
    {
        var root = ProjectPaths.ResolveRepoRoot();
        ProjectPaths.EnsureDataLayout(root);

        try { SupabaseApiService.Instance.Logout(); }
        catch (Exception logoutEx)
        {
            AppLogger.Warn("settings.reset", $"Logout during app-data reset failed: {logoutEx.Message}");
        }
        await Task.Run(SupabaseApiService.Instance.WaitForCloudRestoreLocalWrites);


        OfflineDownloadQueue.Instance.ResetForSettingsWipe();
        OfflineSyncQueue.Instance.DiscardAll();
        await OfflineStorageService.Instance.DeleteAllOfflineAsync();

        var mangaBookmarksPath = ProjectPaths.BookmarksPath(root, mangaMode: true);
        var animeBookmarksPath = ProjectPaths.BookmarksPath(root, mangaMode: false);
        var lightNovelBookmarksPath = ProjectPaths.BookmarksPathForMode(root, Nf10.Core.Models.AppMediaMode.LightNovel);
        var readHistoryPath = ProjectPaths.ReadHistoryPath(root);
        AtomicFileWriter.WriteTextAtomic(mangaBookmarksPath, "[]", createBackup: false);
        AtomicFileWriter.WriteTextAtomic(animeBookmarksPath, "[]", createBackup: false);
        AtomicFileWriter.WriteTextAtomic(lightNovelBookmarksPath, "[]", createBackup: false);
        AtomicFileWriter.DeleteRecoveryArtifacts(mangaBookmarksPath);
        AtomicFileWriter.DeleteRecoveryArtifacts(animeBookmarksPath);
        AtomicFileWriter.DeleteRecoveryArtifacts(lightNovelBookmarksPath);
        MainWindow.NotifyReadHistoryCleared();
        lock (MainWindow.ReadHistoryFileGate)
        {
            AtomicFileWriter.WriteTextAtomic(readHistoryPath, "{}", createBackup: false);
            AtomicFileWriter.DeleteRecoveryArtifacts(readHistoryPath);
        }
        var configPath = ProjectPaths.ConfigPath(root);
        string newConfigJson = "{\"bookmark_collections\":[\"hidden\"]}";
        try
        {
            if (File.Exists(configPath))
            {
                if (BoundedFileReader.TryReadUtf8Text(configPath, 256 * 1024, out var existingJson))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(existingJson);
                    var rootEl = doc.RootElement;
                    string? url = null;
                    string? key = null;
                    if (rootEl.TryGetProperty("supabase_url", out var urlEl)) url = urlEl.GetString();
                    if (rootEl.TryGetProperty("supabase_anon_key", out var keyEl)) key = keyEl.GetString();

                    var dict = new System.Collections.Generic.Dictionary<string, object>();
                    dict["bookmark_collections"] = new[] { "hidden" };
                    if (url != null) dict["supabase_url"] = url;
                    if (key != null) dict["supabase_anon_key"] = key;
                    newConfigJson = System.Text.Json.JsonSerializer.Serialize(dict);
                }
            }
        }
        catch { }
        AtomicFileWriter.WriteTextAtomic(configPath, newConfigJson, createBackup: false);
        AtomicFileWriter.DeleteRecoveryArtifacts(configPath);


        try
        {
            OfflineDownloadQueue.Instance.ResetForSettingsWipe();
        }
        catch { }


        ApplicationCacheCoordinator.ClearAllCaches(includeUiCaches: true);
        SessionResumeService.Instance.Clear();
        SessionPersistenceService.Clear();


        ReadingProgressService.Instance.ClearAllAccounts();
        WatchingProgressService.Instance.ClearAllAccounts();
        ReadingAnalyticsService.Instance.ClearAllData();

        var localAppData = Path.Combine(AppDataPaths.LocalApplicationData, "NF10");
        var cloudflareStatePath = Path.Combine(localAppData, "cloudflare_state.json");
        DeleteFileIfExists(cloudflareStatePath);
        AtomicFileWriter.DeleteRecoveryArtifacts(cloudflareStatePath);
        DeleteDirectoryIfExists(Path.Combine(localAppData, "home_cache"));


        DeleteFilesByPattern(localAppData, "cf_cookies_*.json*");


        StartupRegistrationService.TrySetEnabled(false, out _);
        var prefs = UserPreferencesService.Instance;
        prefs.StartWithWindows = false;
        prefs.MinimizeToTray = false;
        prefs.EnableSessionResume = false;
        prefs.EnableReadingInsights = true;
        prefs.SuppressReadingStreakPopup = true;
        prefs.EnableDiscordRichPresence = true;
        prefs.EnableAdultSources = true;
        prefs.EnableArtworkBackdrop = false;
        prefs.EnableAnimatedHeroBackdrop = false;
        prefs.EnableReaderAmbientMode = false;
        prefs.EnableDynamicAmbientMotion = false;
        prefs.EnableReaderFocusMode = false;
        prefs.AmbientIntensity = 0.55;
        prefs.AmbientSaturation = 1.0;
        prefs.AmbientBrightness = 1.0;
        prefs.AmbientBlurStrength = 95.0;
        prefs.AmbientAnimationSpeed = 1.0;
        prefs.AmbientReactsToScroll = false;
        prefs.EnableSmoothScrolling = true;
        prefs.EnableReaderPageVirtualization = true;
        prefs.EnableAnimeIntroAutoSkip = true;
        prefs.EnableNewChapterNotifications = true;
        prefs.ReaderSideColor = ThemeService.DefaultReaderSideHex;
        prefs.ReduceMotion = false;
        prefs.ShowSourceHealthPanel = false;
        prefs.EnableExtendedSplashWarmup = false;
        prefs.EnableFastStartup = true;
        prefs.SuppressGitHubUpdateNotifications = false;
        prefs.SuppressCustomThemeDonatePrompt = false;
        prefs.EnableHardwareAcceleration = true;
        prefs.PreferOfflineBrowse = false;
        prefs.EnableLocalOnlyMode = false;
        prefs.ReaderScrollMultiplier = 3.5;
        prefs.ReaderZoom = 0.75;
        prefs.AutoHideReaderCursor = true;
        prefs.ReaderCursorRevealDistance = UserPreferencesService.DefaultReaderCursorRevealDistance;
        prefs.LightNovelFontSize = UserPreferencesService.DefaultLightNovelFontSize;
        prefs.LightNovelLineWidth = UserPreferencesService.DefaultLightNovelLineWidth;
        prefs.LightNovelNarratorVoice = UserPreferencesService.DefaultLightNovelNarratorVoice;
        prefs.LightNovelNarratorSpeed = UserPreferencesService.DefaultLightNovelNarratorSpeed;
        prefs.LightNovelNarratorParagraphPauseSeconds = UserPreferencesService.DefaultLightNovelNarratorParagraphPauseSeconds;
        prefs.LightNovelNarratorVolume = UserPreferencesService.DefaultLightNovelNarratorVolume;
        prefs.LightNovelNarratorPrefetchParagraphs = true;
        prefs.LightNovelUseNarrator = false;
        ImageCacheService.Instance.MaxCacheBytes = 500L * 1024 * 1024;

        _ = GraphicsAccelerationService.ApplyProcessRenderMode(prefs.EnableHardwareAcceleration);


        WithSuppressedPreferenceEvents(() =>
        {
            StartWithWindowsCheckBox.IsChecked = false;
            MinimizeToTrayCheckBox.IsChecked = false;
            SessionResumeCheckBox.IsChecked = false;
            if (EnableLocalOnlyModeCheckBox != null) EnableLocalOnlyModeCheckBox.IsChecked = false;
            ReadingInsightsCheckBox.IsChecked = true;
            if (ShowReadingStreakPopupCheckBox != null)
                ShowReadingStreakPopupCheckBox.IsChecked = false;
            EnableDiscordRichPresenceCheckBox.IsChecked = true;
            ShowSourceHealthCheckBox.IsChecked = false;
            EnableHardwareAccelerationCheckBox.IsChecked = true;
            EnableAutomaticUpdatesCheckBox.IsChecked = true;
            EnableFastStartupCheckBox.IsChecked = true;
            EnableExtendedSplashWarmupCheckBox.IsChecked = false;
            EnableAdultSourcesCheckBox.IsChecked = true;
            EnableArtworkBackdropCheckBox.IsChecked = false;
            if (EnableAnimatedHeroBackdropCheckBox != null) EnableAnimatedHeroBackdropCheckBox.IsChecked = false;
            CollapseColorWheelPicker();
            if (EnableReaderFocusModeCheckBox != null) EnableReaderFocusModeCheckBox.IsChecked = false;
            if (AutoHideReaderCursorCheckBox != null) AutoHideReaderCursorCheckBox.IsChecked = true;
            if (AutoHideCursorDistanceSlider != null)
                AutoHideCursorDistanceSlider.Value = prefs.ReaderCursorRevealDistance;
            UpdateAutoHideCursorDistanceVisibility(true);
            if (LightNovelFontSizeSlider != null)
                LightNovelFontSizeSlider.Value = prefs.LightNovelFontSize;
            if (LightNovelLineWidthSlider != null)
                LightNovelLineWidthSlider.Value = prefs.LightNovelLineWidth;
            if (LightNovelNarratorSpeedSlider != null)
                LightNovelNarratorSpeedSlider.Value = prefs.LightNovelNarratorSpeed;
            if (LightNovelNarratorPauseSlider != null)
                LightNovelNarratorPauseSlider.Value = prefs.LightNovelNarratorParagraphPauseSeconds;
            if (LightNovelNarratorVolumeSlider != null)
                LightNovelNarratorVolumeSlider.Value = prefs.LightNovelNarratorVolume;
            if (LightNovelNarratorPrefetchCheckBox != null)
                LightNovelNarratorPrefetchCheckBox.IsChecked = true;
            RefreshLightNovelNarratorUi();
            EnableReaderAmbientModeCheckBox.IsChecked = false;
            if (AmbientModeAdvancedCheckBox != null) AmbientModeAdvancedCheckBox.IsChecked = false;
            ReduceMotionCheckBox.IsChecked = false;
            EnableSmoothScrollingCheckBox.IsChecked = true;
            if (EnableReaderPageVirtualizationCheckBox != null)
                EnableReaderPageVirtualizationCheckBox.IsChecked = true;
            if (EnableAnimeIntroAutoSkipCheckBox != null)
                EnableAnimeIntroAutoSkipCheckBox.IsChecked = true;
            if (PreferredAnimeAudioComboBox != null)
                PreferredAnimeAudioComboBox.SelectedIndex = 0;
            if (EnableNewChapterNotificationsCheckBox != null)
                EnableNewChapterNotificationsCheckBox.IsChecked = true;
            if (ReaderSideColorTextBox != null)
            {
                ReaderSideColorTextBox.Text = prefs.ReaderSideColor;
            }

            ApplyColorPreview(prefs.ReaderSideColor);
            ReaderScrollSpeedSlider.Value = prefs.ReaderScrollMultiplier;
            CacheSizeSlider.Value = Math.Max(CacheSizeSlider.Minimum, Math.Min(CacheSizeSlider.Maximum, ImageCacheService.Instance.MaxCacheBytes / (1024.0 * 1024.0)));
            AmbientIntensitySlider.Value = prefs.AmbientIntensity;
            AmbientSaturationSlider.Value = prefs.AmbientSaturation;
            AmbientBrightnessSlider.Value = prefs.AmbientBrightness;
            if (EnableDynamicAmbientMotionCheckBox != null) EnableDynamicAmbientMotionCheckBox.IsChecked = prefs.EnableDynamicAmbientMotion;
            if (AmbientUseLookaheadMixingCheckBox != null) AmbientUseLookaheadMixingCheckBox.IsChecked = prefs.AmbientUseLookaheadMixing;
            if (AmbientReactsToScrollCheckBox != null) AmbientReactsToScrollCheckBox.IsChecked = prefs.AmbientReactsToScroll;
            if (AmbientTransitionMixAmountSlider != null) AmbientTransitionMixAmountSlider.Value = prefs.AmbientTransitionMixAmount;
            UpdateAmbientSliderValueTexts();
        });

        UpdateLabels();
        RefreshOfflineStorageUsageAsync();
        UpdateHardwareAccelerationStatus();
        UpdateAutomaticUpdatesStatus();
        UpdateOptionalFeatureHints();
        UpdateLocalOnlyModeUi(prefs.EnableLocalOnlyMode);
        _lastAppliedLocalOnlyMode = prefs.EnableLocalOnlyMode;
        UpdateSyncStatusLabels();

        if (prefs.EnableDiscordRichPresence)
        {
            DiscordRichPresenceService.Instance.Initialize();
            DiscordRichPresenceService.Instance.PublishIdlePresence();
        }
        else
        {
            DiscordRichPresenceService.Instance.Dispose();
        }

        _ = UpdateDatabaseSectionStatus();
    }

    private static void DeleteFileIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("settings.reset", $"Failed to delete file '{path}'.", ex);
        }
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("settings.reset", $"Failed to delete directory '{path}'.", ex);
        }
    }

    private static void DeleteFilesByPattern(string directoryPath, string pattern)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(directoryPath, pattern))
            {
                DeleteFileIfExists(file);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("settings.reset", $"Failed to enumerate files in '{directoryPath}' matching '{pattern}'.", ex);
        }
    }

    private void InitializeSettingsSections()
    {

        ReorderSettingsSections();

        InitializeSectionState(ReaderSectionToggle, ReaderSectionContent, ReaderSectionChevron);
        InitializeSectionState(ThemeSectionToggle, ThemeSectionContent, ThemeSectionChevron);
        InitializeSectionState(UsageSectionToggle, UsageSectionContent, UsageSectionChevron);
        InitializeSectionState(StartupSectionToggle, StartupSectionContent, StartupSectionChevron);
        InitializeSectionState(CacheSectionToggle, CacheSectionContent, CacheSectionChevron);
        InitializeSectionState(DatabaseSectionToggle, DatabaseSectionContent, DatabaseSectionChevron);
        InitializeSectionState(PrivacySectionToggle, PrivacySectionContent, PrivacySectionChevron);
        PopulateThemePresets();
        var mode = UserPreferencesService.Instance.AppMediaMode;
        SelectSettingsTab(mode switch
        {
            Nf10.Core.Models.AppMediaMode.Anime => "player",
            Nf10.Core.Models.AppMediaMode.LightNovel => "novels",
            _ => "manga",
        });
    }


    private void ReorderSettingsSections()
    {
        if (SettingsSectionsHost is null)
        {
            return;
        }

        var desired = new List<FrameworkElement>(GetSettingsSectionCards());


        foreach (var card in desired)
        {
            if (card is null)
            {
                continue;
            }

            if (SettingsSectionsHost.Children.Contains(card))
            {
                SettingsSectionsHost.Children.Remove(card);
            }
        }

        foreach (var card in desired)
        {
            if (card is not null)
            {
                SettingsSectionsHost.Children.Add(card);
            }
        }
    }

    private void InitializeSectionState(ToggleButton? toggle, FrameworkElement? content, UIElement? chevron)
    {
        if (toggle == null || content == null || chevron == null)
        {
            return;
        }

        var measured = MeasureSectionHeight(content);
        _settingsSectionExpandedHeights[content] = measured;
        toggle.IsHitTestVisible = false;
        if (chevron is UIElement chevronElement)
        {
            chevronElement.Visibility = Visibility.Collapsed;
        }

        content.Visibility = Visibility.Visible;
        content.Height = double.NaN;
        content.Opacity = 1;
    }

    private double MeasureSectionHeight(FrameworkElement content)
    {
        var previousVisibility = content.Visibility;
        var previousHeight = content.Height;
        content.Visibility = Visibility.Visible;
        content.Height = double.NaN;

        var availableWidth = Math.Max(300, ActualWidth - 96);
        content.Measure(new Size(availableWidth, double.PositiveInfinity));
        var desired = content.DesiredSize.Height;
        if (desired <= 0)
        {
            desired = content.ActualHeight;
        }

        content.Visibility = previousVisibility;
        content.Height = previousHeight;

        return Math.Max(1, desired);
    }

    private bool TryResolveSectionControls(ToggleButton toggle, out FrameworkElement content, out UIElement chevron)
    {
        switch (toggle.Name)
        {
            case nameof(CacheSectionToggle):
                content = CacheSectionContent;
                chevron = CacheSectionChevron;
                return true;
            case nameof(ReaderSectionToggle):
                content = ReaderSectionContent;
                chevron = ReaderSectionChevron;
                return true;
            case nameof(StartupSectionToggle):
                content = StartupSectionContent;
                chevron = StartupSectionChevron;
                return true;
            case nameof(UsageSectionToggle):
                content = UsageSectionContent;
                chevron = UsageSectionChevron;
                return true;
            case nameof(DatabaseSectionToggle):
                content = DatabaseSectionContent;
                chevron = DatabaseSectionChevron;
                return true;
            case nameof(ThemeSectionToggle):
                content = ThemeSectionContent;
                chevron = ThemeSectionChevron;
                return true;
            case nameof(PrivacySectionToggle):
                content = PrivacySectionContent;
                chevron = PrivacySectionChevron;
                return true;
            default:
                content = CacheSectionContent;
                chevron = CacheSectionChevron;
                return false;
        }
    }

    private static bool PrefersReducedMotion =>
        UserPreferencesService.Instance.ReduceMotion || !SystemParameters.ClientAreaAnimation;

    private void AnimateSettingsSection(FrameworkElement content, bool expanded)
    {
        if (PrefersReducedMotion)
        {
            SetSettingsSectionInstant(content, expanded);
            return;
        }

        var animationToken = NextSettingsSectionAnimationToken(content);
        var easeCubic = FindResource("EaseOutCubic") as CubicEase ?? new CubicEase { EasingMode = EasingMode.EaseOut };
        var easeQuad = FindResource("EaseOutQuad") as QuadraticEase ?? new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var translate = EnsureSectionTranslateTransform(content);


        var currentHeight = GetSectionPresentationHeight(content);
        var currentOpacity = GetSectionPresentationOpacity(content);
        var currentTranslate = GetSectionPresentationTranslateY(translate);

        content.BeginAnimation(FrameworkElement.HeightProperty, null);
        content.BeginAnimation(OpacityProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        content.ClipToBounds = true;

        if (expanded)
        {
            var measured = MeasureSectionHeight(content);
            _settingsSectionExpandedHeights[content] = measured;

            content.Visibility = Visibility.Visible;
            content.IsHitTestVisible = true;
            content.Height = currentHeight;
            content.Opacity = currentOpacity;
            translate.Y = currentTranslate;

            var expandHeight = new DoubleAnimation(currentHeight, measured, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = easeCubic,
                FillBehavior = FillBehavior.Stop,
            };
            var fadeIn = new DoubleAnimation(currentOpacity, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = easeQuad,
                FillBehavior = FillBehavior.Stop,
            };
            var slideIn = new DoubleAnimation(currentTranslate, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = easeCubic,
                FillBehavior = FillBehavior.Stop,
            };
            expandHeight.Completed += (_, _) =>
            {
                if (!IsSettingsSectionAnimationCurrent(content, animationToken))
                {
                    return;
                }

                content.Height = double.NaN;
                content.Opacity = 1;
                translate.Y = 0;
            };

            content.BeginAnimation(FrameworkElement.HeightProperty, expandHeight, HandoffBehavior.SnapshotAndReplace);
            content.BeginAnimation(OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);
            translate.BeginAnimation(TranslateTransform.YProperty, slideIn, HandoffBehavior.SnapshotAndReplace);
            return;
        }

        var startHeight = currentHeight;
        if (startHeight <= 1 && _settingsSectionExpandedHeights.TryGetValue(content, out var remembered))
        {
            startHeight = remembered;
        }

        if (startHeight <= 1)
        {
            startHeight = MeasureSectionHeight(content);
        }

        _settingsSectionExpandedHeights[content] = Math.Max(1, startHeight);

        content.Visibility = Visibility.Visible;
        content.IsHitTestVisible = false;
        content.Height = startHeight;
        content.Opacity = currentOpacity;
        translate.Y = currentTranslate;

        var collapseHeight = new DoubleAnimation(startHeight, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = easeQuad,
            FillBehavior = FillBehavior.Stop,
        };
        collapseHeight.Completed += (_, _) =>
        {
            if (!IsSettingsSectionAnimationCurrent(content, animationToken))
            {
                return;
            }

            content.Visibility = Visibility.Collapsed;
            content.Height = 0;
            content.Opacity = 0;
            translate.Y = -2;
        };

        var fadeOut = new DoubleAnimation(currentOpacity, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = easeQuad,
            FillBehavior = FillBehavior.Stop,
        };
        var slideOut = new DoubleAnimation(currentTranslate, -2, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = easeQuad,
            FillBehavior = FillBehavior.Stop,
        };

        content.BeginAnimation(FrameworkElement.HeightProperty, collapseHeight, HandoffBehavior.SnapshotAndReplace);
        content.BeginAnimation(OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
        translate.BeginAnimation(TranslateTransform.YProperty, slideOut, HandoffBehavior.SnapshotAndReplace);
    }

    private static TranslateTransform EnsureSectionTranslateTransform(FrameworkElement content)
    {
        if (content.RenderTransform is TranslateTransform existingTranslate)
        {
            return existingTranslate;
        }

        var translate = new TranslateTransform();
        content.RenderTransform = translate;
        content.RenderTransformOrigin = new Point(0.5, 0);
        return translate;
    }

    private static double GetSectionPresentationHeight(FrameworkElement content)
    {
        var height = content.ActualHeight;
        if (!double.IsFinite(height) || height < 0)
        {
            height = double.IsFinite(content.Height) ? content.Height : 0;
        }

        return Math.Max(0, height);
    }

    private static double GetSectionPresentationOpacity(FrameworkElement content)
    {
        var opacity = content.Opacity;
        return double.IsFinite(opacity) ? Math.Clamp(opacity, 0, 1) : 0;
    }

    private static double GetSectionPresentationTranslateY(TranslateTransform translate)
    {
        return double.IsFinite(translate.Y) ? translate.Y : 0;
    }

    private int NextSettingsSectionAnimationToken(FrameworkElement content)
    {
        var next = 1;
        if (_settingsSectionAnimationTokens.TryGetValue(content, out var current))
        {
            next = current + 1;
        }

        _settingsSectionAnimationTokens[content] = next;
        return next;
    }

    private bool IsSettingsSectionAnimationCurrent(FrameworkElement content, int token)
    {
        return _settingsSectionAnimationTokens.TryGetValue(content, out var current) && current == token;
    }

    private static void SetSectionChevronAngle(UIElement chevron, double angle)
    {
        if (chevron.RenderTransform is not RotateTransform rotate)
        {
            rotate = new RotateTransform(angle);
            chevron.RenderTransform = rotate;
        }

        rotate.Angle = angle;
    }

    private static void AnimateSectionChevron(UIElement chevron, double targetAngle, bool reduceMotion)
    {
        if (reduceMotion)
        {
            SetSectionChevronAngle(chevron, targetAngle);
            return;
        }

        if (chevron.RenderTransform is not RotateTransform rotate)
        {
            rotate = new RotateTransform(targetAngle);
            chevron.RenderTransform = rotate;
        }

        var spin = new DoubleAnimation(rotate.Angle, targetAngle, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        rotate.BeginAnimation(RotateTransform.AngleProperty, spin);
    }

    private void SetSettingsSectionInstant(FrameworkElement content, bool expanded)
    {
        content.BeginAnimation(FrameworkElement.HeightProperty, null);
        content.BeginAnimation(OpacityProperty, null);
        var translate = EnsureSectionTranslateTransform(content);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        content.ClipToBounds = true;

        if (expanded)
        {
            content.Visibility = Visibility.Visible;
            content.IsHitTestVisible = true;
            content.Height = double.NaN;
            content.Opacity = 1;
            translate.Y = 0;
            _settingsSectionExpandedHeights[content] = MeasureSectionHeight(content);
            return;
        }

        content.IsHitTestVisible = false;
        content.Visibility = Visibility.Collapsed;
        content.Height = 0;
        content.Opacity = 0;
        translate.Y = -2;
    }

    private void SetSettingsSectionCardsVisibleWithoutAnimation()
    {
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;

        foreach (var card in GetSettingsSectionCards())
        {
            card.BeginAnimation(OpacityProperty, null);
            if (card.RenderTransform is TranslateTransform translate)
            {
                translate.BeginAnimation(TranslateTransform.YProperty, null);
            }

            card.RenderTransform = null;
        }

        ApplySettingsTabVisibility(animate: false);
    }

    private void SetSettingsSectionsWithoutAnimation()
    {
        (ToggleButton? Toggle, FrameworkElement? Content, UIElement? Chevron)[] sections =
        [
            (ReaderSectionToggle, ReaderSectionContent, ReaderSectionChevron),
            (ThemeSectionToggle, ThemeSectionContent, ThemeSectionChevron),
            (UsageSectionToggle, UsageSectionContent, UsageSectionChevron),
            (StartupSectionToggle, StartupSectionContent, StartupSectionChevron),
            (CacheSectionToggle, CacheSectionContent, CacheSectionChevron),
            (DatabaseSectionToggle, DatabaseSectionContent, DatabaseSectionChevron),
            (PrivacySectionToggle, PrivacySectionContent, PrivacySectionChevron),
        ];

        foreach (var (toggle, content, chevron) in sections)
        {
            if (content is null)
            {
                continue;
            }

            SetSettingsSectionInstant(content, true);
            if (chevron is UIElement chevronElement)
            {
                chevronElement.Visibility = Visibility.Collapsed;
            }

            if (toggle is not null)
            {
                toggle.IsHitTestVisible = false;
            }
        }
    }

    private IEnumerable<FrameworkElement> GetSettingsSectionCards()
    {

        FrameworkElement?[] cards =
        [
            ReaderSectionCard,
            ThemeSectionCard,
            UsageSectionCard,
            StartupSectionCard,
            CacheSectionCard,
            DatabaseSectionCard,
            PrivacySectionCard,
        ];

        foreach (var card in cards)
        {
            if (card != null)
            {
                yield return card;
            }
        }
    }

    private void AnimateSettingsSectionCardsEntrance()
    {
        ApplySettingsTabVisibility(animate: true);
    }

    private string _activeSettingsTab = "manga";

    private void OnSettingsTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tab })
        {
            SelectSettingsTab(tab);
        }
    }

    private void SelectSettingsTab(string tab)
    {
        _activeSettingsTab = tab;
        ApplySettingsTabVisibility(animate: false);
        UpdateSettingsTabChrome();
        ApplyReaderPanelVisibility();
        try
        {
            SettingsSectionsScroll?.ScrollToVerticalOffset(0);
        }
        catch
        {
        }
    }

    private void ApplySettingsTabVisibility(bool animate)
    {
        ShowSettingsCard(StartupSectionCard, _activeSettingsTab == "general", animate);
        ShowSettingsCard(ThemeSectionCard, _activeSettingsTab == "appearance", animate);
        ShowSettingsCard(ReaderSectionCard, _activeSettingsTab is "manga" or "novels" or "player", animate);
        ShowSettingsCard(UsageSectionCard, _activeSettingsTab == "library", animate);
        ShowSettingsCard(CacheSectionCard, _activeSettingsTab == "storage", animate);
        ShowSettingsCard(DatabaseSectionCard, _activeSettingsTab == "account", animate);
        ShowSettingsCard(PrivacySectionCard, _activeSettingsTab == "privacy", animate);
    }

    private void ShowSettingsCard(FrameworkElement? card, bool show, bool animate)
    {
        if (card == null)
        {
            return;
        }

        card.BeginAnimation(OpacityProperty, null);
        if (!show)
        {
            card.Visibility = Visibility.Collapsed;
            card.Opacity = 0;
            return;
        }

        card.Visibility = Visibility.Visible;
        if (!animate || PrefersReducedMotion)
        {
            card.Opacity = 1;
            return;
        }

        card.Opacity = 0;
        var easeQuad = FindResource("EaseOutQuad") as QuadraticEase ?? new QuadraticEase { EasingMode = EasingMode.EaseOut };
        card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = easeQuad,
        });
    }

    private void UpdateSettingsTabChrome()
    {
        if (SettingsTabList == null)
        {
            return;
        }

        foreach (var child in SettingsTabList.Children)
        {
            if (child is not Button button || button.Tag is not string tag)
            {
                continue;
            }

            var selected = string.Equals(tag, _activeSettingsTab, StringComparison.OrdinalIgnoreCase);
            button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            button.SetResourceReference(Control.ForegroundProperty, selected ? "ThemeAccentBrush" : "ThemeTextCFCFCFBrush");
            button.SetResourceReference(Control.BackgroundProperty, selected ? "ThemeSurface202020Brush" : "ThemeSurface0D0D0DBrush");
        }
    }

    private void ApplyReaderPanelVisibility()
    {
        var manga = _activeSettingsTab == "manga";
        var novels = _activeSettingsTab == "novels";
        var player = _activeSettingsTab == "player";

        if (MangaReaderSettingsPanel != null)
        {
            MangaReaderSettingsPanel.Visibility = manga ? Visibility.Visible : Visibility.Collapsed;
        }

        if (LightNovelReaderSettingsPanel != null)
        {
            LightNovelReaderSettingsPanel.Visibility = novels ? Visibility.Visible : Visibility.Collapsed;
            if (novels)
            {
                RefreshLightNovelNarratorUi();
            }
        }

        if (AnimePlaybackSettingsPanel != null)
        {
            AnimePlaybackSettingsPanel.Visibility = player ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ReaderSectionTitle != null)
        {
            ReaderSectionTitle.Text = player ? "Player" : novels ? "Light novels" : "Manga";
        }

        if (ReaderSectionSubtitle != null)
        {
            ReaderSectionSubtitle.Text = player
                ? "Intro skipping and the audio track the player prefers."
                : novels
                    ? "Font size, line width, and narration."
                    : "Scrolling, reader appearance, ambient effects, and overlays.";
        }

        if (ReaderSectionToggle != null)
        {
            AutomationProperties.SetName(ReaderSectionToggle, player
                ? "Anime player section"
                : novels ? "Light novel section" : "Manga reader section");
        }

        if (ReaderSectionContent != null)
        {
            _settingsSectionExpandedHeights[ReaderSectionContent] = MeasureSectionHeight(ReaderSectionContent);
        }
    }

    private async Task UpdateDatabaseSectionStatus()
    {
        var statusGeneration = System.Threading.Interlocked.Increment(ref _databaseStatusGeneration);
        if (_isClosed || _isClosing || !IsLoaded
            || SettingsDbDot == null
            || SettingsDbStatusText == null
            || SettingsAccountInfoText == null
            || SignOutButton == null
            || SignInButton == null
            || WarningDisclaimerPanel == null)
        {
            return;
        }


        if (IsLocalOnlyModeEnabled)
        {
            UpdateLocalOnlyModeUi(enabled: true);
            UpdateSyncStatusLabels();
            return;
        }

        UpdateLocalOnlyModeUi(enabled: false);
        var db = SupabaseApiService.Instance;
        if (!db.IsConfigured)
        {
            SettingsDbDot.Fill = GetThemeBrush("ThemeText7A7A7ABrush");
            SettingsDbStatusText.Text = "Not configured - add supabase_url to data/config.json";
            SettingsAccountInfoText.Text = "Database features disabled";
            SignOutButton.Visibility = Visibility.Collapsed;
            if (DeleteAccountButton != null) DeleteAccountButton.Visibility = Visibility.Collapsed;
            SignInButton.Visibility = Visibility.Collapsed;
            return;
        }

        var latencyMs = 0d;
        var reachable = false;
        string? pingError = null;
        try
        {
            var sw = Stopwatch.StartNew();
            reachable = await db.CheckReachableAsync();
            sw.Stop();
            latencyMs = sw.Elapsed.TotalMilliseconds;
        }
        catch (Exception ex)
        {
            pingError = UiCopy.SanitizeDetail(ex.Message);
        }

        if (!reachable && string.IsNullOrWhiteSpace(pingError))
        {
            pingError = "API unreachable";
        }

        if (!IsCurrentDatabaseStatusGeneration(statusGeneration))
        {
            return;
        }

        if (reachable)
        {
            if (db.IsLoggedIn || SupabaseApiService.Instance.HasRefreshableSession())
            {
                SettingsDbDot.Fill = GetThemeBrush("ThemeTextF2F2F2Brush");
                SettingsDbStatusText.Text = $"Connected - {latencyMs:0}ms";
            }
            else
            {


                SettingsDbDot.Fill = GetThemeBrush("ThemeTextC7C7C7Brush");
                SettingsDbStatusText.Text = $"Reachable - {latencyMs:0}ms (not signed in)";
            }
        }
        else
        {
            SettingsDbDot.Fill = GetThemeBrush("ThemeText7A7A7ABrush");
            SettingsDbStatusText.Text = $"Offline: {pingError ?? "unknown"}";
        }

        if (db.IsLoggedIn || SupabaseApiService.Instance.HasRefreshableSession())
        {
            var displayName = UiCopy.SanitizeDetail(db.CurrentDisplayName);
            var username = UiCopy.SanitizeDetail(db.CurrentUsername);
            SettingsAccountInfoText.Text = string.IsNullOrWhiteSpace(displayName)
                ? $"Signed in as: {username}"
                : $"Signed in as: {displayName} ({username})";
            SignOutButton.Visibility = Visibility.Visible;
            if (DeleteAccountButton != null) DeleteAccountButton.Visibility = Visibility.Visible;
            SignInButton.Visibility = Visibility.Collapsed;


            if (WarningDisclaimerPanel != null && WarningDisclaimerText != null && WarningDetailsText != null)
            {
                if (db.WarningCount > 0)
                {
                    WarningDisclaimerPanel.Visibility = Visibility.Visible;

                    var count = db.WarningCount;
                    WarningDisclaimerText.Text = count >= 3
                        ? "Commenting is disabled due to multiple active warnings."
                        : $"You have {count} active administrator warning(s) for comments.";

                    var details = new System.Text.StringBuilder();
                    var warnings = db.ActiveWarnings;
                    if (warnings.Count > 0)
                    {
                        details.Append("Warnings expire 7 days after issuance. ");
                        foreach (var w in warnings.Take(2))
                        {
                            var remaining = w.ExpiresAt - DateTime.UtcNow;
                            var days = Math.Max(0, (int)remaining.TotalDays);
                            details.Append($"• Expires in ~{days}d");
                            if (!string.IsNullOrWhiteSpace(w.Reason))
                                details.Append($" ({w.Reason})");
                            details.Append("  ");
                        }
                        if (warnings.Count > 2) details.Append("...");
                    }
                    else
                    {
                        details.Append("Each warning expires after 7 days.");
                    }
                    WarningDetailsText.Text = details.ToString();
                }
                else
                {
                    WarningDisclaimerPanel.Visibility = Visibility.Collapsed;
                }
            }

            SetSettingsRoleBadges(
                signedIn: true,
                isAdmin: db.CurrentUserIsAdmin,
                isVip: db.CurrentUserIsVip,
                isSupporter: db.CurrentUserIsSupporter,
                isVerified: db.CurrentUserIsVerified,
                isBeta: db.CurrentUserIsBetaTester);
        }
        else
        {
            SettingsAccountInfoText.Text = "Not signed in - cloud sync disabled";
            SignOutButton.Visibility = Visibility.Collapsed;
            if (DeleteAccountButton != null) DeleteAccountButton.Visibility = Visibility.Collapsed;
            SignInButton.Visibility = Visibility.Visible;
            SetSettingsRoleBadges(signedIn: false);
            if (WarningDisclaimerPanel != null) WarningDisclaimerPanel.Visibility = Visibility.Collapsed;
        }

    }

    private bool IsCurrentDatabaseStatusGeneration(int statusGeneration) =>
        !_isClosed
        && !_isClosing
        && IsLoaded
        && statusGeneration == System.Threading.Volatile.Read(ref _databaseStatusGeneration);


    private void SetSettingsRoleBadges(
        bool signedIn,
        bool isAdmin = false,
        bool isVip = false,
        bool isSupporter = false,
        bool isVerified = false,
        bool isBeta = false)
    {
        if (SettingsRoleBadgesPanel is null)
        {
            return;
        }

        SettingsRoleBadgesPanel.Children.Clear();

        if (!signedIn)
        {
            SettingsRoleBadgesPanel.Visibility = Visibility.Collapsed;
            return;
        }

        void Add(string label, string bgKey, string fgKey)
        {
            var badge = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 6, 4),
                VerticalAlignment = VerticalAlignment.Center,
            };
            badge.SetResourceReference(Border.BackgroundProperty, bgKey);
            var tb = new TextBlock
            {
                Text = label,
                FontSize = 10,
                FontWeight = FontWeights.ExtraBold,
            };
            tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
            badge.Child = tb;
            SettingsRoleBadgesPanel.Children.Add(badge);
        }

        if (isAdmin)
            Add("ADMIN", "ThemeRoleAdminBrush", "ThemeRoleOnAccentBrush");
        if (isVip)
            Add("VIP", "ThemeRoleVipBrush", "ThemeRoleOnAccentBrush");
        if (isSupporter)
            Add("SUPPORTER", "ThemeRoleSupporterBrush", "ThemeRoleOnGoldBrush");
        if (isVerified)
            Add("VERIFIED", "ThemeRoleVerifiedBrush", "ThemeRoleOnAccentBrush");
        if (isBeta)
            Add("BETA", "ThemeRoleBetaBrush", "ThemeRoleOnAccentBrush");


        if (!isAdmin && !isVip && !isSupporter && !isVerified && !isBeta)
            Add("MEMBER", "ThemeRoleMemberBrush", "ThemeRoleOnAccentBrush");

        SettingsRoleBadgesPanel.Visibility = SettingsRoleBadgesPanel.Children.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void OnDeleteAccountClick(object sender, RoutedEventArgs e)
    {
        if (IsLocalOnlyModeEnabled)
        {
            UpdateLocalOnlyModeUi(enabled: true);
            return;
        }

        if (!SupabaseApiService.Instance.HasRefreshableSession())
        {
            DarkMessageBox.Show(this, "Delete Account", "You need to be signed in to delete an account.", "OK");
            return;
        }

        var confirm = DarkMessageBox.Show(
            this,
            "Delete Account",
            "This permanently deletes your Hidden account and cloud data (bookmarks, reading history, preferences, comments, reactions, and collections). "
            + "Offline downloads on this PC are not removed automatically.\n\n"
            + "This cannot be undone. Continue?",
            "Delete",
            "Cancel");

        if (confirm != "Delete")
        {
            return;
        }


        var confirm2 = DarkMessageBox.Show(
            this,
            "Final confirmation",
            "Really delete your account and all synced cloud data forever?",
            "Yes, delete",
            "Cancel");

        if (confirm2 != "Yes, delete")
        {
            return;
        }

        if (DeleteAccountButton != null)
        {
            DeleteAccountButton.IsEnabled = false;
        }

        try
        {
            var (success, error) = await SupabaseApiService.Instance.DeleteAccountAsync();
            if (!success)
            {
                if (!_isClosed)
                {
                    DarkMessageBox.Show(
                        this,
                        "Delete Account",
                        string.IsNullOrWhiteSpace(error)
                            ? "Could not delete account. Try again later."
                            : error,
                        "OK");
                }

                return;
            }

            try
            {
                SessionResumeService.Instance.Clear();
                SessionPersistenceService.Clear();
            }
            catch (Exception ex)
            {
                AppLogger.Error("settings.account", "Failed to clear session after account delete.", ex);
            }

            await UpdateDatabaseSectionStatus();
            if (!_isClosed)
            {
                DarkMessageBox.Show(
                    this,
                    "Account deleted",
                    "Your account and cloud data were deleted. You can keep using Hidden offline or create a new account later.",
                    "OK");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("settings.account", "Delete account failed.", ex);
            if (!_isClosed)
            {
                DarkMessageBox.Show(this, "Delete Account", "Something went wrong while deleting your account.", "OK");
            }
        }
        finally
        {
            if (DeleteAccountButton != null && !_isClosed)
            {
                DeleteAccountButton.IsEnabled = true;
            }
        }
    }

    private async void OnSignOutClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var confirmation = DarkMessageBox.Show(this, "Sign Out",
                "Sign out of your account? Your saved login session will be cleared.",
                "Yes", "No");

            if (confirmation != "Yes")
            {
                return;
            }

            SupabaseApiService.Instance.Logout();

            try
            {
                SessionResumeService.Instance.Clear();
                SessionPersistenceService.Clear();
            }
            catch (Exception ex)
            {
                AppLogger.Error("settings.account", "Failed to clear session during sign out.", ex);
            }

            await UpdateDatabaseSectionStatus();
            if (!_isClosed)
            {
                DarkMessageBox.Show(this, "Account", "Signed out successfully.", "OK");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("settings.account", "OnSignOutClick failed.", ex);
        }
    }

    private async void OnSignInClick(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isClosing || _isSignInInProgress || IsLocalOnlyModeEnabled)
        {
            if (IsLocalOnlyModeEnabled)
            {
                UpdateLocalOnlyModeUi(enabled: true);
            }

            return;
        }

        _isSignInInProgress = true;
        if (SignInButton != null)
        {
            SignInButton.IsEnabled = false;
        }

        try
        {
            var login = new LoginWindow
            {
                Owner = this,
            };
            bool reachable = false;
            try
            {
                reachable = await SupabaseApiService.Instance.CheckReachableAsync();
            }
            catch { }

            if (_isClosed || _isClosing)
            {
                return;
            }

            login.ApiReachable = reachable;

            login.ShowDialog();

            if (!login.Authenticated)
            {
                await UpdateDatabaseSectionStatus();
                return;
            }

            OfflineSyncQueue.Instance.RequestSyncIfReady();

            try
            {
                await UserPreferencesService.Instance.SyncWithCloudAsync();

                var syncedPreset = UserPreferencesService.Instance.ThemePreset ?? "default";
                if (syncedPreset == "custom")
                {
                    ThemeService.ApplyCustomTheme(UserPreferencesService.Instance.CustomThemeHue, UserPreferencesService.Instance.CustomThemeSaturation);
                }
                else
                {
                    ThemeService.ApplyTheme(syncedPreset, UserPreferencesService.Instance.AccentColor);
                }
            }
            catch { }

            await UpdateDatabaseSectionStatus();

            if (!_isClosed && !_isClosing)
            {
                DarkMessageBox.Show(this, "Account", "Signed in successfully.", "OK");
            }

            return;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("settings.account", "OnSignInClick failed.", ex);
        }
        finally
        {
            _isSignInInProgress = false;
            if (!_isClosed && !_isClosing && SignInButton != null)
            {
                SignInButton.IsEnabled = true;
            }
        }
    }

    private static SolidColorBrush? GetThemeBrush(string resourceKey)
    {
        if (Application.Current?.TryFindResource(resourceKey) is SolidColorBrush brush)
        {
            return brush;
        }

        return Application.Current?.TryFindResource("ThemeText7A7A7ABrush") as SolidColorBrush;
    }


    private void PopulateThemePresets()
    {
        if (ThemePresetPanel == null) return;
        ThemePresetPanel.Children.Clear();
        _themePresetButtons.Clear();

        foreach (var preset in ThemeService.AvailablePresets)
        {
            AddThemePresetCard(preset);
        }

        if (!_themePresetButtons.ContainsKey("custom"))
        {
            AddThemePresetCard("custom");
        }

        RefreshThemePresetHighlights();
        LoadCurrentThemeIntoUI();
    }

    private void AddThemePresetCard(string preset)
    {
        var displayName = string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase)
            ? "Custom"
            : ThemeService.GetDisplayName(preset);
        var card = ThemePickerUi.CreatePresetCard(preset, displayName, OnThemePresetClick);
        card.Button.Style = (Style)TryFindResource("ThemePreviewCardButtonStyle");

        var isCustomSaved = !ThemeService.IsBuiltInPreset(preset) &&
                            !string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase);
        card.Button.ToolTip = isCustomSaved
            ? displayName + "\nLeft-click to apply. Right-click to delete."
            : displayName;
        if (isCustomSaved)
        {
            card.Button.MouseRightButtonUp += OnThemePresetRightClick;
        }

        ThemePresetPanel.Children.Add(card.Button);
        _themePresetButtons[preset] = card;
    }

    private void PopulateAccentSwatches()
    {
        if (ThemeAccentSwatchPanel == null) return;
        ThemeAccentSwatchPanel.Children.Clear();
        var current = UserPreferencesService.Instance.AccentColor ?? ThemeService.DefaultAccentHex;
        foreach (var hex in ThemeService.AccentChoices(current))
        {
            var selected = ThemeService.TryAcceptAccent(current, current, out var normalized)
                           && string.Equals(hex, normalized, StringComparison.OrdinalIgnoreCase);
            var swatch = ThemePickerUi.CreateAccentSwatch(hex, selected, OnAccentSwatchClick);
            ThemeAccentSwatchPanel.Children.Add(swatch);
        }

        if (ThemeAccentPreview != null)
        {
            ThemeAccentSwatchPanel.Children.Add(ThemeAccentPreview);
        }

        UpdateCustomAccentSwatchChrome();
    }

    private void RefreshThemePresetHighlights()
    {
        var currentPreset = UserPreferencesService.Instance.ThemePreset ?? "default";
        foreach (var (preset, card) in _themePresetButtons)
        {
            var selected = string.Equals(preset, currentPreset, StringComparison.OrdinalIgnoreCase);
            ThemePickerUi.ApplyPresetSelection(card, selected);
        }

        PopulateAccentSwatches();
    }

    private void UpdateCustomAccentSwatchChrome()
    {
        if (ThemeAccentPreview == null)
        {
            return;
        }

        var open = AccentColorWheelContainer?.Visibility == Visibility.Visible;
        ThemeAccentPreview.BorderThickness = new Thickness(open ? 2 : 1);
        ThemeAccentPreview.SetResourceReference(Control.BorderBrushProperty, open ? "ThemeAccentBrush" : "ThemeBorder4A4A4ABrush");
        ThemeAccentPreview.SetResourceReference(Control.BackgroundProperty, "ThemeSurface202020Brush");
    }

    private void LoadCurrentThemeIntoUI()
    {
        if (ThemeAccentTextBox == null) return;

        var currentPreset = UserPreferencesService.Instance.ThemePreset ?? "default";
        var currentAccent = UserPreferencesService.Instance.AccentColor ?? ThemeService.DefaultAccentHex;

        ThemeAccentTextBox.Text = currentAccent;
        UpdateThemeAccentPreview(currentAccent);
    }

    private void OnThemePresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string preset) return;

        if (preset == "custom" && !UserPreferencesService.Instance.SuppressCustomThemeDonatePrompt)
        {
            var (supportChoice, neverAgain) = DarkMessageBox.ShowWithDismissOption(
                this,
                "Support Hidden",
                "Themes are free. If you would like to support ongoing development, you can donate. Otherwise, continue to the theme editor.",
                "Fuck off, never show this again",
                "Donate", "Continue");
            if (neverAgain)
            {
                UserPreferencesService.Instance.SuppressCustomThemeDonatePrompt = true;
            }

            if (string.Equals(supportChoice, "Donate", StringComparison.Ordinal))
            {
                try
                {
                    Process.Start(new ProcessStartInfo("https://buymeacoffee.com/mariontop")
                    {
                        UseShellExecute = true,
                    });
                }
                catch { }
            }
        }

        if (preset == "custom")
        {
            this.Close();
            if (Application.Current.MainWindow is MainWindow mw)
            {
                mw.OpenCustomThemeEditor();
            }
            return;
        }

        UserPreferencesService.Instance.ThemePreset = preset;


        if (ThemeService.IsBuiltInPreset(preset))
        {
            var recommended = ThemeService.GetRecommendedAccent(preset);
            if (!string.IsNullOrWhiteSpace(recommended))
            {
                UserPreferencesService.Instance.AccentColor = recommended;
                if (ThemeAccentTextBox != null)
                    ThemeAccentTextBox.Text = recommended;
                UpdateThemeAccentPreview(recommended);
            }
        }


        ThemeService.ApplyTheme(preset, UserPreferencesService.Instance.AccentColor);

    }

    private void OnThemePresetRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string preset) return;
        e.Handled = true;

        var confirm = DarkMessageBox.Show(this, "Delete Theme", $"Are you sure you want to delete the custom theme '{preset}'?", "Yes", "No");
        if (confirm == "Yes")
        {
            var savedThemes = UserPreferencesService.Instance.SavedThemes.ToList();
            var target = savedThemes.FirstOrDefault(t => string.Equals(t.Name, preset, StringComparison.OrdinalIgnoreCase));
            if (target != null)
            {
                savedThemes.Remove(target);
                UserPreferencesService.Instance.SavedThemes = savedThemes;
            }


            ThemeService.RemoveSavedThemePreset(preset);


            if (string.Equals(UserPreferencesService.Instance.ThemePreset, preset, StringComparison.OrdinalIgnoreCase))
            {
                UserPreferencesService.Instance.ThemePreset = "default";
                ThemeService.ApplyTheme("default");
            }

            PopulateThemePresets();
        }
    }

    private void OnThemeAccentLostFocus(object sender, RoutedEventArgs e)
    {
        ApplyThemeAccentIfValidAndPrompt();
    }

    private void OnThemeAccentKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyThemeAccentIfValidAndPrompt();
        }
    }

    private void ApplyThemeAccentIfValidAndPrompt()
    {
        if (ShouldIgnorePreferenceChange() || ThemeAccentTextBox == null) return;

        var previous = UserPreferencesService.Instance.AccentColor ?? ThemeService.DefaultAccentHex;
        if (!ThemeService.TryAcceptAccent(ThemeAccentTextBox.Text, previous, out var normalized))
        {
            ThemeAccentTextBox.Text = previous;
            UpdateThemeAccentPreview(previous);
            return;
        }

        UpdateThemeAccentPreview(normalized);

        if (UserPreferencesService.Instance.AccentColor != normalized)
        {
            UserPreferencesService.Instance.AccentColor = normalized;
            var preset = UserPreferencesService.Instance.ThemePreset ?? "default";

            ThemeService.ApplyTheme(preset, normalized);
        }
    }

    private void OnThemeAccentTextChanged(object sender, TextChangedEventArgs e)
    {
        if (ThemeAccentTextBox == null) return;
        if (ThemeService.TryAcceptAccent(ThemeAccentTextBox.Text, null, out var normalized))
        {
            UpdateAccentColorIndicatorFromHex(normalized);
        }
    }

    private void UpdateThemeAccentPreview(string hex)
    {
        PopulateAccentSwatches();
        if (ThemeAccentLiveStrip == null || !ThemeService.TryNormalizeHex(hex, out var normalized))
        {
            return;
        }

        try
        {
            ThemeAccentLiveStrip.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(normalized)); // theme-audit: live preview of the accent being edited
        }
        catch
        {
        }
    }


    private bool _isPickingAccentColor = false;

    private void OnAccentSwatchClick(object sender, RoutedEventArgs e)
    {
        if (ShouldIgnorePreferenceChange() || sender is not Button { Tag: string hex }) return;
        if (!ThemeService.TryAcceptAccent(hex, UserPreferencesService.Instance.AccentColor, out var normalized)) return;

        if (ThemeAccentTextBox != null)
        {
            ThemeAccentTextBox.Text = normalized;
        }

        UpdateThemeAccentPreview(normalized);
        if (!string.Equals(UserPreferencesService.Instance.AccentColor, normalized, StringComparison.OrdinalIgnoreCase))
        {
            UserPreferencesService.Instance.AccentColor = normalized;
            var preset = UserPreferencesService.Instance.ThemePreset ?? "default";
            ThemeService.ApplyTheme(preset, normalized);
        }
        else
        {
            RefreshThemePresetHighlights();
        }
    }

    private void OnThemeAccentPreviewClick(object sender, RoutedEventArgs e)
    {
        if (AccentColorWheelContainer.Visibility == Visibility.Visible)
            AccentColorWheelContainer.Visibility = Visibility.Collapsed;
        else
        {
            AccentColorWheelContainer.Visibility = Visibility.Visible;
            UpdateAccentColorIndicatorFromHex(ThemeAccentTextBox.Text);
        }

        UpdateCustomAccentSwatchChrome();
    }

    private void OnAccentColorWheelMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            _isPickingAccentColor = true;
            AccentColorWheelImage.CaptureMouse();
            OnAccentColorWheelClickOrMove(e.GetPosition(AccentColorWheelImage));
        }
    }

    private void OnAccentColorWheelMouseMove(object sender, MouseEventArgs e)
    {
        if (_isPickingAccentColor && e.LeftButton == MouseButtonState.Pressed)
        {
            OnAccentColorWheelClickOrMove(e.GetPosition(AccentColorWheelImage));
        }
    }

    private void OnAccentColorWheelMouseUp(object sender, MouseButtonEventArgs e)
    {
        var wasPicking = _isPickingAccentColor;
        ReleaseAccentColorWheelCapture();
        if (wasPicking)
        {
            ApplyThemeAccentIfValidAndPrompt();
        }
    }

    private void ReleaseAccentColorWheelCapture()
    {
        if (!_isPickingAccentColor)
        {
            return;
        }

        _isPickingAccentColor = false;
        AccentColorWheelImage?.ReleaseMouseCapture();
    }

    private void OnAccentColorWheelClickOrMove(Point pt)
    {
        if (AccentColorWheelImage.Source is BitmapSource bitmap && AccentColorWheelImage.ActualWidth > 0 && AccentColorWheelImage.ActualHeight > 0)
        {
            double scaleX = bitmap.PixelWidth / AccentColorWheelImage.ActualWidth;
            double scaleY = bitmap.PixelHeight / AccentColorWheelImage.ActualHeight;
            int x = (int)(pt.X * scaleX);
            int y = (int)(pt.Y * scaleY);
            if (x >= 0 && x < bitmap.PixelWidth && y >= 0 && y < bitmap.PixelHeight)
            {
                if (TrySampleColorWheelPixel(bitmap, x, y, out var color))
                {
                    string hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
                    ThemeAccentTextBox.Text = hex;
                    UpdateThemeAccentPreview(hex);
                    Canvas.SetLeft(AccentColorWheelMarker, pt.X);
                    Canvas.SetTop(AccentColorWheelMarker, pt.Y);
                }
            }
        }
    }


    private static bool TrySampleColorWheelPixel(BitmapSource bitmap, int x, int y, out Color color)
    {
        color = Colors.Transparent;
        if (bitmap is null || x < 0 || y < 0 || x >= bitmap.PixelWidth || y >= bitmap.PixelHeight)
        {
            return false;
        }

        try
        {
            var format = bitmap.Format;
            var bytesPerPixel = (format.BitsPerPixel + 7) / 8;


            // theme-audit-begin: Colour sampled from the accent wheel bitmap, not a view token.
            if (format == PixelFormats.Bgra32 || format == PixelFormats.Pbgra32 || format == PixelFormats.Bgr32)
            {
                var pixels = new byte[4];
                bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixels, stride: 4, offset: 0);

                var alpha = format == PixelFormats.Bgr32 ? (byte)255 : pixels[3];
                if (alpha <= 10)
                {
                    return false;
                }

                var blue = pixels[0];
                var green = pixels[1];
                var red = pixels[2];
                if (format == PixelFormats.Pbgra32 && alpha < byte.MaxValue)
                {
                    red = Unpremultiply(red, alpha);
                    green = Unpremultiply(green, alpha);
                    blue = Unpremultiply(blue, alpha);
                }

                color = Color.FromArgb(alpha, red, green, blue);
                return true;
            }

            if (format == PixelFormats.Bgr24 || format == PixelFormats.Rgb24)
            {
                var pixels = new byte[3];
                bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixels, stride: 3, offset: 0);
                color = format == PixelFormats.Rgb24
                    ? Color.FromRgb(pixels[0], pixels[1], pixels[2])
                    : Color.FromRgb(pixels[2], pixels[1], pixels[0]);
                return true;
            }
            // theme-audit-end


            if (bytesPerPixel <= 0)
            {
                return false;
            }

            var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            return TrySampleColorWheelPixel(converted, x, y, out color);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static byte Unpremultiply(byte component, byte alpha)
    {
        if (alpha == 0)
        {
            return 0;
        }

        return (byte)Math.Min(byte.MaxValue, ((component * byte.MaxValue) + (alpha / 2)) / alpha);
    }

    private void UpdateAccentColorIndicatorFromHex(string hex)
    {
        try
        {
            if (!IsValidHexColor(hex)) return;
            var color = (Color)ColorConverter.ConvertFromString(hex);
            double r = color.R / 255.0; double g = color.G / 255.0; double b = color.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double delta = max - min;
            double hue = 0;
            if (delta > 0.0001)
            {
                if (Math.Abs(max - r) < 0.0001) hue = (g - b) / delta;
                else if (Math.Abs(max - g) < 0.0001) hue = 2.0 + (b - r) / delta;
                else hue = 4.0 + (r - g) / delta;
                hue *= 60.0;
                if (hue < 0) hue += 360.0;
            }
            double saturation = max > 0.0001 ? delta / max : 0;
            double center = 75.0; double radius = 73.0;
            double angleRad = hue * Math.PI / 180.0;
            double dist = saturation * radius;
            double px = center + dist * Math.Cos(angleRad);
            double py = center + dist * Math.Sin(angleRad);
            Canvas.SetLeft(AccentColorWheelMarker, px);
            Canvas.SetTop(AccentColorWheelMarker, py);
        } catch { }
    }
}
