using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;

public sealed class ReadingAnalyticsService
{
    public sealed class InsightBar
    {
        public string Label { get; init; } = string.Empty;
        public double Hours { get; init; }
    }

    public sealed class TopMangaEntry
    {
        public string Site { get; init; } = string.Empty;
        public string MangaId { get; init; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string CoverUrl { get; set; } = string.Empty;
        public double TotalHours { get; init; }
        public int ChaptersRead { get; init; }
    }

    public sealed class ReadingInsightsSummary
    {
        public int ChapterCount { get; init; }
        public int SessionCount { get; init; }
        public int ActiveDaysLast30 { get; init; }
        public int CurrentStreakDays { get; init; }
        public int LongestStreakDays { get; init; }
        public double ConsistencyPercent { get; init; }
        public bool HasAccurateSample => ChapterCount >= 30;
        public double AverageChapterMinutes { get; init; }
        public double WeeklyTotalHours { get; init; }
        public double MonthlyTotalHours { get; init; }
        public string PeakDayLabel { get; init; } = "N/A";
        public string PeakHourLabel { get; init; } = "N/A";
        public IReadOnlyList<InsightBar> DayOfWeekBars { get; init; } = [];
        public IReadOnlyList<InsightBar> PeakHourBars { get; init; } = [];
        public IReadOnlyList<TopMangaEntry> TopManga { get; init; } = [];
        public int TotalChapters { get; init; }
        public double LifetimeHours { get; init; }
        public string PreferredSource { get; init; } = "-";
        public string LongestSessionLabel { get; init; } = "-";
    }

    private sealed class ReadingAnalyticsPayload
    {
        public List<ReadingSessionEntry> Sessions { get; set; } = [];
        public List<string> HiddenSeries { get; set; } = [];
    }

    private sealed class ReadingSessionEntry
    {
        public string Site { get; set; } = string.Empty;
        public string MangaId { get; set; } = string.Empty;
        public string ChapterId { get; set; } = string.Empty;
        public string ChapterName { get; set; } = string.Empty;
        public DateTime StartUtc { get; set; }
        public DateTime EndUtc { get; set; }
        public double DurationSeconds { get; set; }
        public string MangaTitle { get; set; } = string.Empty;
        public string MangaCoverUrl { get; set; } = string.Empty;
    }

    private sealed class ActiveSession
    {
        public string Site { get; init; } = string.Empty;
        public string MangaId { get; init; } = string.Empty;
        public string ChapterId { get; init; } = string.Empty;
        public string ChapterName { get; init; } = string.Empty;
        public DateTime StartUtc { get; init; }
        public string MangaTitle { get; init; } = string.Empty;
        public string MangaCoverUrl { get; init; } = string.Empty;
        public string? OwnerUserId { get; init; }
    }

    private static readonly Lazy<ReadingAnalyticsService> _instance = new(() => new ReadingAnalyticsService());
    public static ReadingAnalyticsService Instance => _instance.Value;

    private readonly object _gate = new();
    private string _path;
    private readonly List<ReadingSessionEntry> _sessions = [];
    private readonly Dictionary<Guid, ActiveSession> _activeSessions = [];
    private readonly HashSet<string> _hiddenSeries = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _persistRetryTimer;
    private bool _persistDirty;
    private CancellationTokenSource _cloudSyncCts = new();
    private long _cloudSyncEpoch;
    private string? _cloudUserId;
    private const double MinValidSessionSeconds = 0.001;
    private const double MaxValidSessionSeconds = 3 * 60 * 60;
    private const double MaxAnalyticsSessionSeconds = 75 * 60;
    private const int MaxAnalyticsFileBytes = 16 * 1024 * 1024;
    private const int MaxActiveSessions = 8;
    private const int MaxStoredSessions = 20_000;
    private const int MaxHiddenSeriesEntries = 2_000;
    private const int MaxSiteLength = 96;
    private const int MaxMangaIdLength = 1_024;
    private const int MaxChapterIdLength = 1_024;
    private const int MaxChapterNameLength = 512;
    private const int MaxTitleLength = 512;
    private const int MaxCoverUrlLength = 2_048;
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private ReadingAnalyticsService()
    {
        _cloudUserId = SupabaseApiService.Instance.CurrentUserId;
        _path = ResolveAnalyticsPath(_cloudUserId);
        MigrateLegacyAnonymousStoreIfNeeded();
        Load();
        SupabaseApiService.Instance.AuthStateChanged += OnAuthStateChanged;
        OfflineSessionPolicy.LocalOnlyModeChanged += OnLocalOnlyModeChanged;

        AppDomain.CurrentDomain.ProcessExit += (s, e) => ShutdownActiveSessions();
        if (System.Windows.Application.Current is { } app)
        {
            if (app.Dispatcher.CheckAccess())
            {
                app.SessionEnding += (s, e) => ShutdownActiveSessions();
            }
            else
            {
                try
                {
                    app.Dispatcher.BeginInvoke(() =>
                    {
                        try { app.SessionEnding += (s, e) => ShutdownActiveSessions(); }
                        catch { }
                    });
                }
                catch { }
            }
        }
    }

    private void OnAuthStateChanged(bool isLoggedIn)
    {
        var currentUserId = isLoggedIn ? SupabaseApiService.Instance.CurrentUserId : null;
        CancellationTokenSource? previous = null;
        lock (_gate)
        {
            if (string.Equals(_cloudUserId, currentUserId, StringComparison.Ordinal))
            {
                return;
            }

            var boundaryUtc = DateTime.UtcNow;
            var sessionsToResume = _activeSessions.ToDictionary(
                static pair => pair.Key,
                static pair => pair.Value);
            foreach (var active in sessionsToResume.Values)
            {
                CommitActiveSessionNoLock(active, boundaryUtc);
            }


            _cloudUserId = currentUserId;
            _activeSessions.Clear();
            _sessions.Clear();
            _hiddenSeries.Clear();
            _path = ResolveAnalyticsPath(currentUserId);
            LoadNoLock();
            foreach (var pair in sessionsToResume)
            {
                var previousSession = pair.Value;
                if (!string.Equals(previousSession.OwnerUserId, currentUserId, StringComparison.Ordinal))
                {
                    continue;
                }

                _activeSessions[pair.Key] = new ActiveSession
                {
                    Site = previousSession.Site,
                    MangaId = previousSession.MangaId,
                    ChapterId = previousSession.ChapterId,
                    ChapterName = previousSession.ChapterName,
                    StartUtc = boundaryUtc,
                    MangaTitle = previousSession.MangaTitle,
                    MangaCoverUrl = previousSession.MangaCoverUrl,
                    OwnerUserId = currentUserId,
                };
            }
            Interlocked.Increment(ref _cloudSyncEpoch);
            previous = _cloudSyncCts;
            _cloudSyncCts = new CancellationTokenSource();
        }

        try { previous?.Cancel(); }
        finally { previous?.Dispose(); }
    }

    private void OnLocalOnlyModeChanged(bool enabled)
    {
        if (enabled)
        {
            InvalidateCloudSyncWork();
        }
    }

    private void ShutdownActiveSessions()
    {
        lock (_gate)
        {
            var nowUtc = DateTime.UtcNow;
            foreach (var active in _activeSessions.Values)
            {
                CommitActiveSessionNoLock(active, nowUtc);
            }
            _activeSessions.Clear();
            if (_persistDirty)
            {
                SaveNoLock();
            }

            try { _persistRetryTimer?.Dispose(); } catch { }
            _persistRetryTimer = null;
        }
    }

    public void HideSeriesFromInsights(string site, string mangaId)
    {
        var key = CreateSeriesKey(site, mangaId);
        if (key is null) return;
        lock (_gate)
        {
            if (_hiddenSeries.Count < MaxHiddenSeriesEntries && _hiddenSeries.Add(key))
            {
                SaveNoLock();
            }
        }
    }

    public void UnhideSeriesFromInsights(string site, string mangaId)
    {
        var key = CreateSeriesKey(site, mangaId);
        if (key is null) return;
        lock (_gate)
        {
            if (_hiddenSeries.Remove(key))
            {
                SaveNoLock();
            }
        }
    }

    public bool IsSeriesHiddenFromInsights(string site, string mangaId)
    {
        var key = CreateSeriesKey(site, mangaId);
        if (key is null) return false;
        lock (_gate)
        {
            return _hiddenSeries.Contains(key);
        }
    }

    public IReadOnlyList<string> GetHiddenSeriesKeys()
    {
        lock (_gate)
        {
            return _hiddenSeries.ToList();
        }
    }

    public Guid BeginChapterSession(string site, string mangaId, string chapterId, string chapterName, string mangaTitle = "", string mangaCoverUrl = "")
    {
        var normalizedSite = NormalizeRequired(site, MaxSiteLength);
        var normalizedMangaId = NormalizeRequired(mangaId, MaxMangaIdLength);
        var normalizedChapterId = NormalizeRequired(chapterId, MaxChapterIdLength);
        if (normalizedSite is null || normalizedMangaId is null || normalizedChapterId is null)
        {
            return Guid.Empty;
        }

        var token = Guid.NewGuid();
        lock (_gate)
        {
            var nowUtc = DateTime.UtcNow;
            var active = new ActiveSession
            {
                Site = normalizedSite.ToLowerInvariant(),
                MangaId = normalizedMangaId,
                ChapterId = normalizedChapterId,
                ChapterName = NormalizeOptional(chapterName, MaxChapterNameLength),
                StartUtc = nowUtc,
                MangaTitle = NormalizeOptional(mangaTitle, MaxTitleLength),
                MangaCoverUrl = NormalizeOptional(mangaCoverUrl, MaxCoverUrlLength),
                OwnerUserId = _cloudUserId,
            };
            FinalizeStaleActiveSessionsNoLock(nowUtc);
            FinalizeDuplicateChapterSessionsNoLock(active.Site, active.MangaId, active.ChapterId, nowUtc);
            EnforceActiveSessionCapNoLock(nowUtc);
            _activeSessions[token] = active;
        }

        return token;
    }

    public void EndChapterSession(Guid token)
    {
        if (token == Guid.Empty)
        {
            return;
        }

        ActiveSession? active;
        lock (_gate)
        {
            if (!_activeSessions.TryGetValue(token, out active))
            {
                return;
            }

            _activeSessions.Remove(token);
            CommitActiveSessionNoLock(active, DateTime.UtcNow);
        }
    }

    public void ClearAllData()
    {
        InvalidateCloudSyncWork();
        lock (_gate)
        {


            _activeSessions.Clear();
            _sessions.Clear();
            _hiddenSeries.Clear();
            DeleteAllAnalyticsArtifacts();
        }
    }


    private static bool SessionMatchesMode(string? site, bool? animeSitesOnly, Nf10.Core.Models.AppMediaMode? mediaMode)
    {
        if (mediaMode is Nf10.Core.Models.AppMediaMode mode)
        {
            return SiteNameHelper.SiteBelongsToMode(site, mode);
        }

        if (animeSitesOnly is null)
        {
            return true;
        }

        var isAnime = SiteNameHelper.IsAnimeSite(site);
        return animeSitesOnly.Value ? isAnime : !isAnime;
    }

    public ReadingInsightsSummary BuildSummary(
        Func<string, string, (string Title, string CoverUrl)>? metadataLookup = null,
        bool? animeSitesOnly = null,
        Nf10.Core.Models.AppMediaMode? mediaMode = null)
    {
        List<ReadingSessionEntry> snapshot;
        lock (_gate)
        {
            snapshot = _sessions
                .Where(IsValidSession)
                .Where(s => !IsHiddenNoLock(s.Site, s.MangaId))
                .Where(s => SessionMatchesMode(s.Site, animeSitesOnly, mediaMode))
                .ToList();

            var nowUtc = DateTime.UtcNow;
            foreach (var active in _activeSessions.Values)
            {
                if (!string.Equals(active.OwnerUserId, _cloudUserId, StringComparison.Ordinal))
                {
                    continue;
                }

                var durationSeconds = (nowUtc - active.StartUtc).TotalSeconds;
                if (durationSeconds < MinValidSessionSeconds || durationSeconds > MaxValidSessionSeconds)
                {
                    continue;
                }

                var inProgress = new ReadingSessionEntry
                {
                    Site = active.Site,
                    MangaId = active.MangaId,
                    ChapterId = active.ChapterId,
                    ChapterName = active.ChapterName,
                    StartUtc = active.StartUtc,
                    EndUtc = nowUtc,
                    DurationSeconds = durationSeconds,
                    MangaTitle = active.MangaTitle,
                    MangaCoverUrl = active.MangaCoverUrl,
                };
                if (!IsHiddenNoLock(inProgress.Site, inProgress.MangaId)
                    && SessionMatchesMode(inProgress.Site, animeSitesOnly, mediaMode))
                {
                    snapshot.Add(inProgress);
                }
            }
        }

        if (snapshot.Count == 0)
        {
            var empty = new ReadingInsightsSummary
            {
                DayOfWeekBars = BuildEmptyDayOfWeekBars(),
                PeakHourBars = [],
                TopManga = [],
            };
            return MergeCloudStreak(empty);
        }

        var nowLocal = DateTime.Now;
        var weeklyCutoff = nowLocal.AddDays(-7);


        var monthlyCutoff = nowLocal.Date.AddDays(-29);

        var dayTotals = new Dictionary<DayOfWeek, double>();
        foreach (var day in Enum.GetValues<DayOfWeek>())
        {
            dayTotals[day] = 0;
        }

        var hourTotals = new Dictionary<int, double>();
        for (var hour = 0; hour < 24; hour++)
        {
            hourTotals[hour] = 0;
        }

        double weeklyTotalHours = 0;
        double monthlyTotalHours = 0;
        var chapterKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var chapterDurationTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var monthlyActiveDays = new HashSet<DateTime>();
        var allActiveDays = new HashSet<DateTime>();

        foreach (var session in snapshot)
        {
            var localStart = session.StartUtc.ToLocalTime();
            var normalizedSeconds = NormalizeSessionSeconds(session.DurationSeconds);
            var localEnd = localStart.AddSeconds(normalizedSeconds);
            if (localEnd <= localStart)
            {
                continue;
            }

            var chapterKey = $"{session.Site}|{session.MangaId}|{session.ChapterId}";
            if (!string.IsNullOrWhiteSpace(session.MangaId) && !string.IsNullOrWhiteSpace(session.ChapterId))
            {
                chapterKeys.Add(chapterKey);
            }


            chapterDurationTotals[chapterKey] = chapterDurationTotals.GetValueOrDefault(chapterKey) + normalizedSeconds;
            weeklyTotalHours += ComputeOverlapHours(localStart, localEnd, weeklyCutoff, nowLocal);
            monthlyTotalHours += ComputeOverlapHours(localStart, localEnd, monthlyCutoff, nowLocal);

            var cursor = localStart;
            while (cursor < localEnd)
            {
                var nextHour = new DateTime(cursor.Year, cursor.Month, cursor.Day, cursor.Hour, 0, 0, cursor.Kind).AddHours(1);
                var segmentEnd = localEnd < nextHour ? localEnd : nextHour;
                var segmentHours = (segmentEnd - cursor).TotalHours;
                if (segmentHours > 0)
                {
                    dayTotals[cursor.DayOfWeek] += segmentHours;
                    hourTotals[cursor.Hour] += segmentHours;
                    allActiveDays.Add(cursor.Date);
                    if (cursor.Date >= monthlyCutoff.Date)
                    {
                        monthlyActiveDays.Add(cursor.Date);
                    }
                }

                cursor = segmentEnd;
            }
        }

        var orderedDays = new[]
        {
            DayOfWeek.Monday,
            DayOfWeek.Tuesday,
            DayOfWeek.Wednesday,
            DayOfWeek.Thursday,
            DayOfWeek.Friday,
            DayOfWeek.Saturday,
            DayOfWeek.Sunday,
        };

        var dayBars = orderedDays
            .Select(day => new InsightBar
            {
                Label = day.ToString()[..3],
                Hours = Math.Round(dayTotals[day], 2),
            })
            .ToList();

        var hourBars = hourTotals
            .Where(kvp => kvp.Value > 0)
            .OrderByDescending(kvp => kvp.Value)
            .ThenBy(kvp => kvp.Key)
            .Take(6)
            .Select(kvp => new InsightBar
            {
                Label = $"{kvp.Key:00}:00-{(kvp.Key + 1) % 24:00}:00",
                Hours = Math.Round(kvp.Value, 2),
            })
            .ToList();

        var peakDay = dayTotals.OrderByDescending(kvp => kvp.Value).FirstOrDefault();
        var peakHour = hourTotals.OrderByDescending(kvp => kvp.Value).FirstOrDefault();
        var chapterCount = chapterKeys.Count > 0 ? chapterKeys.Count : snapshot.Count;


        var topMangaList = snapshot
            .Where(s => !string.IsNullOrEmpty(s.MangaId))
            .GroupBy(s => new { s.Site, s.MangaId })
            .Select(g =>
            {
                var totalHours = g.Sum(s => NormalizeSessionSeconds(s.DurationSeconds)) / 3600.0;
                var uniqueChapters = g.Select(s => s.ChapterId).Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                if (uniqueChapters == 0) uniqueChapters = g.Count();

                var title = g.Select(s => s.MangaTitle).FirstOrDefault(t => !string.IsNullOrEmpty(t)) ?? string.Empty;
                var cover = g.Select(s => s.MangaCoverUrl).FirstOrDefault(c => !string.IsNullOrEmpty(c)) ?? string.Empty;

                if ((string.IsNullOrEmpty(title) || string.IsNullOrEmpty(cover)) && metadataLookup is not null)
                {
                    var resolved = metadataLookup(g.Key.Site, g.Key.MangaId);
                    if (string.IsNullOrEmpty(title)) title = resolved.Title;
                    if (string.IsNullOrEmpty(cover)) cover = resolved.CoverUrl;
                }

                if (string.IsNullOrEmpty(title))
                {
                    title = HumanizeId(g.Key.MangaId);
                }

                return new TopMangaEntry
                {
                    Site = g.Key.Site,
                    MangaId = g.Key.MangaId,
                    Title = title,
                    CoverUrl = cover,
                    TotalHours = Math.Round(totalHours, 2),
                    ChaptersRead = uniqueChapters
                };
            })
            .OrderByDescending(m => m.TotalHours)

            .Take(100)
            .ToList();

        var totalChapters = chapterKeys.Count;
        var lifetimeHours = snapshot.Sum(s => NormalizeSessionSeconds(s.DurationSeconds)) / 3600.0;
        var preferredSource = snapshot
            .Where(s => !string.IsNullOrEmpty(s.Site))
            .GroupBy(s => s.Site)
            .OrderByDescending(g => g.Sum(s => NormalizeSessionSeconds(s.DurationSeconds)))
            .Select(g => g.Key)
            .FirstOrDefault() ?? "";
        if (!string.IsNullOrEmpty(preferredSource))
        {
            preferredSource = Nf10.Desktop.SiteNameHelper.FormatDisplayName(preferredSource);
        }
        else
        {
            preferredSource = "-";
        }
        var longestSessionSeconds = snapshot.Count > 0 ? snapshot.Max(s => s.DurationSeconds) : 0;
        var longestSessionHours = (int)Math.Floor(longestSessionSeconds / 3600.0);
        var longestSessionMinutes = (int)Math.Round((longestSessionSeconds % 3600.0) / 60.0);
        var longestSessionLabel = longestSessionHours > 0 
            ? $"{longestSessionHours}h {longestSessionMinutes}m" 
            : $"{longestSessionMinutes}m";
        if (longestSessionSeconds <= 0)
        {
            longestSessionLabel = "-";
        }

        var summary = new ReadingInsightsSummary
        {
            ChapterCount = chapterCount,
            SessionCount = snapshot.Count,
            ActiveDaysLast30 = monthlyActiveDays.Count,
            CurrentStreakDays = ComputeCurrentStreakDays(allActiveDays),
            LongestStreakDays = ComputeLongestStreakDays(allActiveDays),
            ConsistencyPercent = Math.Round(Math.Clamp((monthlyActiveDays.Count / 30.0) * 100.0, 0, 100), 1),
            AverageChapterMinutes = ComputeTrimmedAverageMinutes(chapterDurationTotals.Values.ToList()),
            WeeklyTotalHours = Math.Round(weeklyTotalHours, 2),
            MonthlyTotalHours = Math.Round(monthlyTotalHours, 2),
            PeakDayLabel = peakDay.Value > 0 ? peakDay.Key.ToString() : "N/A",
            PeakHourLabel = peakHour.Value > 0 ? $"{peakHour.Key:00}:00-{(peakHour.Key + 1) % 24:00}:00" : "N/A",
            DayOfWeekBars = dayBars,
            PeakHourBars = hourBars,
            TopManga = topMangaList,
            TotalChapters = totalChapters,
            LifetimeHours = Math.Round(lifetimeHours, 2),
            PreferredSource = preferredSource,
            LongestSessionLabel = longestSessionLabel,
        };
        return MergeCloudStreak(summary);
    }


    private static ReadingInsightsSummary MergeCloudStreak(ReadingInsightsSummary local)
    {
        try
        {
            var api = SupabaseApiService.Instance;
            if (!api.HasRefreshableSession() || !api.CloudReadingStreakKnown)
            {
                return local;
            }

            var cloudCurrent = api.CloudReadingStreakCurrent;
            var cloudBest = Math.Max(api.CloudReadingStreakBest, cloudCurrent);

            return new ReadingInsightsSummary
            {
                ChapterCount = local.ChapterCount,
                SessionCount = local.SessionCount,
                ActiveDaysLast30 = local.ActiveDaysLast30,
                CurrentStreakDays = Math.Max(local.CurrentStreakDays, cloudCurrent),
                LongestStreakDays = Math.Max(local.LongestStreakDays, cloudBest),
                ConsistencyPercent = local.ConsistencyPercent,
                AverageChapterMinutes = local.AverageChapterMinutes,
                WeeklyTotalHours = local.WeeklyTotalHours,
                MonthlyTotalHours = local.MonthlyTotalHours,
                PeakDayLabel = local.PeakDayLabel,
                PeakHourLabel = local.PeakHourLabel,
                DayOfWeekBars = local.DayOfWeekBars,
                PeakHourBars = local.PeakHourBars,
                TopManga = local.TopManga,
                TotalChapters = local.TotalChapters,
                LifetimeHours = local.LifetimeHours,
                PreferredSource = local.PreferredSource,
                LongestSessionLabel = local.LongestSessionLabel,
            };
        }
        catch
        {
            return local;
        }
    }


    public IReadOnlyList<string> GetLocalActiveDayKeys()
    {
        lock (_gate)
        {
            return _sessions
                .Where(IsValidSession)
                .SelectMany(GetLocalActiveDates)
                .Distinct()
                .OrderBy(d => d)
                .Select(d => d.ToString("yyyy-MM-dd"))
                .ToList();
        }
    }


    public void QueueCloudStreakSync()
    {
        var ownerUserId = SupabaseApiService.Instance.CurrentUserId;
        if (string.IsNullOrWhiteSpace(ownerUserId) || !SupabaseApiService.Instance.HasRefreshableSession())
        {
            return;
        }

        var days = GetLocalActiveDayKeys();
        var (epoch, token) = CaptureCloudSyncStamp();
        _ = Task.Run(async () =>
        {
            try
            {
                if (!IsCloudSyncCurrent(epoch, ownerUserId, token)) return;
                var api = SupabaseApiService.Instance;

                if (days.Count > 0 && IsCloudSyncCurrent(epoch, ownerUserId, token))
                {
                    await api.SyncReadingDaysAsync(days, ownerUserId, token).ConfigureAwait(false);
                }

                if (IsCloudSyncCurrent(epoch, ownerUserId, token))
                {
                    await api.RefreshCloudReadingStreakAsync(ownerUserId, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {

            }
            catch (Exception ex)
            {
                AppLogger.Warn("analytics", $"Cloud streak sync failed: {ex.Message}");
            }
        });
    }

    public static string HumanizeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return string.Empty;
        var parts = id.Split(new[] { '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
        var titleCase = parts.Select(p => p.Length > 0 ? char.ToUpper(p[0]) + p[1..] : p);
        return string.Join(" ", titleCase);
    }

    private static double NormalizeSessionSeconds(double rawSeconds)
    {
        return Math.Clamp(rawSeconds, MinValidSessionSeconds, MaxAnalyticsSessionSeconds);
    }

    private static double ComputeOverlapHours(DateTime start, DateTime end, DateTime windowStart, DateTime windowEnd)
    {
        if (end <= windowStart || start >= windowEnd)
        {
            return 0;
        }

        var overlapStart = start > windowStart ? start : windowStart;
        var overlapEnd = end < windowEnd ? end : windowEnd;
        return overlapEnd <= overlapStart ? 0 : (overlapEnd - overlapStart).TotalHours;
    }

    private static IEnumerable<DateTime> GetLocalActiveDates(ReadingSessionEntry session)
    {
        var localStart = session.StartUtc.ToLocalTime();
        var localEnd = localStart.AddSeconds(NormalizeSessionSeconds(session.DurationSeconds));
        if (localEnd <= localStart)
        {
            yield break;
        }

        var finalDate = localEnd.AddTicks(-1).Date;
        for (var date = localStart.Date; date <= finalDate; date = date.AddDays(1))
        {
            yield return date;
        }
    }

    private static double ComputeTrimmedAverageMinutes(List<double> durationsSeconds)
    {
        if (durationsSeconds.Count == 0)
        {
            return 0;
        }

        durationsSeconds.Sort();
        var trim = durationsSeconds.Count >= 10 ? (int)Math.Floor(durationsSeconds.Count * 0.1) : 0;
        var keptCount = durationsSeconds.Count - (trim * 2);
        var sample = keptCount > 0
            ? durationsSeconds.Skip(trim).Take(keptCount)
            : durationsSeconds.AsEnumerable();

        return Math.Round(sample.Average() / 60.0, 1);
    }

    private static int ComputeCurrentStreakDays(HashSet<DateTime> activeDays)
    {
        if (activeDays.Count == 0)
        {
            return 0;
        }

        var cursor = DateTime.Now.Date;
        if (!activeDays.Contains(cursor))
        {
            cursor = cursor.AddDays(-1);
        }

        var streak = 0;
        while (activeDays.Contains(cursor))
        {
            streak++;
            cursor = cursor.AddDays(-1);
        }

        return streak;
    }

    private static int ComputeLongestStreakDays(HashSet<DateTime> activeDays)
    {
        if (activeDays.Count == 0)
        {
            return 0;
        }

        var ordered = activeDays.OrderBy(d => d).ToList();
        var longest = 1;
        var current = 1;

        for (var i = 1; i < ordered.Count; i++)
        {
            if ((ordered[i] - ordered[i - 1]).Days == 1)
            {
                current++;
                if (current > longest)
                {
                    longest = current;
                }
            }
            else
            {
                current = 1;
            }
        }

        return longest;
    }

    private static List<InsightBar> BuildEmptyDayOfWeekBars()
    {
        return new List<InsightBar>
        {
            new() { Label = "Mon", Hours = 0 },
            new() { Label = "Tue", Hours = 0 },
            new() { Label = "Wed", Hours = 0 },
            new() { Label = "Thu", Hours = 0 },
            new() { Label = "Fri", Hours = 0 },
            new() { Label = "Sat", Hours = 0 },
            new() { Label = "Sun", Hours = 0 },
        };
    }

    private static bool IsValidSession(ReadingSessionEntry session)
    {
        return session is not null
            && NormalizeRequired(session.Site, MaxSiteLength) is not null
            && NormalizeRequired(session.MangaId, MaxMangaIdLength) is not null
            && NormalizeRequired(session.ChapterId, MaxChapterIdLength) is not null
            && session.ChapterName?.Length <= MaxChapterNameLength
            && session.MangaTitle?.Length <= MaxTitleLength
            && session.MangaCoverUrl?.Length <= MaxCoverUrlLength
            && double.IsFinite(session.DurationSeconds)
            && session.DurationSeconds >= MinValidSessionSeconds
            && session.DurationSeconds <= MaxValidSessionSeconds
            && session.StartUtc != default
            && session.EndUtc >= session.StartUtc;
    }

    private void FinalizeStaleActiveSessionsNoLock(DateTime endUtc)
    {
        foreach (var pair in _activeSessions.ToList())
        {
            if ((endUtc - pair.Value.StartUtc).TotalSeconds < MaxValidSessionSeconds)
            {
                continue;
            }

            _activeSessions.Remove(pair.Key);
            CommitActiveSessionNoLock(pair.Value, endUtc);
        }
    }

    private void FinalizeDuplicateChapterSessionsNoLock(string site, string mangaId, string chapterId, DateTime endUtc)
    {
        foreach (var pair in _activeSessions.ToList())
        {
            if (!IsSameChapter(pair.Value, site, mangaId, chapterId))
            {
                continue;
            }

            _activeSessions.Remove(pair.Key);
            CommitActiveSessionNoLock(pair.Value, endUtc);
        }
    }

    private void EnforceActiveSessionCapNoLock(DateTime endUtc)
    {
        while (_activeSessions.Count >= MaxActiveSessions)
        {
            var oldest = _activeSessions
                .OrderBy(pair => pair.Value.StartUtc)
                .FirstOrDefault();

            if (oldest.Key == Guid.Empty)
            {
                break;
            }

            _activeSessions.Remove(oldest.Key);
            CommitActiveSessionNoLock(oldest.Value, endUtc);
        }
    }

    private static bool IsSameChapter(ActiveSession session, string site, string mangaId, string chapterId)
    {
        return string.Equals(session.Site, site, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(session.MangaId, mangaId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(session.ChapterId, chapterId, StringComparison.OrdinalIgnoreCase);
    }

    private void CommitActiveSessionNoLock(ActiveSession active, DateTime endUtc)
    {
        if (!string.Equals(active.OwnerUserId, _cloudUserId, StringComparison.Ordinal))
        {
            AppLogger.Warn("analytics", "Discarded a reading session after the local account owner changed.");
            return;
        }

        if (endUtc < active.StartUtc)
        {
            endUtc = active.StartUtc;
        }

        var durationSeconds = (endUtc - active.StartUtc).TotalSeconds;
        if (durationSeconds < MinValidSessionSeconds || durationSeconds > MaxValidSessionSeconds)
        {
            return;
        }

        var entry = new ReadingSessionEntry
        {
            Site = active.Site,
            MangaId = active.MangaId,
            ChapterId = active.ChapterId,
            ChapterName = active.ChapterName,
            StartUtc = active.StartUtc,
            EndUtc = endUtc,
            DurationSeconds = durationSeconds,
            MangaTitle = active.MangaTitle,
            MangaCoverUrl = active.MangaCoverUrl,
        };

        _sessions.Add(entry);
        TrimSessionsNoLock();
        SaveNoLock();
        QueueCloudSync(active, endUtc, durationSeconds);
    }

    private void QueueCloudSync(ActiveSession active, DateTime endUtc, double durationSeconds)
    {
        if (string.IsNullOrWhiteSpace(active.OwnerUserId) || !SupabaseApiService.Instance.HasRefreshableSession())
        {
            return;
        }

        var (epoch, token) = CaptureCloudSyncStamp();
        _ = Task.Run(async () =>
        {
            try
            {
                if (!IsCloudSyncCurrent(epoch, active.OwnerUserId, token)) return;
                await SupabaseApiService.Instance.RecordReadingSessionAsync(
                    active.Site, active.MangaId, active.ChapterId, active.ChapterName,
                    active.StartUtc, endUtc, durationSeconds, active.OwnerUserId, token).ConfigureAwait(false);
                if (!IsCloudSyncCurrent(epoch, active.OwnerUserId, token)) return;
                await SupabaseApiService.Instance.AddAppRuntimeAsync(durationSeconds, active.OwnerUserId, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {

            }
            catch (Exception ex)
            {
                AppLogger.Warn("analytics", $"Cloud analytics sync failed: {ex.Message}");
            }
        });
    }

    private bool IsCloudSyncCurrent(long epoch, string expectedUserId, CancellationToken token) =>
        !token.IsCancellationRequested
        && epoch == Volatile.Read(ref _cloudSyncEpoch)
        && string.Equals(SupabaseApiService.Instance.CurrentUserId, expectedUserId, StringComparison.Ordinal)
        && SupabaseApiService.Instance.HasRefreshableSession()
        && !OfflineSessionPolicy.IsLocalOnlyMode;

    private (long Epoch, CancellationToken Token) CaptureCloudSyncStamp()
    {
        lock (_gate)
        {
            return (Volatile.Read(ref _cloudSyncEpoch), _cloudSyncCts.Token);
        }
    }

    private void InvalidateCloudSyncWork()
    {
        CancellationTokenSource previous;
        lock (_gate)
        {
            Interlocked.Increment(ref _cloudSyncEpoch);
            previous = _cloudSyncCts;
            _cloudSyncCts = new CancellationTokenSource();
        }

        try { previous.Cancel(); }
        finally { previous.Dispose(); }
    }

    private void Load()
    {
        lock (_gate)
        {
            LoadNoLock();
        }
    }

    private void LoadNoLock()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            ReadingAnalyticsPayload? payload;
            bool recovered;
            if (!IsAnalyticsFileSizeWithinLimit(new FileInfo(_path).Length))
            {
                AppLogger.Warn("analytics", $"Reading analytics primary exceeds the {MaxAnalyticsFileBytes} byte limit; attempting backup recovery.");
                recovered = AtomicFileWriter.TryReadJson<ReadingAnalyticsPayload>(
                    _path + ".bak",
                    null,
                    out payload,
                    out _,
                    MaxAnalyticsFileBytes);
            }
            else
            {
                recovered = false;
                if (!AtomicFileWriter.TryReadJson<ReadingAnalyticsPayload>(
                        _path,
                        null,
                        out payload,
                        out recovered,
                        MaxAnalyticsFileBytes))
                {
                    payload = null;
                }
            }

            if (payload?.Sessions is null)
            {
                _sessions.Clear();
                _hiddenSeries.Clear();
                return;
            }

            if (recovered)
            {
                AppLogger.Info("analytics", "Recovered reading analytics from .bak backup.");
            }

            _sessions.Clear();
            _sessions.AddRange(payload.Sessions
                .Where(IsValidSession)
                .Select(NormalizeStoredSession));
            _hiddenSeries.Clear();
            if (payload.HiddenSeries is not null)
            {
                foreach (var key in payload.HiddenSeries.Take(MaxHiddenSeriesEntries))
                {
                    if (TryNormalizeHiddenSeriesKey(key, out var normalized))
                    {
                        _hiddenSeries.Add(normalized);
                    }
                }
            }
            TrimSessionsNoLock();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("analytics", $"Reading analytics file corrupt or unreadable: {ex.Message}; clearing.");
            _sessions.Clear();
            _hiddenSeries.Clear();
        }
    }

    private static string ResolveAnalyticsPath(string? userId)
    {
        var directory = Path.Combine(AppDataPaths.LocalApplicationData, "NF10");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, GetAnalyticsStoreFileName(userId));
    }

    internal static string GetAnalyticsStoreFileName(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return "reading_sessions.local.json";
        }

        var normalized = userId.Trim().ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        return $"reading_sessions.{hash[..16]}.json";
    }

    private void MigrateLegacyAnonymousStoreIfNeeded()
    {
        if (!string.IsNullOrWhiteSpace(_cloudUserId))
        {
            return;
        }

        var legacyPath = Path.Combine(AppDataPaths.LocalApplicationData, "NF10", "reading_sessions.json");
        if (File.Exists(_path) || !File.Exists(legacyPath))
        {
            return;
        }

        _path = legacyPath;
        Load();
        var localPath = ResolveAnalyticsPath(null);
        _path = localPath;
        SaveNoLock();
        DeleteAnalyticsArtifacts(legacyPath);
    }

    private void DeleteAllAnalyticsArtifacts()
    {
        var directory = Path.GetDirectoryName(_path);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            DeleteAnalyticsArtifacts(_path);
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "reading_sessions*"))
        {
            try
            {
                File.Delete(path);
            }
            catch
            {

            }
        }
    }

    internal static bool IsAnalyticsFileSizeWithinLimit(long length) =>
        length is >= 0 and <= MaxAnalyticsFileBytes;

    internal static void DeleteAnalyticsArtifacts(string path)
    {
        foreach (var candidate in new[] { path, path + ".bak", path + ".corrupt" })
        {
            try
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
            catch
            {

            }
        }

        AtomicFileWriter.DeleteTransientFiles(path);
    }

    private void SaveNoLock()
    {
        try
        {
            TrimSessionsNoLock();
            var payload = new ReadingAnalyticsPayload
            {
                Sessions = _sessions.Select(NormalizeStoredSession).ToList(),
                HiddenSeries = _hiddenSeries.ToList()
            };

            var options = IndentedJsonOptions;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, options);
            var removedSessions = 0;
            while (bytes.Length > MaxAnalyticsFileBytes && payload.Sessions.Count > 0)
            {
                var removeCount = Math.Min(payload.Sessions.Count, Math.Max(1, payload.Sessions.Count / 20));
                payload.Sessions.RemoveRange(0, removeCount);
                removedSessions += removeCount;
                bytes = JsonSerializer.SerializeToUtf8Bytes(payload, options);
            }

            while (bytes.Length > MaxAnalyticsFileBytes && payload.HiddenSeries.Count > 0)
            {
                payload.HiddenSeries.RemoveAt(payload.HiddenSeries.Count - 1);
                bytes = JsonSerializer.SerializeToUtf8Bytes(payload, options);
            }

            if (bytes.Length > MaxAnalyticsFileBytes)
            {
                throw new InvalidDataException("Reading analytics payload exceeds the safe storage limit.");
            }

            if (removedSessions > 0)
            {
                _sessions.RemoveRange(0, Math.Min(removedSessions, _sessions.Count));
                AppLogger.Warn("analytics", $"Trimmed {removedSessions} oldest analytics sessions to stay within the storage limit.");
            }

            AtomicFileWriter.WriteBytesAtomic(_path, bytes, createBackup: true);
            _persistDirty = false;
            _persistRetryTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (Exception ex)
        {
            _persistDirty = true;
            _persistRetryTimer ??= new Timer(
                static state => ((ReadingAnalyticsService)state!).RetryDirtyPersist(),
                this,
                Timeout.Infinite,
                Timeout.Infinite);
            _persistRetryTimer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
            AppLogger.Warn("analytics", $"Failed to persist reading analytics: {ex.Message}");
        }
    }

    private void RetryDirtyPersist()
    {
        lock (_gate)
        {
            if (_persistDirty)
            {
                SaveNoLock();
            }
        }
    }

    private void TrimSessionsNoLock()
    {
        if (_sessions.Count > MaxStoredSessions)
        {
            var take = _sessions.Count - MaxStoredSessions;
            _sessions.RemoveRange(0, take);
        }
    }

    private static string? CreateSeriesKey(string? site, string? mangaId)
    {
        var normalizedSite = NormalizeRequired(site, MaxSiteLength);
        var normalizedMangaId = NormalizeRequired(mangaId, MaxMangaIdLength);
        return normalizedSite is null || normalizedMangaId is null
            ? null
            : $"{normalizedSite.ToLowerInvariant()}|{normalizedMangaId.ToLowerInvariant()}";
    }

    private bool IsHiddenNoLock(string? site, string? mangaId)
    {
        var key = CreateSeriesKey(site, mangaId);
        return key is not null && _hiddenSeries.Contains(key);
    }

    private static bool TryNormalizeHiddenSeriesKey(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxSiteLength + MaxMangaIdLength + 1)
        {
            return false;
        }

        var separator = value.IndexOf('|');
        if (separator <= 0 || separator == value.Length - 1)
        {
            return false;
        }

        var key = CreateSeriesKey(value[..separator], value[(separator + 1)..]);
        if (key is null)
        {
            return false;
        }

        normalized = key;
        return true;
    }

    private static ReadingSessionEntry NormalizeStoredSession(ReadingSessionEntry source) => new()
    {
        Site = NormalizeRequired(source.Site, MaxSiteLength)!.ToLowerInvariant(),
        MangaId = NormalizeRequired(source.MangaId, MaxMangaIdLength)!,
        ChapterId = NormalizeRequired(source.ChapterId, MaxChapterIdLength)!,
        ChapterName = NormalizeOptional(source.ChapterName, MaxChapterNameLength),
        StartUtc = source.StartUtc,
        EndUtc = source.EndUtc,
        DurationSeconds = source.DurationSeconds,
        MangaTitle = NormalizeOptional(source.MangaTitle, MaxTitleLength),
        MangaCoverUrl = NormalizeOptional(source.MangaCoverUrl, MaxCoverUrlLength),
    };

    private static string? NormalizeRequired(string? value, int maxLength)
    {
        var normalized = NormalizeOptional(value, maxLength);
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string NormalizeOptional(string? value, int maxLength)
    {
        var normalized = (value ?? string.Empty).Trim();
        return normalized.Length <= maxLength ? normalized : string.Empty;
    }
}
