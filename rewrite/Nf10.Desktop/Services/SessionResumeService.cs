using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;

public sealed class SessionResumeService
{
    public sealed class SessionState
    {
        public string CurrentSite { get; set; } = SiteNameHelper.GetDefaultSite();
        public string ViewMode { get; set; } = "home";
        public string SearchQuery { get; set; } = string.Empty;
        public bool IsSearchModeActive { get; set; }
        public bool SearchAllSourcesEnabled { get; set; } = true;
        public string SearchSourceFilter { get; set; } = "all";
        public double LatestScrollOffset { get; set; }
        public double PopularScrollOffset { get; set; }
        public double BookmarkScrollOffset { get; set; }
        public double SeriesChapterScrollOffset { get; set; }
        public string? ActiveSeriesSite { get; set; }
        public string? ActiveSeriesId { get; set; }
        public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
    }

    private const int MaxStateFileBytes = 64 * 1024;
    private const int MaxSearchQueryLength = 256;
    private const int MaxSearchSourceFilterLength = 64;
    private const int MaxSeriesIdLength = 1_024;

    private static readonly TimeSpan MaxSavedAtSkew = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    private static readonly Lazy<SessionResumeService> _instance = new(() => new SessionResumeService());
    public static SessionResumeService Instance => _instance.Value;

    private readonly object _gate = new();
    private readonly string _statePath;

    private SessionResumeService()
    {
        _statePath = Path.Combine(
            AppDataPaths.LocalApplicationData,
            "NF10",
            "session_state.json");
    }

    public SessionState? LoadState(TimeSpan? maxAge = null)
    {
        lock (_gate)
        {
            try
            {
                PromoteValidTempNoLock();

                if (!File.Exists(_statePath))
                {
                    return null;
                }

                var info = new FileInfo(_statePath);
                if (info.Length <= 0 || info.Length > MaxStateFileBytes)
                {
                    DeleteCorruptStateNoLock();
                    return null;
                }

                if (!BoundedFileReader.TryReadUtf8Text(_statePath, MaxStateFileBytes, out var json))
                {
                    return null;
                }

                var payload = JsonSerializer.Deserialize<SessionState>(json, JsonOptions);
                if (payload is null)
                {
                    DeleteCorruptStateNoLock();
                    return null;
                }

                var normalized = Normalize(payload);
                var ageLimit = maxAge ?? TimeSpan.FromDays(14);
                if (DateTime.UtcNow - normalized.SavedAtUtc > ageLimit)
                {

                    try
                    {
                        if (File.Exists(_statePath))
                        {
                            File.Delete(_statePath);
                        }
                    }
                    catch
                    {

                    }

                    return null;
                }

                return normalized;
            }
            catch (JsonException ex)
            {
                AppLogger.Warn("session.resume", $"Failed to load session state: {ex.Message}");
                DeleteCorruptStateNoLock();
                return null;
            }
            catch (IOException ex)
            {
                AppLogger.Warn("session.resume", $"Session state is temporarily unavailable: {ex.Message}");
                return null;
            }
            catch (UnauthorizedAccessException ex)
            {
                AppLogger.Warn("session.resume", $"Access to session state was denied: {ex.Message}");
                return null;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("session.resume", $"Failed to load session state without changing it: {ex.Message}");
                return null;
            }
        }
    }

    public void SaveState(SessionState state)
    {
        lock (_gate)
        {
            try
            {
                var normalized = Normalize(state);
                normalized.SavedAtUtc = DateTime.UtcNow;

                AtomicFileWriter.WriteJsonAtomic(_statePath, normalized, JsonOptions, createBackup: false);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("session.resume", $"Failed to save session state: {ex.Message}");
            }
        }
    }


    public Task<SessionState?> LoadStateAsync(TimeSpan? maxAge = null)
    {
        return Task.Run(() => LoadState(maxAge));
    }

    public Task SaveStateAsync(SessionState state)
    {
        return Task.Run(() => SaveState(state));
    }

    public void Clear()
    {
        lock (_gate)
        {
            try
            {


                DeletePersistedStateNoLock();


                AtomicFileWriter.DeleteTransientFiles(_statePath);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("session.resume", $"Failed to clear session state: {ex.Message}");
            }
        }
    }

    private void DeletePersistedStateNoLock()
    {
        foreach (var path in new[] { _statePath, _statePath + ".bak", _statePath + ".corrupt" })
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {


            }
        }
    }

    private void DeleteCorruptStateNoLock()
    {
        if (!File.Exists(_statePath))
        {
            return;
        }
        try
        {
            var corruptPath = _statePath + ".corrupt";
            if (File.Exists(corruptPath))
            {
                try { File.Delete(corruptPath); } catch { }
            }
            File.Move(_statePath, corruptPath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("session.resume", $"Failed to preserve corrupt session state as .corrupt, falling back to delete: {ex.Message}");
            try { File.Delete(_statePath); } catch { }
        }
    }

    private void PromoteValidTempNoLock()
    {
        try
        {
            PromoteAtomicStagingFiles(_statePath);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("session.resume", $"Failed to promote session state temp file: {ex.Message}");
            DeleteInvalidTempNoLock();
        }
    }

    private void DeleteInvalidTempNoLock()
    {
        foreach (var tempPath in GetAtomicStagingFiles(_statePath))
        {
            try
            {
                if (!TryReadValidStateFile(tempPath, out _))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("session.resume", $"Failed to delete invalid session state temp file: {ex.Message}");
            }
        }
    }

    internal static void PromoteValidStagingFiles(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            PromoteAtomicStagingFiles(path);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("session.resume", $"Failed to promote session state staging file: {ex.Message}");
        }
    }

    private static void PromoteAtomicStagingFiles(string path)
    {
        var candidates = GetAtomicStagingFiles(path);
        if (candidates.Count == 0)
        {
            return;
        }

        var primaryIsValid = File.Exists(path) && TryReadValidStateFile(path, out _);
        if (!primaryIsValid)
        {
            var newestValid = candidates
                .Where(candidate => TryReadValidStateFile(candidate, out _))
                .OrderByDescending(static candidate => File.GetLastWriteTimeUtc(candidate))
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(newestValid))
            {
                File.Move(newestValid, path, overwrite: true);
            }
        }

        foreach (var candidate in candidates)
        {
            try { if (File.Exists(candidate)) File.Delete(candidate); }
            catch { }
        }
    }

    internal static List<string> GetAtomicStagingFiles(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            var fileName = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(directory)
                || string.IsNullOrWhiteSpace(fileName)
                || !Directory.Exists(directory))
            {
                return [];
            }

            var exactLegacyTemp = fileName + ".tmp";
            var uniqueTempPrefix = exactLegacyTemp + ".";
            return Directory.EnumerateFiles(directory, fileName + ".tmp*", SearchOption.TopDirectoryOnly)
                .Where(candidate =>
                {
                    var candidateName = Path.GetFileName(candidate);
                    return string.Equals(candidateName, exactLegacyTemp, StringComparison.OrdinalIgnoreCase)
                        || candidateName.StartsWith(uniqueTempPrefix, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static bool TryReadValidStateFile(string filePath, out SessionState? state)
    {
        state = null;
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length <= 0 || info.Length > MaxStateFileBytes)
            {
                return false;
            }

            if (!BoundedFileReader.TryReadUtf8Text(filePath, MaxStateFileBytes, out var json))
            {
                return false;
            }

            state = JsonSerializer.Deserialize<SessionState>(json, JsonOptions);
            return state is not null;
        }
        catch
        {
            state = null;
            return false;
        }
    }

    private static SessionState Normalize(SessionState state)
    {
        var site = (state.CurrentSite ?? string.Empty).Trim().ToLowerInvariant();
        var view = (state.ViewMode ?? string.Empty).Trim().ToLowerInvariant();

        site = SiteNameHelper.NormalizeSupportedSite(site);

        if (view is not ("home" or "bookmarks" or "history" or "series" or "insights"))
        {
            view = "home";
        }

        var searchQuery = (state.SearchQuery ?? string.Empty).Trim();
        if (searchQuery.Length > MaxSearchQueryLength)
        {
            searchQuery = searchQuery[..MaxSearchQueryLength];
        }

        var isSearchModeActive = state.IsSearchModeActive && !string.IsNullOrWhiteSpace(searchQuery);
        if (isSearchModeActive && !string.Equals(view, "home", StringComparison.OrdinalIgnoreCase))
        {
            isSearchModeActive = false;
        }

        var searchSourceFilter = string.IsNullOrWhiteSpace(state.SearchSourceFilter)
            ? "all"
            : state.SearchSourceFilter.Trim().ToLowerInvariant();
        if (searchSourceFilter.Length > MaxSearchSourceFilterLength)
        {
            searchSourceFilter = searchSourceFilter[..MaxSearchSourceFilterLength];
        }

        if (!string.Equals(searchSourceFilter, "all", StringComparison.OrdinalIgnoreCase)
            && !SiteNameHelper.IsBrowsableSite(searchSourceFilter))
        {
            searchSourceFilter = "all";
        }

        var activeSeriesSite = TryNormalizeResumableSeriesSite(state.ActiveSeriesSite);
        var activeSeriesId = string.IsNullOrWhiteSpace(state.ActiveSeriesId)
            ? null
            : state.ActiveSeriesId.Trim();
        if (activeSeriesId is { Length: > MaxSeriesIdLength })
        {
            activeSeriesId = activeSeriesId[..MaxSeriesIdLength];
        }

        if (string.IsNullOrWhiteSpace(activeSeriesSite) || string.IsNullOrWhiteSpace(activeSeriesId))
        {
            activeSeriesSite = null;
            activeSeriesId = null;
            if (string.Equals(view, "series", StringComparison.OrdinalIgnoreCase))
            {
                view = "home";
            }
        }

        var savedAtUtc = state.SavedAtUtc == default ? DateTime.UtcNow : state.SavedAtUtc;
        if (savedAtUtc > DateTime.UtcNow.Add(MaxSavedAtSkew))
        {
            savedAtUtc = DateTime.UtcNow;
        }

        return new SessionState
        {
            CurrentSite = site,
            ViewMode = view,
            SearchQuery = searchQuery,
            IsSearchModeActive = isSearchModeActive,
            SearchAllSourcesEnabled = state.SearchAllSourcesEnabled,
            SearchSourceFilter = searchSourceFilter,
            LatestScrollOffset = ScrollRestoreHelper.SanitizeScrollOffset(state.LatestScrollOffset),
            PopularScrollOffset = ScrollRestoreHelper.SanitizeScrollOffset(state.PopularScrollOffset),
            BookmarkScrollOffset = ScrollRestoreHelper.SanitizeScrollOffset(state.BookmarkScrollOffset),
            SeriesChapterScrollOffset = ScrollRestoreHelper.SanitizeScrollOffset(state.SeriesChapterScrollOffset),
            ActiveSeriesSite = activeSeriesSite,
            ActiveSeriesId = activeSeriesId,
            SavedAtUtc = savedAtUtc,
        };
    }

    private static string? TryNormalizeResumableSeriesSite(string? rawSite)
    {
        if (!SiteNameHelper.TryNormalizeSite(rawSite, out var site)
            || string.Equals(site, "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(site, "community_pulse", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return site;
    }

}
