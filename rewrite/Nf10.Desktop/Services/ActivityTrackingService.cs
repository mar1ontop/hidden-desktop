using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nf10.Core.Models;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop.Services;

public sealed class ActivityTrackingService
{
    public const string BucketReading = "reading";
    public const string BucketWatching = "watching";
    public const string EventCompletion = "completion";
    public const string EventDropoff = "dropoff";
    public const string EventPlayback = "playback";
    public const string EventSearch = "search";
    public const string EventSourceSwitch = "source_switch";
    public const string EventDownload = "download";
    public const string EventBookmark = "bookmark";

    internal readonly record struct ActivityEventDraft(
        string Bucket,
        string EventType,
        string Site,
        string SeriesId,
        string ItemId,
        string ItemName,
        int? ProgressPercent,
        double? PlaybackSpeed,
        string SubtitleLanguage,
        string Detail,
        DateTime OccurredUtc);

    private static readonly Lazy<ActivityTrackingService> InstanceFactory = new(() => new ActivityTrackingService());
    public static ActivityTrackingService Instance => InstanceFactory.Value;

    private readonly object _gate = new();
    private readonly List<ActivityEventDraft> _pending = [];
    private string? _ownerUserId;
    private int _flushScheduled;
    private int _consecutiveFailures;
    private bool _pauseUntilNextEvent;

    private ActivityTrackingService()
    {
        SupabaseApiService.Instance.AuthStateChanged += OnAuthStateChanged;
        OfflineSessionPolicy.LocalOnlyModeChanged += OnLocalOnlyModeChanged;
    }

    public static string BucketForMode(AppMediaMode mode) =>
        mode == AppMediaMode.Anime ? BucketWatching : BucketReading;

    public static string BucketForSite(string? site) =>
        SiteNameHelper.IsAnimeSite(site) ? BucketWatching : BucketReading;

    public static string CompletionOrDropoff(int? progressPercent) =>
        progressPercent >= 95 ? EventCompletion : EventDropoff;

    public void Record(
        string bucket,
        string eventType,
        string? site = null,
        string? seriesId = null,
        string? itemId = null,
        string? itemName = null,
        int? progressPercent = null,
        double? playbackSpeed = null,
        string? subtitleLanguage = null,
        string? detail = null)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode || !SupabaseApiService.Instance.HasRefreshableSession())
        {
            return;
        }

        var userId = SupabaseApiService.Instance.CurrentUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            return;
        }

        if (bucket is not (BucketReading or BucketWatching))
        {
            return;
        }

        if (eventType is not (
            EventCompletion or EventDropoff or EventPlayback or EventSearch
            or EventSourceSwitch or EventDownload or EventBookmark))
        {
            return;
        }

        int? percent = progressPercent is >= 0 and <= 100 ? progressPercent : null;
        double? speed = playbackSpeed is >= 0.25 and <= 4
            ? Math.Round(playbackSpeed.Value, 2)
            : null;

        var draft = new ActivityEventDraft(
            bucket,
            eventType,
            Clip(site, 64),
            Clip(seriesId, 256),
            Clip(itemId, 256),
            Clip(itemName, 256),
            percent,
            speed,
            Clip(subtitleLanguage, 32),
            Clip(detail, 256),
            DateTime.UtcNow);

        lock (_gate)
        {
            if (!string.Equals(_ownerUserId, userId, StringComparison.Ordinal))
            {
                _pending.Clear();
                _ownerUserId = userId;
            }

            _pending.Add(draft);
            if (_pending.Count > 200)
            {
                _pending.RemoveRange(0, _pending.Count - 200);
            }

            _pauseUntilNextEvent = false;
        }

        ScheduleFlush();
    }

    private void OnAuthStateChanged(bool isLoggedIn)
    {
        if (!isLoggedIn)
        {
            DropQueue();
            return;
        }

        var userId = SupabaseApiService.Instance.CurrentUserId;
        lock (_gate)
        {
            if (string.Equals(_ownerUserId, userId, StringComparison.Ordinal))
            {
                return;
            }

            _pending.Clear();
            _ownerUserId = string.IsNullOrWhiteSpace(userId) ? null : userId;
            _consecutiveFailures = 0;
            _pauseUntilNextEvent = false;
        }
    }

    private void OnLocalOnlyModeChanged(bool enabled)
    {
        if (enabled || _pauseUntilNextEvent)
        {
            return;
        }

        lock (_gate)
        {
            if (_pending.Count == 0 || string.IsNullOrWhiteSpace(_ownerUserId))
            {
                return;
            }
        }

        ScheduleFlush();
    }

    private void DropQueue()
    {
        lock (_gate)
        {
            _pending.Clear();
            _ownerUserId = null;
            _consecutiveFailures = 0;
            _pauseUntilNextEvent = false;
        }
    }

    private void ScheduleFlush()
    {
        if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var pause = false;
            try
            {
                await Task.Delay(1500).ConfigureAwait(false);
                pause = await FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("analytics", $"Activity flush failed: {ex.Message}");
                pause = true;
            }
            finally
            {
                Interlocked.Exchange(ref _flushScheduled, 0);
                var more = false;
                lock (_gate)
                {
                    more = !pause && !_pauseUntilNextEvent && _pending.Count > 0;
                }

                if (more)
                {
                    ScheduleFlush();
                }
            }
        });
    }

    private async Task<bool> FlushAsync()
    {
        List<ActivityEventDraft> batch;
        string owner;
        lock (_gate)
        {
            if (_pauseUntilNextEvent || _pending.Count == 0 || string.IsNullOrWhiteSpace(_ownerUserId))
            {
                return false;
            }

            owner = _ownerUserId;
            var count = Math.Min(20, _pending.Count);
            batch = _pending.GetRange(0, count);
            _pending.RemoveRange(0, count);
        }

        if (!string.Equals(SupabaseApiService.Instance.CurrentUserId, owner, StringComparison.Ordinal))
        {
            return false;
        }

        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            lock (_gate)
            {
                if (string.Equals(_ownerUserId, owner, StringComparison.Ordinal))
                {
                    _pending.InsertRange(0, batch);
                    if (_pending.Count > 200)
                    {
                        _pending.RemoveRange(0, _pending.Count - 200);
                    }
                }
            }

            return true;
        }

        var saved = await SupabaseApiService.Instance.LogActivityEventsAsync(owner, batch).ConfigureAwait(false);
        lock (_gate)
        {
            if (!string.Equals(_ownerUserId, owner, StringComparison.Ordinal))
            {
                return false;
            }

            if (saved)
            {
                _consecutiveFailures = 0;
                return false;
            }

            _pending.InsertRange(0, batch);
            if (_pending.Count > 200)
            {
                _pending.RemoveRange(0, _pending.Count - 200);
            }

            _consecutiveFailures++;
            if (_consecutiveFailures < 3)
            {
                return false;
            }

            _pauseUntilNextEvent = true;
            AppLogger.Warn("analytics", "Paused activity upload after repeated save failures.");
            return true;
        }
    }

    private static string Clip(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
