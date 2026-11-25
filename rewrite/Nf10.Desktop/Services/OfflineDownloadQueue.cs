using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Nf10.Core.Models;
using Nf10.Core.Services;
using Nf10.Desktop.Models;

namespace Nf10.Desktop.Services;


public sealed class OfflineDownloadQueue
{
    private const long MaxQueueFileBytes = 2L * 1024 * 1024;
    private const int MaxPersistedQueueJobs = 2_000;
    private const int MaxSiteLength = 96;
    private const int MaxIdLength = 512;
    private const int MaxTitleLength = 512;
    private const int MaxChapterNameLength = 512;
    private const int MaxCoverUrlLength = 4_096;
    private const int MaxSynopsisLength = 16 * 1024;
    private const int MaxStatusTextLength = 160;
    private const int ProgressNotificationIntervalMs = 125;

    private static readonly Lazy<OfflineDownloadQueue> _instance = new(() => new OfflineDownloadQueue());
    public static OfflineDownloadQueue Instance => _instance.Value;

    private readonly object _gate = new();
    private readonly List<DownloadQueueItemVm> _jobs = [];
    private readonly Dictionary<string, CancellationTokenSource> _runningCts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _progressNotificationGate = new();
    private readonly Dictionary<string, DownloadQueueItemVm> _pendingProgressNotifications = new(StringComparer.Ordinal);
    private readonly Task _loaded;
    private Timer? _progressNotificationTimer;
    private IScraperService? _scraper;
    private int _maxConcurrency = 1;
    private bool _paused;
    private bool _persistScheduled;
    private bool _persistDirty;
    private int _pumpRunning;
    private long _pauseGeneration;

    public event Action? QueueChanged;
    public event Action<DownloadQueueItemVm>? JobUpdated;

    public int MaxConcurrency
    {
        get
        {
            WaitUntilLoaded();
            lock (_gate) return _maxConcurrency;
        }
        set
        {
            WaitUntilLoaded();
            lock (_gate)
            {
                _maxConcurrency = Math.Clamp(value, 1, 2);
            }

            SchedulePersist();
            _ = PumpAsync();
        }
    }

    public bool IsPaused
    {
        get
        {
            WaitUntilLoaded();
            lock (_gate) return _paused;
        }
    }

    public int ActiveCount
    {
        get
        {
            WaitUntilLoaded();
            lock (_gate)
            {
                return _jobs.Count(j => j.IsActive);
            }
        }
    }

    private OfflineDownloadQueue()
    {
        _loaded = Task.Run(LoadAndSubscribe);
        ConnectivityService.Instance.ConnectionStatusChanged += (_, online) =>
        {
            if (!online)
            {
                return;
            }

            WaitUntilLoaded();
            List<DownloadQueueItemVm> updated;
            lock (_gate)
            {
                updated = _jobs.Where(j => j.Status == DownloadJobStatus.WaitingForNetwork).ToList();
                foreach (var job in updated)
                {
                    if (_paused)
                    {
                        job.Status = DownloadJobStatus.Paused;
                        job.StatusText = "Paused";
                    }
                    else
                    {
                        job.Status = DownloadJobStatus.Queued;
                        job.StatusText = "Queued";
                    }
                }
            }

            foreach (var job in updated)
            {
                RaiseJobUpdated(job);
            }

            RaiseQueueChanged();
            _ = PumpAsync();
        };
    }

    private void LoadAndSubscribe()
    {
        Load();
        OfflineChapterService.Instance.DownloadProgressChanged += OnDownloadProgress;
        OfflineChapterService.Instance.DownloadStateChanged += OnDownloadState;
        OfflineAnimeService.Instance.DownloadProgressChanged += OnDownloadProgress;
        OfflineAnimeService.Instance.DownloadStateChanged += OnDownloadState;
    }

    private void WaitUntilLoaded()
    {
        var loaded = _loaded;
        if (!loaded.IsCompleted)
        {
            loaded.GetAwaiter().GetResult();
        }
    }

    public void Configure(IScraperService scraper)
    {
        ArgumentNullException.ThrowIfNull(scraper);
        WaitUntilLoaded();
        lock (_gate)
        {
            _scraper = scraper;
        }

        _ = PumpAsync();
    }

    public IReadOnlyList<DownloadQueueItemVm> Snapshot()
    {
        WaitUntilLoaded();
        lock (_gate)
        {
            return _jobs.ToList();
        }
    }

    public int EnqueueChapter(
        string site,
        MangaDetails details,
        ChapterItem chapter)
    {
        WaitUntilLoaded();
        if (IsAdmissionBlocked()
            || details is null
            || chapter is null
            || string.IsNullOrWhiteSpace(site))
        {
            return 0;
        }

        if (!TryNormalizeIdentity(site, details.Id, chapter.Id, out var normalizedSite, out var mangaId, out var chapterId)
            || IsAlreadyDownloaded(site, mangaId, chapterId))
        {
            return 0;
        }

        var key = BuildChapterKey(site, mangaId, chapterId);
        lock (_gate)
        {
            if (IsAdmissionBlocked() || HasActiveJobNoLock(key))
            {
                return 0;
            }

            var job = CreateJob(
                normalizedSite,
                mangaId,
                chapterId,
                details,
                chapter,
                SiteNameHelper.IsAnimeSite(normalizedSite) ? "Episode" : "Chapter");
            _jobs.Insert(0, job);
        }

        SchedulePersist();
        RaiseQueueChanged();
        _ = PumpAsync();
        return 1;
    }

    public int EnqueueMany(
        string site,
        MangaDetails details,
        IEnumerable<ChapterItem> chapters)
    {
        WaitUntilLoaded();
        if (IsAdmissionBlocked()
            || details is null
            || string.IsNullOrWhiteSpace(site)
            || chapters is null)
        {
            return 0;
        }

        var chapterList = chapters as IList<ChapterItem> ?? chapters.ToList();
        if (chapterList.Count == 0)
        {
            return 0;
        }

        var candidates = new List<(string Site, string MangaId, string ChapterId, ChapterItem Chapter)>(chapterList.Count);
        foreach (var chapter in chapterList)
        {
            if (chapter is null
                || !TryNormalizeIdentity(site, details.Id, chapter.Id, out var normalizedSite, out var mangaId, out var chapterId)
                || IsAlreadyDownloaded(site, mangaId, chapterId))
            {
                continue;
            }

            candidates.Add((normalizedSite, mangaId, chapterId, chapter));
        }

        var added = 0;
        lock (_gate)
        {
            if (IsAdmissionBlocked())
            {
                return 0;
            }

            foreach (var candidate in candidates)
            {
                var key = BuildChapterKey(candidate.Site, candidate.MangaId, candidate.ChapterId);
                if (HasActiveJobNoLock(key))
                {
                    continue;
                }

                var job = CreateJob(
                    candidate.Site,
                    candidate.MangaId,
                    candidate.ChapterId,
                    details,
                    candidate.Chapter,
                    SiteNameHelper.IsAnimeSite(candidate.Site) ? "Episode" : "Chapter");
                _jobs.Insert(0, job);
                added++;
            }
        }

        if (added > 0)
        {
            SchedulePersist();
            RaiseQueueChanged();
            _ = PumpAsync();
        }

        return added;
    }

    private static bool IsAdmissionBlocked() =>
        OfflineStorageService.IsDownloadAdmissionBlocked(
            OfflineStorageService.Instance.IsFullLibraryClearInProgress);

    public void PauseAll()
    {
        WaitUntilLoaded();
        List<DownloadQueueItemVm> updated;
        lock (_gate)
        {
            _pauseGeneration++;
            _paused = true;
            updated = _jobs.Where(j =>
                         j.Status is DownloadJobStatus.Queued
                             or DownloadJobStatus.Running
                             or DownloadJobStatus.WaitingForNetwork).ToList();
            foreach (var job in updated)
            {
                job.Status = DownloadJobStatus.Paused;
                job.StatusText = "Paused";
                job.Progress = 0;
            }
        }

        foreach (var job in updated)
        {
            RaiseJobUpdated(job);
        }

        CancelRunningTokens();
        SchedulePersist();
        RaiseQueueChanged();
    }

    public void ResumeAll()
    {
        WaitUntilLoaded();
        lock (_gate)
        {
            ResumeAllNoLock();
        }

        SchedulePersist();
        RaiseQueueChanged();
        _ = PumpAsync();
    }

    private void ResumeAllNoLock()
    {
        _pauseGeneration++;
        _paused = false;
        foreach (var job in _jobs.Where(j => j.Status is DownloadJobStatus.Paused or DownloadJobStatus.WaitingForNetwork))
        {
            job.Status = OfflineSessionPolicy.CanScrapeOnline
                ? DownloadJobStatus.Queued
                : DownloadJobStatus.WaitingForNetwork;
            job.StatusText = OfflineSessionPolicy.CanScrapeOnline ? "Queued" : "Waiting for network";
            RaiseJobUpdated(job);
        }
    }

    public void Cancel(string jobId)
    {
        WaitUntilLoaded();
        CancellationTokenSource? cts = null;
        DownloadQueueItemVm? updatedJob = null;
        lock (_gate)
        {
            var job = _jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job is null)
            {
                return;
            }


            _runningCts.TryGetValue(job.JobId, out cts);

            if (job.IsActive)
            {
                job.Status = DownloadJobStatus.Canceled;
                job.StatusText = "Canceled";
                job.Progress = 0;
                updatedJob = job;
            }
        }

        if (updatedJob is not null)
        {
            RaiseJobUpdated(updatedJob);
        }

        CancelToken(cts);
        SchedulePersist();
        RaiseQueueChanged();
        _ = PumpAsync();
    }

    public void CancelAll()
    {
        WaitUntilLoaded();
        CancelRunningTokens();
        List<DownloadQueueItemVm> updated;
        lock (_gate)
        {
            updated = _jobs.Where(j => j.IsActive).ToList();
            foreach (var job in updated)
            {
                job.Status = DownloadJobStatus.Canceled;
                job.StatusText = "Canceled";
                job.Progress = 0;
            }
        }

        foreach (var job in updated)
        {
            RaiseJobUpdated(job);
        }

        SchedulePersist();
        RaiseQueueChanged();
    }

    public void Shutdown()
    {
        WaitUntilLoaded();
        CancelRunningTokens();
        lock (_progressNotificationGate)
        {
            _progressNotificationTimer?.Dispose();
            _progressNotificationTimer = null;
            _pendingProgressNotifications.Clear();
        }

        lock (_gate)
        {
            foreach (var job in _jobs)
            {
                if (job.Status == DownloadJobStatus.Running)
                {
                    job.Status = _paused ? DownloadJobStatus.Paused : DownloadJobStatus.Queued;
                    job.StatusText = _paused ? "Paused" : "Queued";
                    job.Progress = 0;
                }
            }
        }

        Persist();
    }

    public void CancelSeries(string site, string mangaId)
    {
        WaitUntilLoaded();
        var tokensToCancel = new List<CancellationTokenSource>();
        var updatedJobs = new List<DownloadQueueItemVm>();
        lock (_gate)
        {
            var matchingJobs = _jobs
                .Where(j =>
                    j.IsActive &&
                    string.Equals(j.Site, site, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(j.MangaId, mangaId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matchingJobs.Count == 0)
            {
                return;
            }

            foreach (var job in matchingJobs)
            {
                if (_runningCts.TryGetValue(job.JobId, out var cts))
                {
                    tokensToCancel.Add(cts);
                }

                job.Status = DownloadJobStatus.Canceled;
                job.StatusText = "Canceled";
                job.Progress = 0;
                updatedJobs.Add(job);
            }
        }

        foreach (var job in updatedJobs)
        {
            RaiseJobUpdated(job);
        }

        foreach (var cts in tokensToCancel)
        {
            CancelToken(cts);
        }

        SchedulePersist();
        RaiseQueueChanged();
        _ = PumpAsync();
    }

    public bool RequeueForRetry(string? jobId)
    {
        WaitUntilLoaded();
        DownloadQueueItemVm? updated;
        lock (_gate)
        {
            updated = _jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.Ordinal));
            if (updated is not { CanRetry: true })
            {
                return false;
            }

            if (_paused)
            {
                updated.Status = DownloadJobStatus.Paused;
                updated.StatusText = "Paused";
            }
            else if (OfflineSessionPolicy.CanScrapeOnline)
            {
                updated.Status = DownloadJobStatus.Queued;
                updated.StatusText = "Queued";
            }
            else
            {
                updated.Status = DownloadJobStatus.WaitingForNetwork;
                updated.StatusText = "Waiting for network";
            }

            updated.LastError = null;
            updated.Progress = 0;
        }

        RaiseJobUpdated(updated);
        SchedulePersist();
        RaiseQueueChanged();
        _ = PumpAsync();
        return true;
    }

    public void ClearCompleted()
    {
        WaitUntilLoaded();
        lock (_gate)
        {
            _jobs.RemoveAll(j =>
                j.Status is DownloadJobStatus.Completed
                    or DownloadJobStatus.Canceled);
        }

        SchedulePersist();
        RaiseQueueChanged();
    }


    public void ResetForSettingsWipe()
    {
        WaitUntilLoaded();
        CancelAll();
        lock (_progressNotificationGate)
        {
            _progressNotificationTimer?.Dispose();
            _progressNotificationTimer = null;
            _pendingProgressNotifications.Clear();
        }

        lock (_gate)
        {
            _jobs.Clear();
            _runningCts.Clear();
            _paused = false;
        }

        SchedulePersist();
        RaiseQueueChanged();
    }


    internal long BeginMaintenancePause()
    {
        PauseAll();
        lock (_gate)
        {
            return _pauseGeneration;
        }
    }

    internal async Task WaitForWorkersAsync(CancellationToken ct = default)
    {
        WaitUntilLoaded();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_runningCts.Count == 0)
                {
                    return;
                }
            }

            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    internal void ResumeIfStillPausedByMaintenance(long maintenancePauseGeneration)
    {
        WaitUntilLoaded();
        var resumed = false;
        lock (_gate)
        {
            if (!_paused || _pauseGeneration != maintenancePauseGeneration)
            {
                return;
            }

            ResumeAllNoLock();
            resumed = true;
        }

        if (resumed)
        {
            SchedulePersist();
            RaiseQueueChanged();
            _ = PumpAsync();
        }
    }

    private void CancelRunningTokens()
    {
        List<CancellationTokenSource> tokens;
        lock (_gate)
        {
            tokens = _runningCts.Values.ToList();
        }

        foreach (var cts in tokens)
        {
            CancelToken(cts);
        }
    }

    private static void CancelToken(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (Exception)
        {
            // Callbacks and a disposed token must not stop the remaining cancellations.
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            await PumpInternalAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("offline.queue", "Unexpected error in PumpAsync", ex);
        }
    }

    private async Task PumpInternalAsync()
    {
        await _loaded.ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref _pumpRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            while (true)
            {
                DownloadQueueItemVm? jobLocal = null;
                CancellationTokenSource? ctsLocal = null;
                IScraperService? scraperLocal = null;
                List<DownloadQueueItemVm>? networkOfflineJobs = null;
                lock (_gate)
                {
                    if (_scraper is null || _paused || IsAdmissionBlocked())
                    {
                        return;
                    }

                    if (_runningCts.Count >= _maxConcurrency)
                    {
                        return;
                    }

                    if (!OfflineSessionPolicy.CanScrapeOnline)
                    {
                        var networkJobs = _jobs.Where(j => j.Status == DownloadJobStatus.Queued).ToList();
                        foreach (var job in networkJobs)
                        {
                            job.Status = DownloadJobStatus.WaitingForNetwork;
                            job.StatusText = "Waiting for network";
                        }

                        networkOfflineJobs = networkJobs;
                        break;
                    }

                    var next = _jobs
                        .Where(j => j.Status == DownloadJobStatus.Queued)
                        .OrderBy(j => j.EnqueuedAtUtc)
                        .FirstOrDefault();
                    if (next is null)
                    {
                        return;
                    }

                    next.Status = DownloadJobStatus.Running;
                    next.StatusText = "Starting…";
                    next.Progress = 0;
                    var jobCts = new CancellationTokenSource();
                    _runningCts[next.JobId] = jobCts;
                    jobLocal = next;
                    ctsLocal = jobCts;
                    scraperLocal = _scraper;
                }

                if (networkOfflineJobs is not null)
                {
                    foreach (var job in networkOfflineJobs)
                    {
                        RaiseJobUpdated(job);
                    }

                    SchedulePersist();
                    RaiseQueueChanged();
                    return;
                }

                RaiseJobUpdated(jobLocal!);
                RaiseQueueChanged();
                SchedulePersist();
                var runningJob = jobLocal!;
                var runningCts = ctsLocal!;
                var runningScraper = scraperLocal!;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await RunJobAsync(runningJob, runningCts, runningScraper).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error("offline.queue", $"Unhandled exception in worker loop for job {runningJob.JobId}: {ex.Message}", ex);
                    }
                });
            }
        }
        finally
        {
            Interlocked.Exchange(ref _pumpRunning, 0);
            var needsAnotherPass = false;
            lock (_gate)
            {
                needsAnotherPass = !_paused
                    && _scraper is not null
                    && OfflineSessionPolicy.CanScrapeOnline
                    && _jobs.Any(j => j.Status == DownloadJobStatus.Queued)
                    && _runningCts.Count < _maxConcurrency;
            }

            if (needsAnotherPass)
            {
                _ = PumpAsync();
            }
        }
    }

    private async Task RunJobAsync(
        DownloadQueueItemVm job,
        CancellationTokenSource cts,
        IScraperService scraper)
    {
        try
        {
            if (IsAlreadyDownloaded(job.Site, job.MangaId, job.ChapterId))
            {
                MarkCompleted(job);
                return;
            }

            if (OfflineStorageService.Instance.HasLowFreeSpace())
            {
                MarkFailed(job, "Low free disk space — free at least 1 GB and retry");
                return;
            }

            if (!TryMarkDownloading(job))
            {
                return;
            }

            if (SiteNameHelper.IsLightNovelSite(job.Site))
            {
                await OfflineLightNovelService.Instance.DownloadChapterAsync(
                    scraper,
                    job.Site,
                    job.Details,
                    job.Chapter,
                    cts.Token).ConfigureAwait(false);
            }
            else if (SiteNameHelper.IsAnimeSite(job.Site))
            {
                await OfflineAnimeService.Instance.DownloadEpisodeAsync(
                    scraper,
                    job.Site,
                    job.Details,
                    job.Chapter,
                    cts.Token).ConfigureAwait(false);
            }
            else
            {
                await OfflineChapterService.Instance.DownloadChapterAsync(
                    scraper,
                    job.Site,
                    job.Details,
                    job.Chapter,
                    cts.Token).ConfigureAwait(false);
            }


            if (IsAlreadyDownloaded(job.Site, job.MangaId, job.ChapterId))
            {
                MarkCompleted(job);
            }
            else if (cts.IsCancellationRequested)
            {
                MarkCanceledOrPaused(job);
            }
            else
            {
                MarkFailed(job, "Download finished without complete pages");
            }
        }
        catch (OperationCanceledException ex)
        {
            if (cts.IsCancellationRequested)
            {
                MarkCanceledOrPaused(job);
            }
            else if (!OfflineSessionPolicy.CanScrapeOnline)
            {
                MarkWaitingForNetwork(job, ex.Message);
            }
            else
            {
                MarkFailed(job, ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("offline.queue", $"Job {job.JobId} failed: {ex.Message}");


            if (!OfflineSessionPolicy.CanScrapeOnline)
            {
                MarkWaitingForNetwork(job, ex.Message);
            }
            else
            {
                MarkFailed(job, ex.Message);
            }
        }
        finally
        {
            lock (_gate)
            {
                // Pause and cancel only signal the token. The worker that created it removes it.
                if (_runningCts.TryGetValue(job.JobId, out var current) && ReferenceEquals(current, cts))
                {
                    _runningCts.Remove(job.JobId);
                }
            }

            try { cts.Dispose(); } catch { }

            SchedulePersist();
            RaiseQueueChanged();
            _ = PumpAsync();
        }
    }

    private void MarkCompleted(DownloadQueueItemVm job)
    {
        lock (_gate)
        {

            if (job.Status is DownloadJobStatus.Canceled
                or DownloadJobStatus.Completed
                or DownloadJobStatus.Failed)
            {
                return;
            }

            job.Status = DownloadJobStatus.Completed;
            job.StatusText = "Complete";
            job.Progress = 1;
            job.LastError = null;
        }

        RaiseJobUpdated(job);
        PruneTerminalJobsIfNeeded();
    }

    private bool TryMarkDownloading(DownloadQueueItemVm job)
    {
        lock (_gate)
        {


            if (job.Status != DownloadJobStatus.Running)
            {
                return false;
            }

            job.StatusText = "Downloading…";
        }

        RaiseJobUpdated(job);
        return true;
    }

    private void MarkFailed(DownloadQueueItemVm job, string error)
    {
        lock (_gate)
        {
            if (job.Status is DownloadJobStatus.Canceled
                or DownloadJobStatus.Completed
                or DownloadJobStatus.Failed)
            {
                return;
            }

            job.Status = DownloadJobStatus.Failed;
            job.StatusText = "Failed";
            job.LastError = Truncate(error, 160);
        }

        RaiseJobUpdated(job);
        PruneTerminalJobsIfNeeded();
    }

    private void MarkWaitingForNetwork(DownloadQueueItemVm job, string? error)
    {
        lock (_gate)
        {
            if (job.Status is DownloadJobStatus.Canceled
                or DownloadJobStatus.Completed
                or DownloadJobStatus.Failed)
            {
                return;
            }


            if (_paused)
            {
                job.Status = DownloadJobStatus.Paused;
                job.StatusText = "Paused";
            }
            else
            {
                job.Status = DownloadJobStatus.WaitingForNetwork;
                job.StatusText = "Waiting for network";
            }

            job.LastError = string.IsNullOrWhiteSpace(error) ? null : Truncate(error, 160);
            job.Progress = 0;
        }

        RaiseJobUpdated(job);
    }


    private void PruneTerminalJobsIfNeeded()
    {
        const int maxTerminalRetained = 40;
        lock (_gate)
        {

            var terminal = _jobs
                .Where(j => j.Status is DownloadJobStatus.Completed or DownloadJobStatus.Canceled)
                .ToList();
            if (terminal.Count <= maxTerminalRetained)
            {
                return;
            }

            var excess = terminal.Count - maxTerminalRetained;
            var toRemove = terminal
                .OrderBy(j => j.Status == DownloadJobStatus.Completed ? 0 : 1)
                .ThenBy(j => j.EnqueuedAtUtc)
                .Take(excess)
                .ToHashSet();
            _jobs.RemoveAll(j => toRemove.Contains(j));
        }
    }

    private void MarkCanceledOrPaused(DownloadQueueItemVm job)
    {
        lock (_gate)
        {

            if (job.Status is DownloadJobStatus.Canceled or DownloadJobStatus.Completed or DownloadJobStatus.Failed)
            {
                return;
            }

            if (_paused)
            {
                job.Status = DownloadJobStatus.Paused;
                job.StatusText = "Paused";
            }
            else
            {


                job.Status = OfflineSessionPolicy.CanScrapeOnline
                    ? DownloadJobStatus.Queued
                    : DownloadJobStatus.WaitingForNetwork;
                job.StatusText = OfflineSessionPolicy.CanScrapeOnline ? "Queued" : "Waiting for network";
            }

            job.Progress = 0;
        }

        RaiseJobUpdated(job);
    }

    private void OnDownloadProgress(string site, string mangaId, string chapterId, double progress)
    {
        DownloadQueueItemVm? job;
        lock (_gate)
        {
            job = FindActiveNoLock(site, mangaId, chapterId);
            if (job is null)
            {
                return;
            }

            job.Progress = progress;
            if (job.Status == DownloadJobStatus.Running)
            {
                job.StatusText = progress >= 1 ? "Finishing…" : $"{Math.Clamp((int)(progress * 100), 0, 99)}%";
            }
        }

        QueueProgressNotification(job);
    }

    private void OnDownloadState(string site, string mangaId, string chapterId, string state)
    {
        DownloadQueueItemVm? job;
        lock (_gate)
        {
            job = FindActiveNoLock(site, mangaId, chapterId);
            if (job is null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(state) || job.Status != DownloadJobStatus.Running)
            {
                return;
            }

            job.StatusText = state;
        }

        RaiseJobUpdated(job);
    }

    private DownloadQueueItemVm? FindActiveNoLock(string site, string mangaId, string chapterId)
    {
        var key = BuildChapterKey(site, mangaId, chapterId);
        return _jobs.FirstOrDefault(j =>
                   j.Status == DownloadJobStatus.Running &&
                   string.Equals(BuildChapterKey(j.Site, j.MangaId, j.ChapterId), key, StringComparison.OrdinalIgnoreCase))
               ?? _jobs.FirstOrDefault(j =>
                   j.Status == DownloadJobStatus.Paused &&
                   _runningCts.ContainsKey(j.JobId) &&
                   string.Equals(BuildChapterKey(j.Site, j.MangaId, j.ChapterId), key, StringComparison.OrdinalIgnoreCase));
    }

    private void RaiseJobUpdated(DownloadQueueItemVm job)
    {
        RemovePendingProgressNotification(job.JobId);
        DispatchJobUpdated(job, System.Windows.Threading.DispatcherPriority.Normal);
    }

    private void QueueProgressNotification(DownloadQueueItemVm job)
    {
        lock (_progressNotificationGate)
        {
            _pendingProgressNotifications[job.JobId] = job;
            _progressNotificationTimer ??= new Timer(
                static state => ((OfflineDownloadQueue)state!).FlushProgressNotifications(),
                this,
                Timeout.Infinite,
                Timeout.Infinite);
            _progressNotificationTimer.Change(ProgressNotificationIntervalMs, Timeout.Infinite);
        }
    }

    private void RemovePendingProgressNotification(string jobId)
    {
        lock (_progressNotificationGate)
        {
            _pendingProgressNotifications.Remove(jobId);
        }
    }

    private void FlushProgressNotifications()
    {
        List<DownloadQueueItemVm> pending;
        lock (_progressNotificationGate)
        {
            if (_pendingProgressNotifications.Count == 0)
            {
                return;
            }

            pending = _pendingProgressNotifications.Values.ToList();
            _pendingProgressNotifications.Clear();
        }

        foreach (var job in pending)
        {
            DispatchJobUpdated(job, System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private void DispatchJobUpdated(
        DownloadQueueItemVm job,
        System.Windows.Threading.DispatcherPriority priority)
    {
        var handlers = JobUpdated;
        if (handlers is null)
        {
            return;
        }

        PostToUi(() => handlers.Invoke(job), priority, "JobUpdated listener failed");
    }

    private void RaiseQueueChanged()
    {
        var handlers = QueueChanged;
        if (handlers is null)
        {
            return;
        }

        PostToUi(handlers.Invoke, System.Windows.Threading.DispatcherPriority.Normal, "QueueChanged listener failed");
    }

    private static void PostToUi(
        Action invokeHandlers,
        System.Windows.Threading.DispatcherPriority priority,
        string failureMessage)
    {
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is { HasShutdownStarted: false })
            {
                _ = dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        invokeHandlers();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("offline.queue", $"{failureMessage}: {ex.Message}");
                    }
                }), priority);
                return;
            }

            _ = Task.Run(() =>
            {
                try
                {
                    invokeHandlers();
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("offline.queue", $"{failureMessage}: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("offline.queue", $"{failureMessage}: {ex.Message}");
        }
    }

    private void SchedulePersist()
    {
        lock (_gate)
        {
            if (_persistScheduled)
            {

                _persistDirty = true;
                return;
            }

            _persistScheduled = true;
            _persistDirty = false;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(120).ConfigureAwait(false);
                Persist();
            }
            catch (Exception ex)
            {
                AppLogger.Error("offline.queue", "Failed to persist download queue.", ex);
            }
            finally
            {
                var needAgain = false;
                lock (_gate)
                {
                    _persistScheduled = false;


                    if (_persistDirty)
                    {
                        _persistDirty = false;
                        needAgain = true;
                    }
                }

                if (needAgain)
                {
                    SchedulePersist();
                }
            }
        });
    }

    private void Persist()
    {
        QueueFile file;
        lock (_gate)
        {


            var persistJobs = _jobs
                .Where(j => j.Status is not DownloadJobStatus.Completed)
                .OrderBy(j => j.EnqueuedAtUtc)
                .Select(ToDto)
                .ToList();


            foreach (var dto in persistJobs)
            {
                if (dto.Status == DownloadJobStatus.Running)
                {
                    dto.Status = _paused ? DownloadJobStatus.Paused : DownloadJobStatus.Queued;
                    dto.StatusText = _paused ? "Paused" : "Queued";
                    dto.Progress = 0;
                }
            }

            file = new QueueFile
            {
                Version = 1,
                Paused = _paused,
                MaxConcurrency = _maxConcurrency,
                Jobs = persistJobs,
            };
        }

        var path = ProjectPaths.DownloadQueuePath(ProjectPaths.ResolveRepoRoot());
        try
        {
            AtomicFileWriter.WriteJsonAtomic(path, file, JsonOptions, createBackup: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("offline.queue", "Failed to persist download queue.", ex);
        }
    }

    private void Load()
    {
        try
        {
            var path = ProjectPaths.DownloadQueuePath(ProjectPaths.ResolveRepoRoot());
            if (!File.Exists(path))
            {
                return;
            }

            if (!AtomicFileWriter.TryReadJson<QueueFile>(path, JsonOptions, out var file, out var recovered, MaxQueueFileBytes) || file?.Jobs is null)
            {
                return;
            }

            if (recovered)
            {
                AppLogger.Info("offline.queue", "Recovered download queue from .bak backup.");
            }

            lock (_gate)
            {
                _paused = file.Paused;
                _maxConcurrency = Math.Clamp(file.MaxConcurrency <= 0 ? 1 : file.MaxConcurrency, 1, 2);
                _jobs.Clear();
                var loadedJobIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dto in file.Jobs.Take(MaxPersistedQueueJobs))
                {
                    if (!TryNormalizeIdentity(dto.Site, dto.MangaId, dto.ChapterId, out var site, out var mangaId, out var chapterId))
                    {
                        continue;
                    }

                    var jobId = Guid.TryParse(dto.JobId, out var parsedJobId)
                        ? parsedJobId.ToString("N")
                        : Guid.NewGuid().ToString("N");
                    if (!loadedJobIds.Add(jobId))
                    {
                        jobId = Guid.NewGuid().ToString("N");
                        loadedJobIds.Add(jobId);
                    }

                    var status = Enum.IsDefined(typeof(DownloadJobStatus), dto.Status)
                        ? dto.Status
                        : DownloadJobStatus.Queued;
                    status = status is DownloadJobStatus.Running
                        ? (_paused ? DownloadJobStatus.Paused : DownloadJobStatus.Queued)
                        : status;

                    if (status is DownloadJobStatus.Completed)
                    {
                        continue;
                    }

                    if (!OfflineSessionPolicy.CanScrapeOnline && status == DownloadJobStatus.Queued)
                    {
                        status = DownloadJobStatus.WaitingForNetwork;
                    }

                    _jobs.Add(new DownloadQueueItemVm
                    {
                        JobId = jobId,
                        Site = site,
                        MangaId = mangaId,
                        MangaTitle = ClampDisplayText(dto.MangaTitle, MaxTitleLength, mangaId),
                        ChapterId = chapterId,
                        ChapterName = ClampDisplayText(dto.ChapterName, MaxChapterNameLength, chapterId),
                        CoverUrl = ClampOptionalUrl(dto.CoverUrl),
                        Synopsis = ClampDisplayText(dto.Synopsis ?? string.Empty, MaxSynopsisLength),
                        EnqueuedAtUtc = dto.EnqueuedAtUtc == default ? DateTime.UtcNow : dto.EnqueuedAtUtc,
                        Chapter = new ChapterItem
                        {
                            Id = chapterId,
                            Name = ClampDisplayText(dto.Chapter?.Name ?? dto.ChapterName, MaxChapterNameLength, chapterId),
                            IsRead = dto.Chapter?.IsRead ?? false,
                        },
                        Details = new MangaDetails
                        {
                            Id = mangaId,
                            Title = ClampDisplayText(dto.Details?.Title ?? dto.MangaTitle, MaxTitleLength, mangaId),
                            Description = ClampDisplayText(dto.Details?.Description ?? dto.Synopsis ?? string.Empty, MaxSynopsisLength),
                            ImageUrl = ClampOptionalUrl(dto.Details?.ImageUrl ?? dto.CoverUrl) ?? string.Empty,
                            Source = site,
                        },
                        Status = status,
                        StatusText = ClampDisplayText(dto.StatusText, MaxStatusTextLength, status.ToString()),
                        Progress = 0,
                        LastError = ClampOptionalText(dto.LastError, MaxStatusTextLength),
                    });
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("offline.queue", $"Failed to load download queue: {ex.Message}");
        }
    }

    private static JobDto ToDto(DownloadQueueItemVm job) => new()
    {
        JobId = job.JobId,
        Site = job.Site,
        MangaId = job.MangaId,
        MangaTitle = job.MangaTitle,
        ChapterId = job.ChapterId,
        ChapterName = job.ChapterName,
        CoverUrl = job.CoverUrl,
        Synopsis = job.Synopsis,
        EnqueuedAtUtc = job.EnqueuedAtUtc,
        Status = job.Status,
        StatusText = job.StatusText,
        Progress = job.Progress,
        LastError = job.LastError,
        Chapter = job.Chapter,
        Details = job.Details,
    };


    private static bool IsAlreadyDownloaded(string site, string mangaId, string chapterId)
    {
        if (SiteNameHelper.IsLightNovelSite(site))
        {
            return OfflineLightNovelService.Instance.HasChapter(site, mangaId, chapterId);
        }

        if (SiteNameHelper.IsAnimeSite(site))
        {
            return OfflineAnimeService.Instance.HasEpisode(site, mangaId, chapterId);
        }

        return OfflineChapterService.Instance.HasChapter(site, mangaId, chapterId);
    }

    private static string BuildChapterKey(string site, string mangaId, string chapterId) =>
        $"{OfflineChapterService.NormalizeSite(site)}|{(mangaId ?? string.Empty).Trim()}|{(chapterId ?? string.Empty).Trim()}";

    private static DownloadQueueItemVm CreateJob(
        string normalizedSite,
        string mangaId,
        string chapterId,
        MangaDetails details,
        ChapterItem chapter,
        string chapterNameFallback)
    {
        var canScrape = OfflineSessionPolicy.CanScrapeOnline;
        return new DownloadQueueItemVm
        {
            Site = normalizedSite,
            MangaId = mangaId,
            MangaTitle = ClampDisplayText(details.Title ?? chapter.Name ?? mangaId, MaxTitleLength),
            ChapterId = chapterId,
            ChapterName = ClampDisplayText(chapter.Name, MaxChapterNameLength, chapterNameFallback),
            CoverUrl = ClampOptionalUrl(details.ImageUrl),
            Synopsis = ClampDisplayText(details.Description ?? string.Empty, MaxSynopsisLength),
            Chapter = CloneChapter(chapter, chapterId),
            Details = CloneDetails(details, normalizedSite, mangaId),
            Status = canScrape ? DownloadJobStatus.Queued : DownloadJobStatus.WaitingForNetwork,
            StatusText = canScrape ? "Queued" : "Waiting for network",
            Progress = 0,
        };
    }

    private bool HasActiveJobNoLock(string key) =>
        _jobs.Any(j =>
            j.IsActive &&
            string.Equals(BuildChapterKey(j.Site, j.MangaId, j.ChapterId), key, StringComparison.OrdinalIgnoreCase));

    private static ChapterItem CloneChapter(ChapterItem c, string chapterId) => new()
    {
        Id = chapterId,
        Name = ClampDisplayText(c.Name, MaxChapterNameLength, chapterId),
        IsRead = c.IsRead,
    };

    private static MangaDetails CloneDetails(MangaDetails d, string site, string mangaId) => new()
    {
        Id = mangaId,
        Title = ClampDisplayText(d.Title, MaxTitleLength, mangaId),
        Description = ClampDisplayText(d.Description, MaxSynopsisLength),
        ImageUrl = ClampOptionalUrl(d.ImageUrl) ?? string.Empty,
        Source = site,
    };

    private static bool TryNormalizeIdentity(
        string? siteInput,
        string? mangaIdInput,
        string? chapterIdInput,
        out string site,
        out string mangaId,
        out string chapterId)
    {
        site = (siteInput ?? string.Empty).Trim();
        mangaId = (mangaIdInput ?? string.Empty).Trim();
        chapterId = (chapterIdInput ?? string.Empty).Trim();
        return site.Length is > 0 and <= MaxSiteLength
            && mangaId.Length is > 0 and <= MaxIdLength
            && chapterId.Length is > 0 and <= MaxIdLength;
    }

    private static string ClampDisplayText(string? value, int maximumLength, string fallback = "")
    {
        var normalized = (value ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            return fallback;
        }

        return normalized.Length <= maximumLength
            ? normalized
            : normalized[..maximumLength];
    }

    private static string? ClampOptionalText(string? value, int maximumLength)
    {
        var normalized = ClampDisplayText(value, maximumLength);
        return normalized.Length == 0 ? null : normalized;
    }

    private static string? ClampOptionalUrl(string? value)
    {
        var normalized = (value ?? string.Empty).Trim();
        return normalized.Length is > 0 and <= MaxCoverUrlLength ? normalized : null;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed class QueueFile
    {
        public int Version { get; set; } = 1;
        public bool Paused { get; set; }
        public int MaxConcurrency { get; set; } = 1;
        public List<JobDto> Jobs { get; set; } = [];
    }

    private sealed class JobDto
    {
        public string JobId { get; set; } = string.Empty;
        public string Site { get; set; } = string.Empty;
        public string MangaId { get; set; } = string.Empty;
        public string MangaTitle { get; set; } = string.Empty;
        public string ChapterId { get; set; } = string.Empty;
        public string ChapterName { get; set; } = string.Empty;
        public string? CoverUrl { get; set; }
        public string? Synopsis { get; set; }
        public DateTime EnqueuedAtUtc { get; set; }
        public DownloadJobStatus Status { get; set; }
        public string StatusText { get; set; } = string.Empty;
        public double Progress { get; set; }
        public string? LastError { get; set; }
        public ChapterItem? Chapter { get; set; }
        public MangaDetails? Details { get; set; }
    }
}
