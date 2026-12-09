using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;

public partial class SourcePickerWindow : Window
{
    private enum SourceFilter
    {
        All,
        Enabled,
        Disabled,
    }

    private readonly ObservableCollection<SourcePickerEntry> _allEntries = [];
    private readonly ObservableCollection<SourcePickerGroup> _groups = [];
    private readonly UserPreferencesService _prefs = UserPreferencesService.Instance;
    private readonly bool _allowAdult;
    private readonly bool _reduceMotion;
    private readonly Func<Task<IReadOnlyList<string>>>? _reloadSourcesAsync;
    private string _currentSite;
    private bool _isClosed;
    private SourceFilter _filter = SourceFilter.All;
    private string _searchQuery = string.Empty;

    public string? SelectedSiteTag { get; private set; }
    public bool SourcesChanged { get; private set; }

    public SourcePickerWindow(
        Window owner,
        string currentSite,
        IReadOnlyList<string> catalogSites,
        bool allowAdult,
        Func<Task<IReadOnlyList<string>>>? reloadSourcesAsync = null)
    {
        Owner = owner;
        _currentSite = currentSite;
        _allowAdult = allowAdult;
        _reduceMotion = _prefs.ReduceMotion;
        _reloadSourcesAsync = reloadSourcesAsync;
        InitializeComponent();

        if (_reloadSourcesAsync is null)
        {
            RefreshSourcesButton.Visibility = Visibility.Collapsed;
        }

        PopulateEntries(currentSite, catalogSites);
        BuildGroups();

        SourceGroups.ItemsSource = _groups;
        RefreshFilterView();


        _allEntries.FirstOrDefault(e => e.IsSelected)?.EnsureIconLoaded(_allowAdult);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = SourcesChanged;
                Close();
                e.Handled = true;
            }
        };

        Loaded += OnLoaded;
        Closed += (_, _) => _isClosed = true;
    }

    private void PopulateEntries(string currentSite, IReadOnlyList<string> catalogSites)
    {
        _allEntries.Clear();

        var ordered = new List<string> { "all" };
        var rest = catalogSites
            .Where(s => !string.Equals(s, "all", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (rest.Any(s => string.Equals(s, "community_pulse", StringComparison.OrdinalIgnoreCase)))
        {
            ordered.Add("community_pulse");
            rest.RemoveAll(s => string.Equals(s, "community_pulse", StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            ordered.Add("community_pulse");
        }

        if (rest.Any(s => string.Equals(s, "asurascans", StringComparison.OrdinalIgnoreCase)))
        {
            ordered.Add("asurascans");
            rest.RemoveAll(s => string.Equals(s, "asurascans", StringComparison.OrdinalIgnoreCase));
        }

        ordered.AddRange(rest
            .OrderBy(s => SiteNameHelper.FormatDisplayName(s), StringComparer.OrdinalIgnoreCase));

        var mediaMode = UserPreferencesService.Instance.AppMediaMode;
        foreach (var tag in ordered)
        {
            var isAll = string.Equals(tag, "all", StringComparison.OrdinalIgnoreCase);
            var isAdult = !isAll && SiteNameHelper.IsAdultSource(tag);
            _allEntries.Add(new SourcePickerEntry
            {
                Tag = tag,
                DisplayName = SiteNameHelper.FormatDisplayName(tag),
                IsSelected = string.Equals(tag, currentSite, StringComparison.OrdinalIgnoreCase),
                IsEnabled = isAll || _prefs.IsSourceEnabled(tag),
                CanToggle = !isAll && (_allowAdult || !isAdult || SiteNameHelper.IsLightNovelSite(tag)),
                IsAdult = isAdult,
                MediaMode = mediaMode,
            });
        }
    }

    private void OnCustomScrapersFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = AppDataPaths.EnsureCustomScrapersDirectory();
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.source_picker", "Failed to open custom scrapers directory", ex);
        }
    }

    private async void OnRefreshSourcesClick(object sender, RoutedEventArgs e)
    {
        if (_reloadSourcesAsync is null) return;
        try
        {
            RefreshSourcesButton.IsEnabled = false;
            var newCatalog = await _reloadSourcesAsync();
            if (newCatalog is { Count: > 0 })
            {
                SourcesChanged = true;
                PopulateEntries(_currentSite, newCatalog);
                RefreshFilterView();
                _allEntries.FirstOrDefault(entry => entry.IsSelected)?.EnsureIconLoaded(_allowAdult);
                _ = HydrateSourceIconsIncrementallyAsync();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.source_picker", "Failed to refresh sources", ex);
        }
        finally
        {
            RefreshSourcesButton.IsEnabled = true;
        }
    }

    private bool CanUpdateUi() => !_isClosed && IsLoaded;

    private async Task HydrateSourceIconsIncrementallyAsync()
    {
        const int batchSize = 8;
        var pending = _allEntries.Where(static e => !e.IsIconResolved).ToList();
        for (var i = 0; i < pending.Count; i += batchSize)
        {
            if (!CanUpdateUi())
            {
                return;
            }

            for (var j = i; j < Math.Min(i + batchSize, pending.Count); j++)
            {
                pending[j].EnsureIconLoaded(_allowAdult);
            }

            await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Background);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        _ = HydrateSourceIconsIncrementallyAsync();


        SearchBox?.Focus();
        SearchBox?.SelectAll();

        if (_reduceMotion)
        {
            SetPickerEntranceFinalState();
            return;
        }

        if (TryFindResource("PickerEntrance") is Storyboard entrance)
        {
            entrance.Begin(this);
        }
        else
        {
            SetPickerEntranceFinalState();
        }
    }

    private void SetPickerEntranceFinalState()
    {
        DialogRoot.BeginAnimation(UIElement.OpacityProperty, null);
        if (DialogRoot.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
        }

        DialogRoot.Opacity = 1;
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _searchQuery = (SearchBox.Text ?? string.Empty).Trim();
        if (SearchClearButton is not null)
        {
            SearchClearButton.Visibility = string.IsNullOrEmpty(_searchQuery) ? Visibility.Collapsed : Visibility.Visible;
        }
        RefreshFilterView();
    }

    private void OnSearchClearClick(object sender, RoutedEventArgs e)
    {
        if (SearchBox is not null)
        {
            SearchBox.Text = string.Empty;
            SearchBox.Focus();
        }
    }

    private void OnFilterChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton chip)
        {
            return;
        }

        if (chip.IsChecked != true)
        {
            chip.IsChecked = true;
            return;
        }

        FilterAllChip.IsChecked = ReferenceEquals(chip, FilterAllChip);
        FilterEnabledChip.IsChecked = ReferenceEquals(chip, FilterEnabledChip);
        FilterDisabledChip.IsChecked = ReferenceEquals(chip, FilterDisabledChip);

        _filter = chip switch
        {
            _ when ReferenceEquals(chip, FilterEnabledChip) => SourceFilter.Enabled,
            _ when ReferenceEquals(chip, FilterDisabledChip) => SourceFilter.Disabled,
            _ => SourceFilter.All,
        };

        RefreshFilterView();
    }

    private void BuildGroups()
    {
        _groups.Clear();
        _groups.Add(new SourcePickerGroup("general", "General"));
        _groups.Add(new SourcePickerGroup("manga", "Manga"));
        _groups.Add(new SourcePickerGroup("lightnovel", "Light novels"));
        _groups.Add(new SourcePickerGroup("anime", "Anime"));
        _groups.Add(new SourcePickerGroup("adult", "Adult 18+"));
    }

    internal static string GroupKeyForTag(string tag, bool isAdult)
    {
        if (SiteNameHelper.IsLightNovelSite(tag))
        {
            return "lightnovel";
        }

        if (isAdult)
        {
            return "adult";
        }

        return SiteNameHelper.IsAnimeSite(tag) ? "anime" : "manga";
    }

    private static string GroupFor(SourcePickerEntry entry)
    {
        if (string.Equals(entry.Tag, "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Tag, "community_pulse", StringComparison.OrdinalIgnoreCase))
        {
            return "general";
        }

        return GroupKeyForTag(entry.Tag, entry.IsAdult);
    }

    private bool MatchesFilter(SourcePickerEntry entry)
    {
        if (_filter == SourceFilter.Enabled && !entry.IsEnabled)
        {
            return false;
        }

        if (_filter == SourceFilter.Disabled && (entry.IsEnabled || !entry.CanToggle))
        {
            return false;
        }

        if (_searchQuery.Length > 0
            && !entry.DisplayName.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase)
            && !entry.Tag.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private void RefreshFilterView()
    {
        foreach (var group in _groups)
        {
            group.Entries.Clear();
        }

        foreach (var entry in _allEntries)
        {
            if (!MatchesFilter(entry))
            {
                continue;
            }

            _groups.FirstOrDefault(g => g.Key == GroupFor(entry))?.Entries.Add(entry);
        }

        foreach (var group in _groups)
        {
            group.RefreshVisibility();
        }

        EmptySearchText.Visibility = _groups.All(g => g.Entries.Count == 0)
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateSummaryText();
    }

    private void UpdateSummaryText()
    {
        var total = 0;
        var enabled = 0;
        foreach (var entry in _allEntries)
        {
            if (!entry.CanToggle)
            {
                continue;
            }

            total++;
            if (entry.IsEnabled)
            {
                enabled++;
            }
        }

        SourceCountText.Text = $"{enabled} of {total} sources enabled";
    }

    private void OnSourceTileClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SourcePickerEntry entry })
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && IsWithinSourceToggle(source))
        {
            return;
        }

        SelectSource(entry);
    }

    private void OnSourceTileKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)
            || sender is not FrameworkElement { DataContext: SourcePickerEntry entry })
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && IsWithinSourceToggle(source))
        {
            return;
        }

        SelectSource(entry);
        e.Handled = true;
    }

    private void SelectSource(SourcePickerEntry entry)
    {
        if (_isClosed)
        {
            return;
        }

        if (!entry.IsEnabled)
        {
            if (entry.CanToggle)
            {

                entry.IsEnabled = true;
                _prefs.SetSourceEnabled(entry.Tag, true);
                SourcesChanged = true;
                UpdateSummaryText();

                if (_filter != SourceFilter.All)
                {
                    RefreshFilterView();
                }
            }
            else
            {
                return;
            }
        }

        foreach (var item in _allEntries)
        {
            item.IsSelected = string.Equals(item.Tag, entry.Tag, StringComparison.OrdinalIgnoreCase);
        }

        SelectedSiteTag = entry.Tag;
        DialogResult = true;
        Close();
    }

    private void OnSourceToggleClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not ToggleButton toggle
            || toggle.DataContext is not SourcePickerEntry entry
            || !entry.CanToggle)
        {
            return;
        }

        var enabled = toggle.IsChecked == true;
        entry.IsEnabled = enabled;
        _prefs.SetSourceEnabled(entry.Tag, enabled);
        SourcesChanged = true;
        UpdateSummaryText();

        if (_filter != SourceFilter.All)
        {
            RefreshFilterView();
        }
    }

    private void OnEnableAllClick(object sender, RoutedEventArgs e)
    {
        ApplyBulkEnabled(true);
    }

    private void OnDisableAllClick(object sender, RoutedEventArgs e)
    {
        ApplyBulkEnabled(false);
    }

    private void ApplyBulkEnabled(bool enabled)
    {
        var tags = _allEntries.Where(e => e.CanToggle).Select(e => e.Tag).ToList();
        _prefs.SetAllSourcesEnabled(tags, enabled);
        SourcesChanged = true;

        foreach (var entry in _allEntries.Where(e => e.CanToggle))
        {
            entry.IsEnabled = enabled;
        }

        RefreshFilterView();
    }

    private void OnDoneClick(object sender, RoutedEventArgs e)
    {
        DialogResult = SourcesChanged;
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        DialogResult = SourcesChanged;
        Close();
    }

    private static bool IsWithinSourceToggle(DependencyObject source)
    {
        return WindowDragHelper.IsInsideMatch(source, static current => current is ToggleButton);
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left
            || (e.OriginalSource is DependencyObject source && WindowDragHelper.IsInsideInputAwareControl(source)))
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
}

internal sealed class SourcePickerEntry : INotifyPropertyChanged
{
    private bool _isSelected;
    private bool _isEnabled = true;
    private ImageSource? _icon;
    private bool _iconResolved;

    internal bool IsIconResolved => _iconResolved;

    public required string Tag { get; init; }
    public required string DisplayName { get; init; }

    public ImageSource? Icon
    {
        get => _icon;
        private set
        {
            if (ReferenceEquals(_icon, value))
            {
                return;
            }

            _icon = value;
            OnPropertyChanged();
        }
    }
    public bool CanToggle { get; init; } = true;
    public bool IsAdult { get; init; }
    public string ToggleAccessibleName => CanToggle
        ? $"Enable or disable {DisplayName}"
        : $"{DisplayName} is always enabled";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value)
            {
                return;
            }

            _isEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TileOpacity));
        }
    }

    public double TileOpacity => IsEnabled ? 1.0 : 0.45;
    public Visibility AdultBadgeVisibility => IsAdult ? Visibility.Visible : Visibility.Collapsed;
    public Nf10.Core.Models.AppMediaMode MediaMode { get; init; } = Nf10.Core.Models.AppMediaMode.Manga;

    public string DescriptionToolTip
    {
        get
        {
            if (string.Equals(Tag, "community_pulse", StringComparison.OrdinalIgnoreCase))
            {
                return MediaMode switch
                {
                    Nf10.Core.Models.AppMediaMode.Anime => "Shows popular anime that other viewers are actively watching and bookmarking right now.",
                    Nf10.Core.Models.AppMediaMode.LightNovel => "Shows popular light novels that other readers are actively reading and bookmarking right now.",
                    _ => "Shows popular manga and manhwa that other readers are actively reading and bookmarking right now.",
                };
            }

            if (string.Equals(Tag, "all", StringComparison.OrdinalIgnoreCase))
            {
                return MediaMode switch
                {
                    Nf10.Core.Models.AppMediaMode.Anime => "Browse anime across all enabled sources in one combined feed.",
                    Nf10.Core.Models.AppMediaMode.LightNovel => "Browse light novels across all enabled sources in one combined feed.",
                    _ => "Browse manga across all enabled sources in one combined feed.",
                };
            }

            return MediaMode switch
            {
                Nf10.Core.Models.AppMediaMode.Anime => $"Watch anime from {DisplayName}.",
                Nf10.Core.Models.AppMediaMode.LightNovel => $"Read light novels from {DisplayName}.",
                _ => $"Read manga from {DisplayName}.",
            };
        }
    }

    public void EnsureIconLoaded(bool allowAdult)
    {
        if (_iconResolved)
        {
            return;
        }

        _iconResolved = true;
        Icon = SourceIconService.GetIcon(Tag, allowAdult);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

internal sealed class SourcePickerGroup : INotifyPropertyChanged
{
    private bool _isExpanded = true;
    private Visibility _visibility = Visibility.Visible;

    public SourcePickerGroup(string key, string title)
    {
        Key = key;
        Title = title;
        Entries = new ObservableCollection<SourcePickerEntry>();
        Entries.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CountText));
            OnPropertyChanged(nameof(ToggleAccessibleName));
        };
    }

    public string Key { get; }
    public string Title { get; }
    public ObservableCollection<SourcePickerEntry> Entries { get; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value)
            {
                return;
            }

            _isExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ToggleAccessibleName));
        }
    }

    public Visibility Visibility
    {
        get => _visibility;
        private set
        {
            if (_visibility == value)
            {
                return;
            }

            _visibility = value;
            OnPropertyChanged();
        }
    }

    public string CountText => Entries.Count.ToString();

    public string ToggleAccessibleName =>
        $"{Title} section, {Entries.Count} sources, {(IsExpanded ? "expanded" : "collapsed")}";

    public void RefreshVisibility()
    {
        Visibility = Entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
