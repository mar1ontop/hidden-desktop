using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nf10.Core.Models;
using Nf10.Desktop.Services.Ambient;

namespace Nf10.Desktop.Services;

public sealed class UserPreferencesService
{
    public const double DefaultLightNovelFontSize = 18;
    public const double MinLightNovelFontSize = 14;
    public const double MaxLightNovelFontSize = 32;
    public const double DefaultLightNovelLineWidth = 720;
    public const string DefaultLightNovelNarratorVoice = "af_nicole";
    public const double DefaultLightNovelNarratorSpeed = 1.0;
    public const double MinLightNovelNarratorSpeed = 0.7;
    public const double MaxLightNovelNarratorSpeed = 1.5;
    public const double DefaultLightNovelNarratorParagraphPauseSeconds = 0.6;
    public const double MinLightNovelNarratorParagraphPauseSeconds = 0;
    public const double MaxLightNovelNarratorParagraphPauseSeconds = 2;
    public const double DefaultLightNovelNarratorVolume = 1.0;
    public const double MinLightNovelLineWidth = 480;
    public const double MaxLightNovelLineWidth = 1100;
    public const double MinReaderCursorRevealDistance = 16;
    public const double MaxReaderCursorRevealDistance = 160;
    public const double DefaultReaderCursorRevealDistance = 48;

    private sealed class PreferencesPayload
    {
        public double ReaderScrollMultiplier { get; set; } = 3.5;
        public double ReaderZoom { get; set; } = 0.75;
        public bool StartWithWindows { get; set; } = false;
        public bool MinimizeToTray { get; set; } = false;
        public bool EnableSessionResume { get; set; } = false;
        public bool EnableReadingInsights { get; set; } = true;
        public bool EnableDiscordRichPresence { get; set; } = true;
        public string DiscordClientId { get; set; } = string.Empty;
        public bool? EnableAdultSources { get; set; } = true;
        public bool ShowSourceHealthPanel { get; set; } = false;
        public bool EnableExtendedSplashWarmup { get; set; } = false;
        public bool EnableFastStartup { get; set; } = true;

        public bool PreferOfflineBrowse { get; set; } = false;


        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? EnableLocalOnlyMode { get; set; }
        public bool EnableHardwareAcceleration { get; set; } = true;
        public bool SuppressGitHubUpdateNotifications { get; set; } = false;

        public bool SuppressReadingStreakPopup { get; set; } = true;
        public bool SuppressCustomThemeDonatePrompt { get; set; } = false;
        public bool RememberMe { get; set; } = true;
        public double TotalAppUsageSeconds { get; set; } = 0;
        public string LastUsedSource { get; set; } = "asurascans";

        public string AppMediaMode { get; set; } = "manga";
        public double LightNovelFontSize { get; set; } = DefaultLightNovelFontSize;
        public double LightNovelLineWidth { get; set; } = DefaultLightNovelLineWidth;
        public bool LightNovelNarratorOfferSeen { get; set; }
        public string LightNovelNarratorVoice { get; set; } = DefaultLightNovelNarratorVoice;
        public int LightNovelNarratorVoiceDefaultVersion { get; set; }
        public double LightNovelNarratorSpeed { get; set; } = DefaultLightNovelNarratorSpeed;
        public double LightNovelNarratorParagraphPauseSeconds { get; set; } = DefaultLightNovelNarratorParagraphPauseSeconds;
        public double LightNovelNarratorVolume { get; set; } = DefaultLightNovelNarratorVolume;
        public bool LightNovelNarratorPrefetchParagraphs { get; set; } = true;
        public bool LightNovelUseNarrator { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int>? LightNovelLeaveOffMarks { get; set; }
        public string AccentColor { get; set; } = ThemeService.DefaultAccentHex;
        public string ReaderSideColor { get; set; } = ThemeService.DefaultReaderSideHex;
        public string ThemePreset { get; set; } = "default";
        public bool EnableArtworkBackdrop { get; set; } = false;
        public bool EnableAnimatedHeroBackdrop { get; set; } = false;
        public bool EnableReaderAmbientMode { get; set; } = false;
        public bool EnableReaderFocusMode { get; set; } = false;
        public bool ShowCardPointerFocusRing { get; set; } = false;
        public bool? AutoHideReaderCursor { get; set; } = true;
        public double ReaderCursorRevealDistance { get; set; } = DefaultReaderCursorRevealDistance;
        public bool ReduceMotion { get; set; } = false;
        public double AmbientIntensity { get; set; } = 0.55;
        public double AmbientBlurStrength { get; set; } = 95.0;
        public double AmbientAnimationSpeed { get; set; } = 1.0;
        public bool AmbientReactsToScroll { get; set; } = false;
        public double AmbientSaturation { get; set; } = 1.0;
        public double AmbientBrightness { get; set; } = 1.0;


        public bool AmbientUseLookaheadMixing { get; set; } = true;
        public bool EnableDynamicAmbientMotion { get; set; } = false;
        public DynamicAmbientShapeStyle DynamicAmbientShapeStyle { get; set; } = DynamicAmbientShapeStyle.OrganicFluid;
        public double AmbientTransitionMixAmount { get; set; } = 0.25;
        public int AmbientMinTransitionMs { get; set; } = 600;
        public bool EnableSmoothScrolling { get; set; } = true;

        public bool EnableReaderPageVirtualization { get; set; } = true;

        public bool? EnableAnimeIntroAutoSkip { get; set; }
        public string PreferredAnimeAudio { get; set; } = "sub";

        public bool EnableNewChapterNotifications { get; set; } = true;

        public bool SeriesChapterSortNewest { get; set; } = false;
        public List<string> DisabledSources { get; set; } = [];
        public int CustomThemeHue { get; set; } = 215;
        public int CustomThemeSaturation { get; set; } = 20;
        public double CustomThemeGradientDirection { get; set; } = 0;
        public bool CustomThemeGradientEnabled { get; set; } = true;
        public string CustomThemeGradientLeftColor { get; set; } = string.Empty;
        public string CustomThemeGradientCenterColor { get; set; } = string.Empty;
        public string CustomThemeGradientRightColor { get; set; } = string.Empty;
        public string CustomThemeAccent2Color { get; set; } = string.Empty;
        public string CustomThemeSidebarColor { get; set; } = string.Empty;
        public double CustomThemeSidebarBlend { get; set; } = 65;
        public List<SavedTheme> SavedThemes { get; set; } = [];
    }

    private static readonly Lazy<UserPreferencesService> _instance = new(() => new UserPreferencesService());
    public static UserPreferencesService Instance => _instance.Value;

    private readonly string _settingsPath;
    private readonly object _saveGate = new();
    private Timer? _saveDebounceTimer;
    private bool _pendingSave;
    private SupabaseApiService.CloudPreferenceWorkOwner? _pendingCloudOwner;
    private const int SaveDebounceMs = 300;
    private const int MaxPreferencesJsonBytes = 65536;
    private const int MaxSavedThemeCount = 128;
    private const int MaxSavedThemeNameLength = 96;
    private const int MaxDisabledSourceCount = 256;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };
    private static readonly Regex AccentColorRegex = new(@"^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);
    private static readonly Regex SourceIdRegex = new(@"^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.Compiled);
    public event Action? PreferencesChanged;

    private double _readerScrollMultiplier = 3.5;
    public double ReaderScrollMultiplier
    {
        get => _readerScrollMultiplier;
        set => SaveClampedDouble(ref _readerScrollMultiplier, value, 1.0, 12.0);
    }

    private double _readerZoom = 0.75;
    public double ReaderZoom
    {
        get => _readerZoom;
        set => SaveClampedDouble(ref _readerZoom, value, ReaderLayoutMetrics.MinZoom, ReaderLayoutMetrics.MaxZoom);
    }

    private bool _startWithWindows;
    public bool StartWithWindows
    {
        get => _startWithWindows;
        set => SaveValue(ref _startWithWindows, value);
    }


    public void SyncStartWithWindowsFromRegistry(bool registryEnabled)
    {
        _startWithWindows = registryEnabled;
    }

    private bool _minimizeToTray;
    public bool MinimizeToTray
    {
        get => _minimizeToTray;
        set => SaveValue(ref _minimizeToTray, value);
    }

    private bool _enableSessionResume;
    public bool EnableSessionResume
    {
        get => _enableSessionResume;
        set => SaveValue(ref _enableSessionResume, value);
    }

    private bool _enableReadingInsights = true;
    public bool EnableReadingInsights
    {
        get => _enableReadingInsights;
        set => SaveValue(ref _enableReadingInsights, value);
    }

    private bool _enableDiscordRichPresence = true;
    public bool EnableDiscordRichPresence
    {
        get => _enableDiscordRichPresence;
        set => SaveValue(ref _enableDiscordRichPresence, value);
    }

    private string _discordClientId = string.Empty;
    public string DiscordClientId
    {
        get => _discordClientId;
        set => SaveValue(ref _discordClientId, SanitizeDiscordClientId(value));
    }

    private bool _enableAdultSources = true;
    public bool EnableAdultSources
    {
        get => _enableAdultSources;
        set => SaveValue(ref _enableAdultSources, value);
    }

    private bool _showSourceHealthPanel = false;
    public bool ShowSourceHealthPanel
    {
        get => _showSourceHealthPanel;
        set => SaveValue(ref _showSourceHealthPanel, value);
    }

    private bool _enableExtendedSplashWarmup;
    public bool EnableExtendedSplashWarmup
    {
        get => _enableExtendedSplashWarmup;
        set => Save(() =>
        {
            if (value == _enableExtendedSplashWarmup)
            {
                if (value && _enableFastStartup)
                {
                    _enableFastStartup = false;
                    return true;
                }

                return false;
            }

            _enableExtendedSplashWarmup = value;
            if (value)
            {
                _enableFastStartup = false;
            }

            return true;
        });
    }

    private bool _enableFastStartup = true;
    public bool EnableFastStartup
    {
        get => _enableFastStartup;
        set => Save(() =>
        {
            if (value == _enableFastStartup)
            {
                if (value && _enableExtendedSplashWarmup)
                {
                    _enableExtendedSplashWarmup = false;
                    return true;
                }

                return false;
            }

            _enableFastStartup = value;
            if (value)
            {
                _enableExtendedSplashWarmup = false;
            }

            return true;
        });
    }

    private bool _preferOfflineBrowse;


    public bool PreferOfflineBrowse
    {
        get => _preferOfflineBrowse;
        set => SaveValue(ref _preferOfflineBrowse, value);
    }

    private bool _enableLocalOnlyMode;


    public bool EnableLocalOnlyMode
    {
        get => _enableLocalOnlyMode || App.IsSourceBuildLocalOnly;
        set
        {
            if (App.IsSourceBuildLocalOnly)
            {
                LocalOnlyModePolicy.SetEnabled(true);
                return;
            }

            var changed = false;
            lock (_saveGate)
            {
                if (value != _enableLocalOnlyMode)
                {
                    _enableLocalOnlyMode = value;
                    changed = true;
                }
            }

            if (!changed)
            {
                return;
            }


            LocalOnlyModePolicy.SetEnabled(value);


            SaveImmediately(syncToCloud: false);
            if (!IsLiveThemeEditing)
            {
                NotifyPreferencesChanged();
            }
        }
    }

    private bool _enableHardwareAcceleration = true;
    public bool EnableHardwareAcceleration
    {
        get => _enableHardwareAcceleration;
        set => SaveValue(ref _enableHardwareAcceleration, value);
    }

    private bool _suppressGitHubUpdateNotifications;
    public bool SuppressGitHubUpdateNotifications
    {
        get => _suppressGitHubUpdateNotifications;
        set => SaveValue(ref _suppressGitHubUpdateNotifications, value);
    }

    private bool _suppressReadingStreakPopup = true;
    public bool SuppressReadingStreakPopup
    {
        get => _suppressReadingStreakPopup;
        set => SaveValue(ref _suppressReadingStreakPopup, value);
    }

    private bool _suppressCustomThemeDonatePrompt;
    public bool SuppressCustomThemeDonatePrompt
    {
        get => _suppressCustomThemeDonatePrompt;
        set => SaveValue(ref _suppressCustomThemeDonatePrompt, value);
    }

    private bool _rememberMe = true;
    public bool RememberMe
    {
        get => _rememberMe;
        set => SaveValue(ref _rememberMe, value);
    }


    public bool EnableAutomaticUpdates
    {
        get => !_suppressGitHubUpdateNotifications;
        set => SuppressGitHubUpdateNotifications = !value;
    }

    private double _totalAppUsageSeconds;
    public double TotalAppUsageSeconds
    {
        get => _totalAppUsageSeconds;
        set => Save(() =>
        {
            if (Math.Abs(_totalAppUsageSeconds - value) < 0.001)
            {
                return false;
            }

            _totalAppUsageSeconds = SanitizeTotalAppUsageSeconds(value);
            return true;
        });
    }

    private string _lastUsedSource = "asurascans";
    public string LastUsedSource
    {
        get => _lastUsedSource;
        set => SaveValue(ref _lastUsedSource, SanitizeSourceId(value), StringComparer.OrdinalIgnoreCase);
    }

    private AppMediaMode _appMediaMode = AppMediaMode.Manga;
    public AppMediaMode AppMediaMode
    {
        get => _appMediaMode;
        set => SaveValue(ref _appMediaMode, value);
    }

    private double _lightNovelFontSize = DefaultLightNovelFontSize;
    public double LightNovelFontSize
    {
        get => _lightNovelFontSize;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            SaveClampedDouble(ref _lightNovelFontSize, value, MinLightNovelFontSize, MaxLightNovelFontSize);
        }
    }

    private double _lightNovelLineWidth = DefaultLightNovelLineWidth;
    public double LightNovelLineWidth
    {
        get => _lightNovelLineWidth;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            SaveClampedDouble(ref _lightNovelLineWidth, value, MinLightNovelLineWidth, MaxLightNovelLineWidth);
        }
    }

    private bool _lightNovelNarratorOfferSeen;
    public bool LightNovelNarratorOfferSeen
    {
        get => _lightNovelNarratorOfferSeen;
        set => SaveValue(ref _lightNovelNarratorOfferSeen, value);
    }

    private string _lightNovelNarratorVoice = DefaultLightNovelNarratorVoice;
    public string LightNovelNarratorVoice
    {
        get => _lightNovelNarratorVoice;
        set => SaveValue(ref _lightNovelNarratorVoice, LightNovelNarrator.NormalizeVoiceId(value), StringComparer.Ordinal);
    }

    private double _lightNovelNarratorSpeed = DefaultLightNovelNarratorSpeed;
    public double LightNovelNarratorSpeed
    {
        get => _lightNovelNarratorSpeed;
        set
        {
            if (double.IsFinite(value))
                SaveClampedDouble(ref _lightNovelNarratorSpeed, value, MinLightNovelNarratorSpeed, MaxLightNovelNarratorSpeed);
        }
    }

    private double _lightNovelNarratorParagraphPauseSeconds = DefaultLightNovelNarratorParagraphPauseSeconds;
    public double LightNovelNarratorParagraphPauseSeconds
    {
        get => _lightNovelNarratorParagraphPauseSeconds;
        set
        {
            if (double.IsFinite(value))
                SaveClampedDouble(ref _lightNovelNarratorParagraphPauseSeconds, value, MinLightNovelNarratorParagraphPauseSeconds, MaxLightNovelNarratorParagraphPauseSeconds);
        }
    }

    private double _lightNovelNarratorVolume = DefaultLightNovelNarratorVolume;
    public double LightNovelNarratorVolume
    {
        get => _lightNovelNarratorVolume;
        set
        {
            if (double.IsFinite(value))
                SaveClampedDouble(ref _lightNovelNarratorVolume, value, 0, 1);
        }
    }

    private bool _lightNovelNarratorPrefetchParagraphs = true;
    public bool LightNovelNarratorPrefetchParagraphs
    {
        get => _lightNovelNarratorPrefetchParagraphs;
        set => SaveValue(ref _lightNovelNarratorPrefetchParagraphs, value);
    }

    private bool _lightNovelUseNarrator;
    public bool LightNovelUseNarrator
    {
        get => _lightNovelUseNarrator;
        set => SaveValue(ref _lightNovelUseNarrator, value);
    }

    private Dictionary<string, int>? _lightNovelLeaveOffMarks;

    internal void ReplaceLightNovelLeaveOffMarks(IReadOnlyDictionary<string, int> marks)
    {
        var copy = LightNovelLeaveOff.Sanitize(marks);
        lock (_saveGate)
        {
            if (LightNovelLeaveOff.SameMarks(_lightNovelLeaveOffMarks, copy))
            {
                return;
            }

            _lightNovelLeaveOffMarks = copy;
            ScheduleDebouncedSave();
        }
    }

    private bool _enableArtworkBackdrop;
    public bool EnableArtworkBackdrop
    {
        get => _enableArtworkBackdrop;
        set => SaveValue(ref _enableArtworkBackdrop, value);
    }

    private bool _enableAnimatedHeroBackdrop;
    public bool EnableAnimatedHeroBackdrop
    {
        get => _enableAnimatedHeroBackdrop;
        set => SaveValue(ref _enableAnimatedHeroBackdrop, value);
    }

    private bool _enableReaderAmbientMode;
    public bool EnableReaderAmbientMode
    {
        get => _enableReaderAmbientMode;
        set => SaveValue(ref _enableReaderAmbientMode, value);
    }

    private bool _enableReaderFocusMode;
    public bool EnableReaderFocusMode
    {
        get => _enableReaderFocusMode;
        set => SaveValue(ref _enableReaderFocusMode, value);
    }

    private bool _showCardPointerFocusRing;
    public bool ShowCardPointerFocusRing
    {
        get => _showCardPointerFocusRing;
        set => SaveValue(ref _showCardPointerFocusRing, value);
    }

    private bool _autoHideReaderCursor = true;
    public bool AutoHideReaderCursor
    {
        get => _autoHideReaderCursor;
        set => SaveValue(ref _autoHideReaderCursor, value);
    }

    private double _readerCursorRevealDistance = DefaultReaderCursorRevealDistance;
    public double ReaderCursorRevealDistance
    {
        get => _readerCursorRevealDistance;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            SaveClampedDouble(
                ref _readerCursorRevealDistance,
                value,
                MinReaderCursorRevealDistance,
                MaxReaderCursorRevealDistance);
        }
    }


    private bool _enableSmoothScrolling = true;
    public bool EnableSmoothScrolling
    {
        get => _enableSmoothScrolling;
        set => SaveValue(ref _enableSmoothScrolling, value);
    }

    private bool _enableReaderPageVirtualization = true;


    public bool EnableReaderPageVirtualization
    {
        get => _enableReaderPageVirtualization;
        set => SaveValue(ref _enableReaderPageVirtualization, value);
    }

    private bool _enableAnimeIntroAutoSkip = true;

    public bool EnableAnimeIntroAutoSkip
    {
        get => _enableAnimeIntroAutoSkip;
        set => SaveValue(ref _enableAnimeIntroAutoSkip, value);
    }

    private string _preferredAnimeAudio = "sub";

    public string PreferredAnimeAudio
    {
        get => _preferredAnimeAudio;
        set => SaveValue(
            ref _preferredAnimeAudio,
            string.Equals(value, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub",
            StringComparer.OrdinalIgnoreCase);
    }

    private bool _enableNewChapterNotifications = true;


    public bool EnableNewChapterNotifications
    {
        get => _enableNewChapterNotifications;
        set => SaveValue(ref _enableNewChapterNotifications, value);
    }


    private bool _seriesChapterSortNewest;
    public bool SeriesChapterSortNewest
    {
        get => _seriesChapterSortNewest;
        set => SaveValue(ref _seriesChapterSortNewest, value);
    }

    private readonly HashSet<string> _disabledSources = new(StringComparer.OrdinalIgnoreCase);

    public bool IsSourceEnabled(string? site)
    {
        var normalized = SiteNameHelper.NormalizeLooseTag(site);
        if (string.IsNullOrWhiteSpace(normalized)
            || string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        lock (_saveGate)
        {
            return !_disabledSources.Contains(normalized);
        }
    }

    public IReadOnlyCollection<string> GetDisabledSources()
    {
        lock (_saveGate)
        {
            return _disabledSources.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public void SetSourceEnabled(string? site, bool enabled)
    {
        var normalized = SiteNameHelper.NormalizeLooseTag(site);
        if (string.IsNullOrWhiteSpace(normalized)
            || string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Save(() => enabled
            ? _disabledSources.Remove(normalized)
            : _disabledSources.Add(normalized));
    }

    public void SetAllSourcesEnabled(IEnumerable<string> catalogSites, bool enabled)
    {
        Save(() =>
        {
            var changed = false;
            foreach (var site in catalogSites)
            {
                var normalized = SiteNameHelper.NormalizeLooseTag(site);
                if (string.IsNullOrWhiteSpace(normalized)
                    || string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                changed |= enabled
                    ? _disabledSources.Remove(normalized)
                    : _disabledSources.Add(normalized);
            }

            return changed;
        });
    }


    public void PruneDisabledSources(IEnumerable<string> catalogSites)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var site in catalogSites)
        {
            var normalized = SiteNameHelper.NormalizeLooseTag(site);
            if (!string.IsNullOrWhiteSpace(normalized)
                && !string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
            {
                known.Add(normalized);
            }
        }

        if (known.Count == 0)
        {
            return;
        }

        Save(() =>
        {
            if (_disabledSources.Count == 0)
            {
                return false;
            }

            var changed = false;
            foreach (var site in _disabledSources.ToArray())
            {
                if (!known.Contains(site))
                {
                    changed |= _disabledSources.Remove(site);
                }
            }

            return changed;
        });
    }

    private bool _reduceMotion;
    public bool ReduceMotion
    {
        get => _reduceMotion;
        set => SaveValue(ref _reduceMotion, value);
    }

    private double _ambientIntensity = 0.55;
    public double AmbientIntensity
    {
        get => _ambientIntensity;
        set => SaveClampedDouble(ref _ambientIntensity, value, 0.0, 1.0);
    }

    private double _ambientBlurStrength = 95.0;
    /// <summary>
    /// Scales the reader backdrop overlay (vignette/darken) opacity around the
    /// 95.0 neutral point. Despite the name it is not a blur radius: the panel
    /// textures are pre-blurred once at 160px and this only dims the overlays.
    /// </summary>
    public double AmbientBlurStrength
    {
        get => _ambientBlurStrength;
        set => SaveClampedDouble(ref _ambientBlurStrength, value, 20.0, 200.0);
    }

    private bool _ambientReactsToScroll;
    public bool AmbientReactsToScroll
    {
        get => _ambientReactsToScroll;
        set => SaveValue(ref _ambientReactsToScroll, value);
    }

    private double _ambientAnimationSpeed = 1.0;
    public double AmbientAnimationSpeed
    {
        get => _ambientAnimationSpeed;
        set => SaveClampedDouble(ref _ambientAnimationSpeed, value, 0.1, 3.0);
    }

    private double _ambientSaturation = 1.0;
    public double AmbientSaturation
    {
        get => _ambientSaturation;
        set => SaveClampedDouble(ref _ambientSaturation, value, 0.0, 2.0);
    }

    private double _ambientBrightness = 1.0;
    public double AmbientBrightness
    {
        get => _ambientBrightness;
        set => SaveClampedDouble(ref _ambientBrightness, value, 0.0, 2.0);
    }

    private bool _ambientUseLookaheadMixing = true;
    public bool AmbientUseLookaheadMixing
    {
        get => _ambientUseLookaheadMixing;
        set => SaveValue(ref _ambientUseLookaheadMixing, value);
    }

    private bool _enableDynamicAmbientMotion;
    public bool EnableDynamicAmbientMotion
    {
        get => _enableDynamicAmbientMotion;
        set => SaveValue(ref _enableDynamicAmbientMotion, value);
    }

    private DynamicAmbientShapeStyle _dynamicAmbientShapeStyle = DynamicAmbientShapeStyle.OrganicFluid;
    public DynamicAmbientShapeStyle DynamicAmbientShapeStyle
    {
        get => _dynamicAmbientShapeStyle;
        set => SaveValue(ref _dynamicAmbientShapeStyle, value);
    }

    private double _ambientTransitionMixAmount = 0.25;
    public double AmbientTransitionMixAmount
    {
        get => _ambientTransitionMixAmount;
        set => SaveClampedDouble(ref _ambientTransitionMixAmount, value, 0.0, 0.8);
    }

    private int _ambientMinTransitionMs = 600;
    public int AmbientMinTransitionMs
    {
        get => _ambientMinTransitionMs;
        set => SaveClampedInt(ref _ambientMinTransitionMs, value, 100, 3000);
    }

    private string _accentColor = ThemeService.DefaultAccentHex;
    public string AccentColor
    {
        get => _accentColor;
        set => SaveValue(ref _accentColor, SanitizeAccentColor(value), StringComparer.OrdinalIgnoreCase);
    }

    private string _themePreset = "default";
    public string ThemePreset
    {
        get => _themePreset;
        set => SaveValue(
            ref _themePreset,
            string.IsNullOrWhiteSpace(value) ? "default" : value.Trim().ToLowerInvariant(),
            StringComparer.OrdinalIgnoreCase);
    }

    private int _customThemeHue = 215;
    public int CustomThemeHue
    {
        get => _customThemeHue;
        set => SaveClampedInt(ref _customThemeHue, value, 0, 360);
    }

    private int _customThemeSaturation = 20;
    public int CustomThemeSaturation
    {
        get => _customThemeSaturation;
        set => SaveClampedInt(ref _customThemeSaturation, value, 0, 100);
    }

    private double _customThemeGradientDirection = 0;
    public double CustomThemeGradientDirection
    {
        get => _customThemeGradientDirection;
        set => SaveClampedDouble(ref _customThemeGradientDirection, value, 0.0, 360.0, 0.01);
    }

    private bool _customThemeGradientEnabled = true;
    public bool CustomThemeGradientEnabled
    {
        get => _customThemeGradientEnabled;
        set => SaveValue(ref _customThemeGradientEnabled, value);
    }

    private string _customThemeGradientLeftColor = string.Empty;
    public string CustomThemeGradientLeftColor
    {
        get => _customThemeGradientLeftColor;
        set => SaveValue(ref _customThemeGradientLeftColor, SanitizeColor(value, string.Empty), StringComparer.OrdinalIgnoreCase);
    }

    private string _customThemeGradientCenterColor = string.Empty;
    public string CustomThemeGradientCenterColor
    {
        get => _customThemeGradientCenterColor;
        set => SaveValue(ref _customThemeGradientCenterColor, SanitizeColor(value, string.Empty), StringComparer.OrdinalIgnoreCase);
    }

    private string _customThemeGradientRightColor = string.Empty;
    public string CustomThemeGradientRightColor
    {
        get => _customThemeGradientRightColor;
        set => SaveValue(ref _customThemeGradientRightColor, SanitizeColor(value, string.Empty), StringComparer.OrdinalIgnoreCase);
    }

    private string _customThemeAccent2Color = string.Empty;
    public string CustomThemeAccent2Color
    {
        get => _customThemeAccent2Color;
        set => SaveValue(ref _customThemeAccent2Color, SanitizeColor(value, string.Empty), StringComparer.OrdinalIgnoreCase);
    }

    private string _customThemeSidebarColor = string.Empty;
    public string CustomThemeSidebarColor
    {
        get => _customThemeSidebarColor;
        set => SaveValue(ref _customThemeSidebarColor, SanitizeColor(value, string.Empty), StringComparer.OrdinalIgnoreCase);
    }

    private double _customThemeSidebarBlend = 65;
    public double CustomThemeSidebarBlend
    {
        get => _customThemeSidebarBlend;
        set => SaveClampedDouble(ref _customThemeSidebarBlend, value, 0.0, 100.0, 0.5);
    }

    private List<SavedTheme> _savedThemes = [];
    public List<SavedTheme> SavedThemes
    {


        get
        {
            lock (_saveGate)
            {
                return CloneSavedThemes(_savedThemes);
            }
        }
        set => Save(() =>
        {
            _savedThemes = NormalizeSavedThemes(value);
            return true;
        });
    }

    public void ApplySavedThemeState(SavedTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);

        var hue = Math.Clamp(theme.Hue, 0, 360);
        var saturation = Math.Clamp(theme.Saturation, 0, 100);
        var direction = double.IsFinite(theme.GradientDirection)
            ? Math.Clamp(theme.GradientDirection, 0.0, 360.0)
            : 0.0;
        var accent = SanitizeColor(theme.AccentColor, string.Empty);
        var left = SanitizeColor(theme.GradientLeftColor, string.Empty);
        var center = SanitizeColor(theme.GradientCenterColor, string.Empty);
        var right = SanitizeColor(theme.GradientRightColor, string.Empty);
        var accent2 = SanitizeColor(theme.Accent2Color, string.Empty);
        var sidebar = SanitizeColor(theme.SidebarColor, string.Empty);
        var blend = double.IsFinite(theme.SidebarBlend)
            ? Math.Clamp(theme.SidebarBlend, 0.0, 100.0)
            : 65.0;

        Save(() =>
        {
            var changed = _customThemeHue != hue
                || _customThemeSaturation != saturation
                || Math.Abs(_customThemeGradientDirection - direction) >= 0.01
                || _customThemeGradientEnabled != theme.GradientEnabled
                || !string.Equals(_customThemeGradientLeftColor, left, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_customThemeGradientCenterColor, center, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_customThemeGradientRightColor, right, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_customThemeAccent2Color, accent2, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_customThemeSidebarColor, sidebar, StringComparison.OrdinalIgnoreCase)
                || Math.Abs(_customThemeSidebarBlend - blend) >= 0.5;

            if (!string.IsNullOrWhiteSpace(accent)
                && !string.Equals(_accentColor, accent, StringComparison.OrdinalIgnoreCase))
            {
                changed = true;
                _accentColor = accent;
            }

            if (!changed)
            {
                return false;
            }

            _customThemeHue = hue;
            _customThemeSaturation = saturation;
            _customThemeGradientDirection = direction;
            _customThemeGradientEnabled = theme.GradientEnabled;
            _customThemeGradientLeftColor = left;
            _customThemeGradientCenterColor = center;
            _customThemeGradientRightColor = right;
            _customThemeAccent2Color = accent2;
            _customThemeSidebarColor = sidebar;
            _customThemeSidebarBlend = blend;
            return true;
        });
    }

    private string _readerSideColor = ThemeService.DefaultReaderSideHex;
    public string ReaderSideColor
    {
        get => _readerSideColor;
        set => SaveValue(ref _readerSideColor, SanitizeColor(value, ThemeService.DefaultReaderSideHex), StringComparer.OrdinalIgnoreCase);
    }

    private UserPreferencesService()
    {
        _settingsPath = Path.Combine(
            AppDataPaths.LocalApplicationData,
            "NF10",
            "ui_settings.json");

        Load();
        LocalOnlyModePolicy.SetEnabled(EnableLocalOnlyMode);
        SupabaseApiService.Instance.AuthStateChanged += OnAuthStateChanged;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return;
            }

            _enableLocalOnlyMode = true;
            LocalOnlyModePolicy.SetEnabled(true);

            PreferencesPayload? payload;
            bool recovered;
            var info = new FileInfo(_settingsPath);
            if (!IsPreferencesFileSizeWithinLimit(info.Length))
            {
                AppLogger.Warn("prefs", $"Local preferences exceed the {MaxPreferencesJsonBytes} byte limit; preserving as .corrupt and ignoring it.");
                QuarantinePreferencesFile();


                var backupPath = _settingsPath + ".bak";
                if (!File.Exists(backupPath)
                    || !IsPreferencesFileSizeWithinLimit(new FileInfo(backupPath).Length)
                    || !AtomicFileWriter.TryReadJson<PreferencesPayload>(backupPath, JsonOptions, out payload, out _, MaxPreferencesJsonBytes)
                    || payload is null)
                {
                    return;
                }

                recovered = true;
            }
            else if (!AtomicFileWriter.TryReadJson<PreferencesPayload>(_settingsPath, JsonOptions, out payload, out recovered, MaxPreferencesJsonBytes) || payload is null)
            {
                return;
            }

            if (recovered)
            {
                AppLogger.Info("prefs", "Recovered user preferences from .bak backup.");
            }

            _readerScrollMultiplier = Math.Max(1.0, Math.Min(12.0, payload.ReaderScrollMultiplier));
            _readerZoom = Math.Clamp(payload.ReaderZoom, ReaderLayoutMetrics.MinZoom, ReaderLayoutMetrics.MaxZoom);
            _startWithWindows = payload.StartWithWindows;
            _minimizeToTray = payload.MinimizeToTray;
            _enableSessionResume = payload.EnableSessionResume;
            _enableReadingInsights = payload.EnableReadingInsights;
            _enableDiscordRichPresence = payload.EnableDiscordRichPresence;
            _discordClientId = SanitizeDiscordClientId(payload.DiscordClientId);
            _enableAdultSources = payload.EnableAdultSources ?? true;
            _showSourceHealthPanel = payload.ShowSourceHealthPanel;
            _enableExtendedSplashWarmup = payload.EnableExtendedSplashWarmup;
            _enableFastStartup = payload.EnableFastStartup;
            _preferOfflineBrowse = payload.PreferOfflineBrowse;
            _enableLocalOnlyMode = payload.EnableLocalOnlyMode ?? false;


            LocalOnlyModePolicy.SetEnabled(_enableLocalOnlyMode || App.IsSourceBuildLocalOnly);


            var normalizedStartupPreferences = NormalizeStartupWarmupPreferences(persistIfChanged: false);
            _enableHardwareAcceleration = payload.EnableHardwareAcceleration;
            _suppressGitHubUpdateNotifications = payload.SuppressGitHubUpdateNotifications;
            _suppressReadingStreakPopup = payload.SuppressReadingStreakPopup;
            _suppressCustomThemeDonatePrompt = payload.SuppressCustomThemeDonatePrompt;
            _rememberMe = payload.RememberMe;

            _totalAppUsageSeconds = SanitizeTotalAppUsageSeconds(payload.TotalAppUsageSeconds);
            _lastUsedSource = SanitizeSourceId(payload.LastUsedSource);
            _appMediaMode = ParseAppMediaMode(payload.AppMediaMode);
            _lightNovelFontSize = ClampLightNovelFontSize(payload.LightNovelFontSize);
            _lightNovelLineWidth = ClampLightNovelLineWidth(payload.LightNovelLineWidth);
            _lightNovelNarratorOfferSeen = payload.LightNovelNarratorOfferSeen;
            _lightNovelNarratorVoice = NormalizeStoredNarratorVoice(payload);
            _lightNovelNarratorSpeed = ClampLightNovelNarratorSpeed(payload.LightNovelNarratorSpeed);
            _lightNovelNarratorParagraphPauseSeconds = ClampLightNovelNarratorParagraphPause(payload.LightNovelNarratorParagraphPauseSeconds);
            _lightNovelNarratorVolume = ClampLightNovelNarratorVolume(payload.LightNovelNarratorVolume);
            _lightNovelNarratorPrefetchParagraphs = payload.LightNovelNarratorPrefetchParagraphs;
            _lightNovelUseNarrator = payload.LightNovelUseNarrator;
            ApplyLeaveOffMarks(payload.LightNovelLeaveOffMarks);
            _accentColor = SanitizeAccentColor(payload.AccentColor);
            _readerSideColor = SanitizeColor(payload.ReaderSideColor, ThemeService.DefaultReaderSideHex);
            _themePreset = string.IsNullOrWhiteSpace(payload.ThemePreset) ? "default" : payload.ThemePreset.Trim().ToLowerInvariant();
            _enableArtworkBackdrop = payload.EnableArtworkBackdrop;
            _enableAnimatedHeroBackdrop = payload.EnableAnimatedHeroBackdrop;
            _enableReaderAmbientMode = payload.EnableReaderAmbientMode;
            _enableReaderFocusMode = payload.EnableReaderFocusMode;
            _showCardPointerFocusRing = payload.ShowCardPointerFocusRing;
            _autoHideReaderCursor = payload.AutoHideReaderCursor ?? true;
            _readerCursorRevealDistance = ClampReaderCursorRevealDistance(payload.ReaderCursorRevealDistance);
            _reduceMotion = payload.ReduceMotion;
            _ambientIntensity = Math.Clamp(payload.AmbientIntensity, 0.0, 1.0);
            _ambientBlurStrength = Math.Clamp(payload.AmbientBlurStrength, 20.0, 200.0);
            _ambientAnimationSpeed = Math.Clamp(payload.AmbientAnimationSpeed, 0.1, 3.0);
            _ambientReactsToScroll = payload.AmbientReactsToScroll;
            _ambientSaturation = Math.Clamp(payload.AmbientSaturation, 0.0, 2.0);
            _ambientBrightness = Math.Clamp(payload.AmbientBrightness, 0.0, 2.0);
            _ambientUseLookaheadMixing = payload.AmbientUseLookaheadMixing;
            _enableDynamicAmbientMotion = payload.EnableDynamicAmbientMotion;
            _dynamicAmbientShapeStyle = payload.DynamicAmbientShapeStyle;
            _ambientTransitionMixAmount = Math.Clamp(payload.AmbientTransitionMixAmount, 0.0, 1.0);
            _ambientMinTransitionMs = Math.Clamp(payload.AmbientMinTransitionMs, 0, 5000);
            _disabledSources.Clear();
            ImportDisabledSources(payload.DisabledSources);
            _enableSmoothScrolling = payload.EnableSmoothScrolling;
            _enableReaderPageVirtualization = payload.EnableReaderPageVirtualization;
            _enableAnimeIntroAutoSkip = payload.EnableAnimeIntroAutoSkip ?? true;
            _preferredAnimeAudio = string.Equals(payload.PreferredAnimeAudio, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
            _enableNewChapterNotifications = payload.EnableNewChapterNotifications;
            _seriesChapterSortNewest = payload.SeriesChapterSortNewest;
            _customThemeHue = Math.Clamp(payload.CustomThemeHue, 0, 360);
            _customThemeSaturation = Math.Clamp(payload.CustomThemeSaturation, 0, 100);
            _customThemeGradientDirection = Math.Clamp(payload.CustomThemeGradientDirection, 0.0, 360.0);
            _customThemeGradientEnabled = payload.CustomThemeGradientEnabled;
            _customThemeGradientLeftColor = SanitizeColor(payload.CustomThemeGradientLeftColor, string.Empty);
            _customThemeGradientCenterColor = SanitizeColor(payload.CustomThemeGradientCenterColor, string.Empty);
            _customThemeGradientRightColor = SanitizeColor(payload.CustomThemeGradientRightColor, string.Empty);
            _customThemeAccent2Color = SanitizeColor(payload.CustomThemeAccent2Color, string.Empty);
            _customThemeSidebarColor = SanitizeColor(payload.CustomThemeSidebarColor, string.Empty);
            _customThemeSidebarBlend = double.IsFinite(payload.CustomThemeSidebarBlend)
                ? Math.Clamp(payload.CustomThemeSidebarBlend, 0.0, 100.0)
                : 65.0;
            _savedThemes = NormalizeSavedThemes(payload.SavedThemes);

            if (normalizedStartupPreferences)
            {
                SaveCore(syncToCloud: true);
            }
        }
        catch (IOException ex)
        {
            AppLogger.Warn("prefs", $"Local preferences are temporarily unavailable; using safe local-only defaults: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            AppLogger.Warn("prefs", $"Local preferences could not be accessed; using safe local-only defaults: {ex.Message}");
        }
        catch (Exception ex)
        {
            AppLogger.Error("prefs", "Failed to load local preferences; restoring defaults.", ex);
            QuarantinePreferencesFile();

            _readerScrollMultiplier = 3.5;
            _readerZoom = 0.75;
            _startWithWindows = false;
            _minimizeToTray = false;
            _enableSessionResume = false;
            _enableReadingInsights = true;
            _enableDiscordRichPresence = true;
            _discordClientId = string.Empty;
            _enableAdultSources = true;
            _showSourceHealthPanel = false;
            _enableExtendedSplashWarmup = false;
            _enableFastStartup = true;
            _preferOfflineBrowse = false;
            _enableLocalOnlyMode = true;
            LocalOnlyModePolicy.SetEnabled(true);
            _enableHardwareAcceleration = true;
            _suppressGitHubUpdateNotifications = false;
            _suppressReadingStreakPopup = true;
            _rememberMe = true;
            _autoHideReaderCursor = true;
            _readerCursorRevealDistance = DefaultReaderCursorRevealDistance;
            _enableReaderFocusMode = false;
            _showCardPointerFocusRing = false;

            _totalAppUsageSeconds = 0;
            _lastUsedSource = "asurascans";
            _appMediaMode = AppMediaMode.Manga;
            _accentColor = ThemeService.DefaultAccentHex;
            _readerSideColor = ThemeService.DefaultReaderSideHex;
            _themePreset = "default";
            _enableArtworkBackdrop = false;
            _enableAnimatedHeroBackdrop = false;
            _enableReaderAmbientMode = false;
            _enableDynamicAmbientMotion = false;
            _reduceMotion = false;
            _ambientIntensity = 0.55;
            _ambientBlurStrength = 95.0;
            _ambientAnimationSpeed = 1.0;
            _ambientSaturation = 1.0;
            _ambientBrightness = 1.0;
            _enableSmoothScrolling = true;
            _enableReaderPageVirtualization = true;
            _enableAnimeIntroAutoSkip = true;
            _preferredAnimeAudio = "sub";
            _enableNewChapterNotifications = true;
            _seriesChapterSortNewest = false;
            _disabledSources.Clear();
            _customThemeHue = 215;
            _customThemeSaturation = 20;
            _customThemeGradientDirection = 0;
            _customThemeGradientEnabled = true;
            _customThemeSidebarBlend = 65;
            _savedThemes = [];
        }
    }

    private int _liveThemeEditDepth;


    public void BeginLiveThemeEdit()
    {
        Interlocked.Increment(ref _liveThemeEditDepth);
    }

    public void EndLiveThemeEdit(bool persist = true)
    {
        var depth = Interlocked.Decrement(ref _liveThemeEditDepth);
        if (depth < 0)
        {
            Interlocked.Exchange(ref _liveThemeEditDepth, 0);
        }

        if (depth <= 0 && persist)
        {
            SaveImmediately(syncToCloud: true);
            NotifyPreferencesChanged();
        }
    }

    public bool IsLiveThemeEditing => Volatile.Read(ref _liveThemeEditDepth) > 0;

    private void Save(Func<bool>? tryMutate = null)
    {
        var changed = false;
        lock (_saveGate)
        {
            changed = tryMutate?.Invoke() ?? true;
            if (changed && !IsLiveThemeEditing)
            {
                ScheduleDebouncedSave();
            }
        }

        NotifyIfChanged(changed);
    }

    private void SaveValue<T>(ref T field, T newValue, IEqualityComparer<T>? comparer = null)
    {
        comparer ??= EqualityComparer<T>.Default;
        var changed = false;
        lock (_saveGate)
        {
            changed = !comparer.Equals(field, newValue);
            if (changed)
            {
                field = newValue;
                if (!IsLiveThemeEditing)
                {
                    ScheduleDebouncedSave();
                }
            }
        }

        NotifyIfChanged(changed);
    }

    private void SaveDouble(ref double field, double newValue, double epsilon = 0.001)
    {
        var changed = false;
        lock (_saveGate)
        {
            changed = !(Math.Abs(newValue - field) < epsilon);
            if (changed)
            {
                field = newValue;
                if (!IsLiveThemeEditing)
                {
                    ScheduleDebouncedSave();
                }
            }
        }

        NotifyIfChanged(changed);
    }

    private static double ClampReaderCursorRevealDistance(double value)
    {
        if (!double.IsFinite(value))
        {
            return DefaultReaderCursorRevealDistance;
        }

        return Math.Clamp(value, MinReaderCursorRevealDistance, MaxReaderCursorRevealDistance);
    }

    private void SaveClampedDouble(ref double field, double value, double min, double max, double epsilon = 0.001)
    {
        SaveDouble(ref field, Math.Clamp(value, min, max), epsilon);
    }

    private void SaveClampedInt(ref int field, int value, int min, int max)
    {
        SaveValue(ref field, Math.Clamp(value, min, max));
    }

    private void NotifyIfChanged(bool changed)
    {
        if (changed && !IsLiveThemeEditing)
        {
            NotifyPreferencesChanged();
        }
    }

    private void NotifyPreferencesChanged()
    {
        var handlers = PreferencesChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch (Exception ex)
            {
                AppLogger.Error("prefs", "PreferencesChanged subscriber failed.", ex);
            }
        }
    }

    private void ScheduleDebouncedSave()
    {
        _pendingSave = true;
        _pendingCloudOwner = SupabaseApiService.Instance.CaptureCloudPreferenceWorkOwner();
        _saveDebounceTimer ??= new Timer(FlushDebouncedSave, null, SaveDebounceMs, Timeout.Infinite);
        _saveDebounceTimer.Change(SaveDebounceMs, Timeout.Infinite);
    }

    private void FlushDebouncedSave(object? _)
    {
        lock (_saveGate)
        {
            if (!_pendingSave)
            {
                return;
            }

            _pendingSave = false;
            var expectedCloudOwner = _pendingCloudOwner;
            _pendingCloudOwner = null;
            SaveCore(
                syncToCloud: true,
                expectedCloudOwner: expectedCloudOwner,
                captureCloudOwnerAtSave: false);
        }
    }

    public void SaveImmediately(bool syncToCloud = true)
    {
        lock (_saveGate)
        {
            _pendingSave = false;
            _pendingCloudOwner = null;
            var expectedCloudOwner = syncToCloud
                ? SupabaseApiService.Instance.CaptureCloudPreferenceWorkOwner()
                : null;
            SaveCore(
                syncToCloud,
                expectedCloudOwner: expectedCloudOwner,
                captureCloudOwnerAtSave: false);
        }
    }


    public void Shutdown()
    {
        lock (_saveGate)
        {
            if (_pendingSave)
            {
                try
                {
                    SaveCore(syncToCloud: false);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("prefs", $"Shutdown flush failed: {ex.Message}");
                }
            }

            _pendingSave = false;
            _pendingCloudOwner = null;
            SupabaseApiService.Instance.AuthStateChanged -= OnAuthStateChanged;
            if (_saveDebounceTimer is not null)
            {
                _saveDebounceTimer.Dispose();
                _saveDebounceTimer = null;
            }
        }
    }

    private void SaveCore(
        bool syncToCloud = true,
        SupabaseApiService.CloudPreferenceWorkOwner? expectedCloudOwner = null,
        bool captureCloudOwnerAtSave = true)
    {
        _pendingSave = false;

        try
        {
            var payload = CreatePayloadSnapshot();
            DropLeaveOffIfPayloadTooLarge(payload);
            AtomicFileWriter.WriteJsonAtomic(_settingsPath, payload, JsonOptions, createBackup: true);

            var cloud = SupabaseApiService.Instance;
            var cloudOwner = expectedCloudOwner
                ?? (captureCloudOwnerAtSave ? cloud.CaptureCloudPreferenceWorkOwner() : null);
            if (syncToCloud
                && !OfflineSessionPolicy.IsLocalOnlyMode
                && cloudOwner is SupabaseApiService.CloudPreferenceWorkOwner owner
                && cloud.IsCloudPreferenceWorkOwnerCurrent(owner))
            {


                var cloudPayload = CreatePayloadSnapshot(includeLocalOnlyMode: false);
                DropLeaveOffIfPayloadTooLarge(cloudPayload);
                var json = JsonSerializer.Serialize(cloudPayload, JsonOptions);
                _ = cloud.SaveCloudPreferencesAsync(json, expectedOwner: owner).ContinueWith(
                    t =>
                    {
                        if (t.IsCanceled)
                        {
                            return;
                        }

                        if (t.IsFaulted)
                        {
                            AppLogger.Warn("prefs", $"Cloud preference save failed: {t.Exception?.GetBaseException()?.Message}");
                        }
                        else if (!t.Result)
                        {
                            AppLogger.Warn("prefs", "Cloud preference save did not complete; will retry on next save.");
                        }
                    },
                    TaskContinuationOptions.ExecuteSynchronously);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("prefs", "Failed to persist local preferences.", ex);
        }
    }

    private string BuildPayloadJson()
    {
        var payload = CreatePayloadSnapshot();
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    private PreferencesPayload CreatePayloadSnapshot(bool includeLocalOnlyMode = true)
    {
        return new PreferencesPayload
        {
            ReaderScrollMultiplier = _readerScrollMultiplier,
            ReaderZoom = _readerZoom,
            StartWithWindows = _startWithWindows,
            MinimizeToTray = _minimizeToTray,
            EnableSessionResume = _enableSessionResume,
            EnableReadingInsights = _enableReadingInsights,
            EnableDiscordRichPresence = _enableDiscordRichPresence,
            DiscordClientId = _discordClientId,
            EnableAdultSources = _enableAdultSources,
            ShowSourceHealthPanel = _showSourceHealthPanel,
            EnableExtendedSplashWarmup = _enableExtendedSplashWarmup,
            EnableFastStartup = _enableFastStartup,
            PreferOfflineBrowse = _preferOfflineBrowse,
            EnableLocalOnlyMode = includeLocalOnlyMode ? _enableLocalOnlyMode : null,
            EnableHardwareAcceleration = _enableHardwareAcceleration,
            SuppressGitHubUpdateNotifications = _suppressGitHubUpdateNotifications,
            SuppressReadingStreakPopup = _suppressReadingStreakPopup,
            SuppressCustomThemeDonatePrompt = _suppressCustomThemeDonatePrompt,
            RememberMe = _rememberMe,
            TotalAppUsageSeconds = _totalAppUsageSeconds,
            LastUsedSource = _lastUsedSource,
            AppMediaMode = FormatAppMediaMode(_appMediaMode),
            LightNovelFontSize = _lightNovelFontSize,
            LightNovelLineWidth = _lightNovelLineWidth,
            LightNovelNarratorOfferSeen = _lightNovelNarratorOfferSeen,
            LightNovelNarratorVoice = _lightNovelNarratorVoice,
            LightNovelNarratorVoiceDefaultVersion = 1,
            LightNovelNarratorSpeed = _lightNovelNarratorSpeed,
            LightNovelNarratorParagraphPauseSeconds = _lightNovelNarratorParagraphPauseSeconds,
            LightNovelNarratorVolume = _lightNovelNarratorVolume,
            LightNovelNarratorPrefetchParagraphs = _lightNovelNarratorPrefetchParagraphs,
            LightNovelUseNarrator = _lightNovelUseNarrator,
            LightNovelLeaveOffMarks = CopyLeaveOffMarks(_lightNovelLeaveOffMarks),
            AccentColor = _accentColor,
            ReaderSideColor = _readerSideColor,
            ThemePreset = _themePreset,
            EnableArtworkBackdrop = _enableArtworkBackdrop,
            EnableAnimatedHeroBackdrop = _enableAnimatedHeroBackdrop,
            EnableReaderAmbientMode = _enableReaderAmbientMode,
            EnableReaderFocusMode = _enableReaderFocusMode,
            ShowCardPointerFocusRing = _showCardPointerFocusRing,
            AutoHideReaderCursor = _autoHideReaderCursor,
            ReaderCursorRevealDistance = _readerCursorRevealDistance,
            ReduceMotion = _reduceMotion,
            AmbientIntensity = _ambientIntensity,
            AmbientBlurStrength = _ambientBlurStrength,
            AmbientAnimationSpeed = _ambientAnimationSpeed,
            AmbientReactsToScroll = _ambientReactsToScroll,
            AmbientSaturation = _ambientSaturation,
            AmbientBrightness = _ambientBrightness,
            AmbientUseLookaheadMixing = _ambientUseLookaheadMixing,
            EnableDynamicAmbientMotion = _enableDynamicAmbientMotion,
            DynamicAmbientShapeStyle = _dynamicAmbientShapeStyle,
            AmbientTransitionMixAmount = _ambientTransitionMixAmount,
            AmbientMinTransitionMs = _ambientMinTransitionMs,
            EnableSmoothScrolling = _enableSmoothScrolling,
            EnableReaderPageVirtualization = _enableReaderPageVirtualization,
            EnableAnimeIntroAutoSkip = _enableAnimeIntroAutoSkip,
            PreferredAnimeAudio = _preferredAnimeAudio,
            EnableNewChapterNotifications = _enableNewChapterNotifications,
            SeriesChapterSortNewest = _seriesChapterSortNewest,
            DisabledSources = _disabledSources.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList(),
            CustomThemeHue = _customThemeHue,
            CustomThemeSaturation = _customThemeSaturation,
            CustomThemeGradientDirection = _customThemeGradientDirection,
            CustomThemeGradientEnabled = _customThemeGradientEnabled,
            CustomThemeGradientLeftColor = _customThemeGradientLeftColor,
            CustomThemeGradientCenterColor = _customThemeGradientCenterColor,
            CustomThemeGradientRightColor = _customThemeGradientRightColor,
            CustomThemeAccent2Color = _customThemeAccent2Color,
            CustomThemeSidebarColor = _customThemeSidebarColor,
            CustomThemeSidebarBlend = _customThemeSidebarBlend,
            SavedThemes = CloneSavedThemes(_savedThemes),
        };
    }


    public string ToJson() => BuildPayloadJson();


    public void ApplyFromJson(string? json)
    {
        var cloud = SupabaseApiService.Instance;
        var expectedCloudOwner = cloud.CaptureCloudPreferenceWorkOwner();
        if (expectedCloudOwner is null)
        {
            return;
        }

        if (!TryDeserializePayload(json, out var payload))
        {
            return;
        }

        var applied = false;
        lock (_saveGate)
        {
            if (!cloud.IsCloudPreferenceWorkOwnerCurrent(expectedCloudOwner.Value))
            {
                return;
            }

            try
            {
                MergeCloudPayload(payload, preferCloudScalars: true);
                SaveCore(
                    syncToCloud: true,
                    expectedCloudOwner: expectedCloudOwner,
                    captureCloudOwnerAtSave: false);
                applied = true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("prefs", "Failed to apply cloud preferences.", ex);
            }
        }

        if (applied)
        {
            NotifyPreferencesChanged();
        }
    }


    public async Task SyncWithCloudAsync(CancellationToken ct = default)
    {
        var cloud = SupabaseApiService.Instance;
        var expectedCloudOwner = cloud.CaptureCloudPreferenceWorkOwner();
        if (expectedCloudOwner is null)
        {
            return;
        }

        var prefsLoad = await cloud.LoadCloudPreferencesDetailedAsync(ct, expectedCloudOwner);
        if (!cloud.IsCloudPreferenceWorkOwnerCurrent(expectedCloudOwner.Value))
        {
            return;
        }

        if (prefsLoad.Status == SupabaseApiService.CloudPreferencesLoadStatus.Error)
        {


            AppLogger.Warn("prefs", "Skipping cloud preference sync after a failed load; will retry later.");
            return;
        }

        var cloudSnapshot = prefsLoad.Snapshot;

        var localTimestampUtc = GetLocalFileTimestampUtc();
        var changed = false;

        lock (_saveGate)
        {
            if (!cloud.IsCloudPreferenceWorkOwnerCurrent(expectedCloudOwner.Value))
            {
                return;
            }

            try
            {
                if (cloudSnapshot is null || string.IsNullOrWhiteSpace(cloudSnapshot.PreferencesJson))
                {
                    SaveCore(
                        syncToCloud: true,
                        expectedCloudOwner: expectedCloudOwner,
                        captureCloudOwnerAtSave: false);
                    return;
                }

                if (!TryDeserializePayload(cloudSnapshot.PreferencesJson, out var cloudPayload))
                {
                    SaveCore(
                        syncToCloud: true,
                        expectedCloudOwner: expectedCloudOwner,
                        captureCloudOwnerAtSave: false);
                    return;
                }

                if (localTimestampUtc is null)
                {
                    MergeCloudPayload(cloudPayload, preferCloudScalars: true);
                    changed = true;
                }
                else if (cloudSnapshot.UpdatedAtUtc is DateTime cloudUpdatedUtc
                         && cloudUpdatedUtc > localTimestampUtc.Value.AddSeconds(1))
                {
                    MergeCloudPayload(cloudPayload, preferCloudScalars: true);
                    changed = true;
                }
                else if (cloudSnapshot.UpdatedAtUtc is DateTime cloudUpdatedUtc2
                         && localTimestampUtc.Value > cloudUpdatedUtc2.AddSeconds(1))
                {
                    changed = false;
                }
                else
                {
                    var before = BuildPayloadJson();
                    MergeCloudPayload(cloudPayload, preferCloudScalars: false);
                    changed = !string.Equals(before, BuildPayloadJson(), StringComparison.Ordinal);
                }

                SaveCore(
                    syncToCloud: true,
                    expectedCloudOwner: expectedCloudOwner,
                    captureCloudOwnerAtSave: false);
            }
            catch (Exception ex)
            {
                AppLogger.Error("prefs", "Cloud preference sync failed.", ex);
            }
        }

        if (changed)
        {
            NotifyPreferencesChanged();
        }
    }

    private DateTime? GetLocalFileTimestampUtc()
    {
        try
        {
            return File.Exists(_settingsPath)
                ? File.GetLastWriteTimeUtc(_settingsPath)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private void OnAuthStateChanged(bool _)
    {
        lock (_saveGate)
        {


            _pendingCloudOwner = null;
        }
    }

    private static bool TryDeserializePayload(string? json, out PreferencesPayload payload)
    {
        payload = new PreferencesPayload();
        if (string.IsNullOrEmpty(json) || json.Length > MaxPreferencesJsonBytes)
        {
            if (!string.IsNullOrEmpty(json) && json.Length > MaxPreferencesJsonBytes)
            {
                AppLogger.Warn("prefs", "Cloud preferences payload too large, ignoring.");
            }

            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<PreferencesPayload>(json, JsonOptions);
            if (parsed is null)
            {
                return false;
            }

            payload = parsed;
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("prefs", "Malformed preferences payload ignored.", ex);
            return false;
        }
    }

    private void MergeCloudPayload(PreferencesPayload cloud, bool preferCloudScalars)
    {
        var localDisabled = _disabledSources.ToArray();
        var localUsage = _totalAppUsageSeconds;
        var localLastUsedSource = _lastUsedSource;
        var localAccentColor = _accentColor;
        var localReaderSideColor = _readerSideColor;
        var localThemePreset = _themePreset;
        var localStartWithWindows = _startWithWindows;

        if (preferCloudScalars)
        {
            ApplyPayloadScalars(cloud);
        }
        else
        {
            UnionScalarPreferences(cloud);
        }

        _startWithWindows = localStartWithWindows;
        ApplyLeaveOffMarks(cloud.LightNovelLeaveOffMarks);
        _totalAppUsageSeconds = Math.Max(localUsage, SanitizeTotalAppUsageSeconds(cloud.TotalAppUsageSeconds));
        _lastUsedSource = preferCloudScalars
            ? (string.IsNullOrWhiteSpace(cloud.LastUsedSource) ? localLastUsedSource : SanitizeSourceId(cloud.LastUsedSource))
            : localLastUsedSource;
        _accentColor = preferCloudScalars
            ? (string.IsNullOrWhiteSpace(cloud.AccentColor) ? localAccentColor : SanitizeAccentColor(cloud.AccentColor))
            : localAccentColor;
        _readerSideColor = preferCloudScalars
            ? (string.IsNullOrWhiteSpace(cloud.ReaderSideColor) ? localReaderSideColor : SanitizeColor(cloud.ReaderSideColor, ThemeService.DefaultReaderSideHex))
            : localReaderSideColor;
        _themePreset = preferCloudScalars
            ? (string.IsNullOrWhiteSpace(cloud.ThemePreset) ? localThemePreset : cloud.ThemePreset.Trim().ToLowerInvariant())
            : localThemePreset;

        _disabledSources.Clear();
        if (preferCloudScalars)
        {
            ImportDisabledSources(cloud.DisabledSources);
        }
        else
        {
            ImportDisabledSources(localDisabled);
            ImportDisabledSources(cloud.DisabledSources);
        }

        NormalizeStartupWarmupPreferences(persistIfChanged: false);
    }

    private void ApplyPayloadScalars(PreferencesPayload payload)
    {
        _readerScrollMultiplier = Math.Max(1.0, Math.Min(12.0, payload.ReaderScrollMultiplier));
        _readerZoom = Math.Clamp(payload.ReaderZoom, ReaderLayoutMetrics.MinZoom, ReaderLayoutMetrics.MaxZoom);
        _minimizeToTray = payload.MinimizeToTray;
        _enableSessionResume = payload.EnableSessionResume;
        _enableReadingInsights = payload.EnableReadingInsights;
        _enableDiscordRichPresence = payload.EnableDiscordRichPresence;
        _discordClientId = SanitizeDiscordClientId(payload.DiscordClientId);
        _enableAdultSources = payload.EnableAdultSources ?? true;
            _showSourceHealthPanel = payload.ShowSourceHealthPanel;
        _enableExtendedSplashWarmup = payload.EnableExtendedSplashWarmup;
        _enableFastStartup = payload.EnableFastStartup;


        _preferOfflineBrowse = SupabaseApiService.Instance.HasRefreshableSession()
            ? false
            : payload.PreferOfflineBrowse;
        _enableHardwareAcceleration = payload.EnableHardwareAcceleration;
        _suppressGitHubUpdateNotifications = payload.SuppressGitHubUpdateNotifications;
        _suppressReadingStreakPopup = payload.SuppressReadingStreakPopup;
        _suppressCustomThemeDonatePrompt = payload.SuppressCustomThemeDonatePrompt;
        _rememberMe = payload.RememberMe;
        _appMediaMode = ParseAppMediaMode(payload.AppMediaMode);
        _lightNovelFontSize = ClampLightNovelFontSize(payload.LightNovelFontSize);
        _lightNovelLineWidth = ClampLightNovelLineWidth(payload.LightNovelLineWidth);
        _lightNovelNarratorOfferSeen = payload.LightNovelNarratorOfferSeen;
        _lightNovelNarratorVoice = NormalizeStoredNarratorVoice(payload);
        _lightNovelNarratorSpeed = ClampLightNovelNarratorSpeed(payload.LightNovelNarratorSpeed);
        _lightNovelNarratorParagraphPauseSeconds = ClampLightNovelNarratorParagraphPause(payload.LightNovelNarratorParagraphPauseSeconds);
        _lightNovelNarratorVolume = ClampLightNovelNarratorVolume(payload.LightNovelNarratorVolume);
        _lightNovelNarratorPrefetchParagraphs = payload.LightNovelNarratorPrefetchParagraphs;
        _lightNovelUseNarrator = payload.LightNovelUseNarrator;
        _enableArtworkBackdrop = payload.EnableArtworkBackdrop;
        _enableAnimatedHeroBackdrop = payload.EnableAnimatedHeroBackdrop;
        _readerSideColor = SanitizeColor(payload.ReaderSideColor, ThemeService.DefaultReaderSideHex);
        _enableReaderAmbientMode = payload.EnableReaderAmbientMode;
        _enableReaderFocusMode = payload.EnableReaderFocusMode;
        _showCardPointerFocusRing = payload.ShowCardPointerFocusRing;
        _autoHideReaderCursor = payload.AutoHideReaderCursor ?? true;
        _readerCursorRevealDistance = ClampReaderCursorRevealDistance(payload.ReaderCursorRevealDistance);
        _reduceMotion = payload.ReduceMotion;
        _ambientIntensity = Math.Clamp(payload.AmbientIntensity, 0.0, 1.0);
        _ambientBlurStrength = Math.Clamp(payload.AmbientBlurStrength, 20.0, 200.0);
        _ambientAnimationSpeed = Math.Clamp(payload.AmbientAnimationSpeed, 0.1, 3.0);
        _ambientSaturation = Math.Clamp(payload.AmbientSaturation, 0.0, 2.0);
        _ambientBrightness = Math.Clamp(payload.AmbientBrightness, 0.0, 2.0);
        _ambientUseLookaheadMixing = payload.AmbientUseLookaheadMixing;
        _enableDynamicAmbientMotion = payload.EnableDynamicAmbientMotion;
        _dynamicAmbientShapeStyle = payload.DynamicAmbientShapeStyle;
        _ambientTransitionMixAmount = Math.Clamp(payload.AmbientTransitionMixAmount, 0.0, 1.0);
        _ambientMinTransitionMs = Math.Clamp(payload.AmbientMinTransitionMs, 0, 5000);
        _ambientReactsToScroll = payload.AmbientReactsToScroll;
        _enableSmoothScrolling = payload.EnableSmoothScrolling;
        _enableReaderPageVirtualization = payload.EnableReaderPageVirtualization;
        _enableAnimeIntroAutoSkip = payload.EnableAnimeIntroAutoSkip ?? true;
        _preferredAnimeAudio = string.Equals(payload.PreferredAnimeAudio, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
        _enableNewChapterNotifications = payload.EnableNewChapterNotifications;
        _seriesChapterSortNewest = payload.SeriesChapterSortNewest;
        _customThemeHue = Math.Clamp(payload.CustomThemeHue, 0, 360);
        _customThemeSaturation = Math.Clamp(payload.CustomThemeSaturation, 0, 100);
        _customThemeGradientDirection = Math.Clamp(payload.CustomThemeGradientDirection, 0.0, 360.0);
        _customThemeGradientEnabled = payload.CustomThemeGradientEnabled;
        _customThemeGradientLeftColor = SanitizeColor(payload.CustomThemeGradientLeftColor, string.Empty);
        _customThemeGradientCenterColor = SanitizeColor(payload.CustomThemeGradientCenterColor, string.Empty);
        _customThemeGradientRightColor = SanitizeColor(payload.CustomThemeGradientRightColor, string.Empty);
        _customThemeAccent2Color = SanitizeColor(payload.CustomThemeAccent2Color, string.Empty);
        _customThemeSidebarColor = SanitizeColor(payload.CustomThemeSidebarColor, string.Empty);
        _customThemeSidebarBlend = double.IsFinite(payload.CustomThemeSidebarBlend)
            ? Math.Clamp(payload.CustomThemeSidebarBlend, 0.0, 100.0)
            : 65.0;
        _savedThemes = MergeSavedThemesList(_savedThemes, payload.SavedThemes);
    }

    private void UnionScalarPreferences(PreferencesPayload cloud)
    {
        _totalAppUsageSeconds = Math.Max(_totalAppUsageSeconds, SanitizeTotalAppUsageSeconds(cloud.TotalAppUsageSeconds));
        _savedThemes = MergeSavedThemesList(_savedThemes, cloud.SavedThemes);
    }

    private static List<SavedTheme> MergeSavedThemesList(IEnumerable<SavedTheme>? local, IEnumerable<SavedTheme>? cloud)
    {


        return NormalizeSavedThemes((local ?? []).Concat(cloud ?? []));
    }

    internal static bool IsPreferencesFileSizeWithinLimit(long length) =>
        length is >= 0 and <= MaxPreferencesJsonBytes;

    internal static List<SavedTheme> NormalizeSavedThemes(IEnumerable<SavedTheme>? themes)
    {
        var normalized = new List<SavedTheme>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var theme in themes ?? [])
        {
            if (normalized.Count >= MaxSavedThemeCount)
            {
                break;
            }

            if (theme is null)
            {
                continue;
            }

            var name = (theme.Name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (name.Length > MaxSavedThemeNameLength)
            {
                name = name[..MaxSavedThemeNameLength];
            }

            if (!names.Add(name))
            {
                continue;
            }

            normalized.Add(new SavedTheme
            {
                Name = name,
                Hue = Math.Clamp(theme.Hue, 0, 360),
                Saturation = Math.Clamp(theme.Saturation, 0, 100),
                GradientDirection = double.IsFinite(theme.GradientDirection)
                    ? Math.Clamp(theme.GradientDirection, 0.0, 360.0)
                    : 0.0,
                GradientEnabled = theme.GradientEnabled,
                AccentColor = SanitizeColor(theme.AccentColor, string.Empty),
                GradientLeftColor = SanitizeColor(theme.GradientLeftColor, string.Empty),
                GradientCenterColor = SanitizeColor(theme.GradientCenterColor, string.Empty),
                GradientRightColor = SanitizeColor(theme.GradientRightColor, string.Empty),
                Accent2Color = SanitizeColor(theme.Accent2Color, string.Empty),
                SidebarColor = SanitizeColor(theme.SidebarColor, string.Empty),
                SidebarBlend = double.IsFinite(theme.SidebarBlend)
                    ? Math.Clamp(theme.SidebarBlend, 0.0, 100.0)
                    : 65.0,
            });
        }

        return normalized;
    }

    private static List<SavedTheme> CloneSavedThemes(IEnumerable<SavedTheme>? themes) =>
        NormalizeSavedThemes(themes);

    private void ApplyLeaveOffMarks(IReadOnlyDictionary<string, int>? cloudMarks)
    {
        var local = LightNovelLeaveOff.ReadMap();
        var merged = LightNovelLeaveOff.Merge(local, cloudMarks);
        _lightNovelLeaveOffMarks = merged;
        if (!LightNovelLeaveOff.SameMarks(local, merged))
        {
            LightNovelLeaveOff.WriteMap(merged);
        }
    }

    private static Dictionary<string, int>? CopyLeaveOffMarks(Dictionary<string, int>? marks) =>
        marks is null ? null : new Dictionary<string, int>(marks, StringComparer.Ordinal);

    private static void DropLeaveOffIfPayloadTooLarge(PreferencesPayload payload)
    {
        if (payload.LightNovelLeaveOffMarks is not { Count: > 0 })
        {
            return;
        }

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaxPreferencesJsonBytes)
        {
            payload.LightNovelLeaveOffMarks = null;
        }
    }

    private void QuarantinePreferencesFile()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var corruptPath = _settingsPath + ".corrupt";
                File.Move(_settingsPath, corruptPath, overwrite: true);
                AppLogger.Warn("prefs", $"Moved corrupted settings file to {corruptPath}");
            }
        }
        catch
        {


        }
    }

    private static double SanitizeTotalAppUsageSeconds(double value)
    {
        return double.IsFinite(value) && value >= 0 ? value : 0;
    }

    private void ImportDisabledSources(IEnumerable<string>? sites)
    {
        foreach (var site in sites ?? [])
        {
            var normalized = NormalizeDisabledSourceTag(site);
            if (normalized is not null)
            {
                if (_disabledSources.Count >= MaxDisabledSourceCount && !_disabledSources.Contains(normalized))
                {
                    break;
                }

                _disabledSources.Add(normalized);
            }
        }
    }

    private static string? NormalizeDisabledSourceTag(string? site)
    {
        var normalized = SiteNameHelper.NormalizeLooseTag(site);
        if (string.IsNullOrWhiteSpace(normalized)
            || string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return normalized;
    }

    private bool NormalizeStartupWarmupPreferences(bool persistIfChanged)
    {
        if (!_enableFastStartup || !_enableExtendedSplashWarmup)
        {
            return false;
        }


        _enableFastStartup = false;
        if (persistIfChanged)
        {
            SaveCore(syncToCloud: true);
        }

        return true;
    }


    private static string SanitizeAccentColor(string? value)
    {
        var candidate = string.IsNullOrWhiteSpace(value) ? ThemeService.DefaultAccentHex : value.Trim();
        return AccentColorRegex.IsMatch(candidate) ? candidate : ThemeService.DefaultAccentHex;
    }

    private static string SanitizeColor(string? value, string defaultColor)
    {
        var candidate = string.IsNullOrWhiteSpace(value) ? defaultColor : value.Trim();
        return AccentColorRegex.IsMatch(candidate) ? candidate : defaultColor;
    }

    private static string SanitizeDiscordClientId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > 32)
        {
            return string.Empty;
        }

        foreach (var ch in trimmed)
        {
            if (!char.IsDigit(ch))
            {
                return string.Empty;
            }
        }

        return trimmed;
    }

    private static string SanitizeSourceId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "asurascans";
        }

        var candidate = value.Trim().ToLowerInvariant();
        return SourceIdRegex.IsMatch(candidate) ? candidate : "asurascans";
    }

    private static double ClampLightNovelFontSize(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, MinLightNovelFontSize, MaxLightNovelFontSize)
            : DefaultLightNovelFontSize;

    private static double ClampLightNovelLineWidth(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, MinLightNovelLineWidth, MaxLightNovelLineWidth)
            : DefaultLightNovelLineWidth;

    private static string NormalizeStoredNarratorVoice(PreferencesPayload payload)
    {
        var voice = LightNovelNarrator.NormalizeVoiceId(payload.LightNovelNarratorVoice);
        // Older releases used Bella as the untouched default; migrate that default while preserving other saved choices.
        return payload.LightNovelNarratorVoiceDefaultVersion < 1 && voice == "af_bella"
            ? DefaultLightNovelNarratorVoice
            : voice;
    }

    internal static double ClampLightNovelNarratorSpeed(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, MinLightNovelNarratorSpeed, MaxLightNovelNarratorSpeed)
            : DefaultLightNovelNarratorSpeed;

    internal static double ClampLightNovelNarratorParagraphPause(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, MinLightNovelNarratorParagraphPauseSeconds, MaxLightNovelNarratorParagraphPauseSeconds)
            : DefaultLightNovelNarratorParagraphPauseSeconds;

    internal static double ClampLightNovelNarratorVolume(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0, 1) : DefaultLightNovelNarratorVolume;

    internal static AppMediaMode ParseAppMediaMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return AppMediaMode.Manga;
        }

        var mode = value.Trim();
        if (mode.Equals("anime", StringComparison.OrdinalIgnoreCase))
        {
            return AppMediaMode.Anime;
        }

        if (mode.Equals("ln", StringComparison.OrdinalIgnoreCase)
            || mode.Equals("lightnovel", StringComparison.OrdinalIgnoreCase)
            || mode.Equals("light-novel", StringComparison.OrdinalIgnoreCase)
            || mode.Equals("light_novel", StringComparison.OrdinalIgnoreCase))
        {
            return AppMediaMode.LightNovel;
        }

        return AppMediaMode.Manga;
    }

    public static string FormatAppMediaMode(AppMediaMode mode) =>
        mode switch
        {
            AppMediaMode.Anime => "anime",
            AppMediaMode.LightNovel => "ln",
            _ => "manga",
        };

}

public class SavedTheme
{
    public string Name { get; set; } = string.Empty;
    public int Hue { get; set; }
    public int Saturation { get; set; }
    public double GradientDirection { get; set; }
    public bool GradientEnabled { get; set; }
    public string AccentColor { get; set; } = string.Empty;
    public string GradientLeftColor { get; set; } = string.Empty;
    public string GradientCenterColor { get; set; } = string.Empty;
    public string GradientRightColor { get; set; } = string.Empty;
    public string Accent2Color { get; set; } = string.Empty;
    public string SidebarColor { get; set; } = string.Empty;
    public double SidebarBlend { get; set; } = 65;
}
