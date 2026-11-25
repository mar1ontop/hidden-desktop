using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;

namespace Nf10.Desktop.Services;

internal sealed record SourceHealthSnapshot(
    string Site,
    string SourceClassLabel,
    int SampleCount,
    double AverageLatencyMs,
    double ErrorRatePercent,
    bool CloudflareLikelyRequired,
    bool IsDegraded,
    DateTime LastUpdatedUtc,
    double LastLatencyMs,
    double P95LatencyMs,
    int SuccessCount);

internal sealed class SourceHealthService
{
    private const int MaxSamplesPerSource = 40;
    private static readonly TimeSpan SampleTtl = TimeSpan.FromMinutes(20);

    private readonly ConcurrentDictionary<string, SourceMetricsWindow> _windows = new(StringComparer.OrdinalIgnoreCase);

    public void RecordSuccess(string site, TimeSpan latency)
    {
        Record(site, latency, succeeded: true, canceled: false, cloudflareLikelyFailure: false);
    }

    public void RecordFailure(string site, TimeSpan latency, Exception ex)
    {
        Record(site, latency, succeeded: false, canceled: false, cloudflareLikelyFailure: IsCloudflareLikelyFailure(ex));
    }

    public void RecordCancellation(string site, TimeSpan latency)
    {

        Record(site, latency, succeeded: true, canceled: true, cloudflareLikelyFailure: false);
    }

    public SourceHealthSnapshot GetSnapshot(string site)
    {
        var normalized = NormalizeSite(site);
        if (string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
        {
            return BuildAggregateSnapshot();
        }

        if (!_windows.TryGetValue(normalized, out var window))
        {
            return CreateEmptySnapshot(normalized);
        }

        return window.CreateSnapshot(normalized);
    }

    private void Record(string site, TimeSpan latency, bool succeeded, bool canceled, bool cloudflareLikelyFailure)
    {
        var normalized = NormalizeSite(site);
        var metric = new SourceMetric(
            DateTime.UtcNow,
            Math.Max(0, latency.TotalMilliseconds),
            succeeded,
            canceled,
            cloudflareLikelyFailure);

        var window = _windows.GetOrAdd(normalized, static _ => new SourceMetricsWindow(MaxSamplesPerSource, SampleTtl));
        window.Add(metric);
    }

    private SourceHealthSnapshot BuildAggregateSnapshot()
    {
        var snapshots = new List<SourceHealthSnapshot>();
        foreach (var pair in _windows)
        {
            var snapshot = pair.Value.CreateSnapshot(pair.Key);
            if (snapshot.SampleCount > 0)
            {
                snapshots.Add(snapshot);
            }
        }

        if (snapshots.Count == 0)
        {
            return CreateEmptySnapshot("all");
        }

        var weightedSamples = snapshots.Sum(s => s.SampleCount);
        var averageLatency = snapshots.Sum(s => s.AverageLatencyMs * s.SampleCount) / Math.Max(1, weightedSamples);
        var errorRate = snapshots.Sum(s => s.ErrorRatePercent * s.SampleCount) / Math.Max(1, weightedSamples);
        var cloudflareLikely = snapshots.Any(s => s.CloudflareLikelyRequired);
        var degraded = snapshots.Count(s => s.IsDegraded) >= Math.Max(1, snapshots.Count / 2);
        var latest = snapshots.Max(s => s.LastUpdatedUtc);

        return new SourceHealthSnapshot(
            "all",
            "aggregate",
            weightedSamples,
            averageLatency,
            errorRate,
            cloudflareLikely,
            degraded,
            latest,
            averageLatency,
            0,
            (int)Math.Round(weightedSamples * (100 - errorRate) / 100));
    }

    private static SourceHealthSnapshot CreateEmptySnapshot(string site)
    {
        var profile = SourceProfiles.GetSearchProfile(site);
        return new SourceHealthSnapshot(
            site,
            profile.TierLabel,
            0,
            0,
            0,
            profile.CloudflareProne,
            false,
            DateTime.MinValue,
            0,
            0,
            0);
    }

    private static string NormalizeSite(string? site)
    {
        if (SiteNameHelper.TryNormalizeSite(site, out var normalized))
        {
            return normalized;
        }

        var loose = SiteNameHelper.NormalizeLooseTag(site);
        return string.IsNullOrWhiteSpace(loose) ? "all" : loose;
    }

    private static bool IsCloudflareLikelyFailure(Exception ex)
        => UiCopy.LooksLikeCloudflareFailure(ex);

    private sealed record SourceMetric(
        DateTime TimestampUtc,
        double LatencyMs,
        bool Succeeded,
        bool Canceled,
        bool CloudflareLikelyFailure);

    private sealed class SourceMetricsWindow
    {
        private readonly int _maxSamples;
        private readonly TimeSpan _sampleTtl;
        private readonly Queue<SourceMetric> _metrics = new();
        private readonly object _gate = new();

        public SourceMetricsWindow(int maxSamples, TimeSpan sampleTtl)
        {
            _maxSamples = maxSamples;
            _sampleTtl = sampleTtl;
        }

        public void Add(SourceMetric metric)
        {
            lock (_gate)
            {
                _metrics.Enqueue(metric);
                PruneLocked(metric.TimestampUtc);
            }
        }

        public SourceHealthSnapshot CreateSnapshot(string site)
        {
            List<SourceMetric> metricsCopy;
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                PruneLocked(now);
                metricsCopy = _metrics.ToList();
            }

            if (metricsCopy.Count == 0)
            {
                return CreateEmptySnapshot(site);
            }

            var profileForSite = SourceProfiles.GetSearchProfile(site);
            var measured = metricsCopy.Where(static m => !m.Canceled).ToList();
            var sampleCount = measured.Count;
            var failures = measured.Count(static m => !m.Succeeded);
            var errorRate = sampleCount == 0 ? 0 : failures * 100d / sampleCount;

            var latencyPool = measured.Where(static m => m.Succeeded).Select(static m => m.LatencyMs).ToList();
            if (latencyPool.Count == 0)
            {
                latencyPool = measured.Select(static m => m.LatencyMs).ToList();
            }

            var averageLatency = latencyPool.Count == 0 ? 0 : latencyPool.Average();
            var cloudflareLikely = profileForSite.CloudflareProne || measured.Any(static m => !m.Succeeded && m.CloudflareLikelyFailure);
            var degradedThresholdMs = profileForSite.Tier switch
            {
                SourceClassTier.Fast => 1850,
                SourceClassTier.Standard => 2400,
                SourceClassTier.Heavy => 3200,
                _ => 3600,
            };

            var degraded = sampleCount >= 4 && (errorRate >= 35 || averageLatency >= degradedThresholdMs);
            var latest = metricsCopy.Max(static m => m.TimestampUtc);

            double lastLatency = measured.Count > 0 ? measured[^1].LatencyMs : 0;
            double p95Latency = 0;
            if (latencyPool.Count > 0)
            {
                var sorted = latencyPool.OrderBy(x => x).ToList();
                int idx = Math.Max(0, (int)Math.Ceiling(0.95 * sorted.Count) - 1);
                p95Latency = sorted[Math.Min(idx, sorted.Count - 1)];
            }
            var successCount = measured.Count(static m => m.Succeeded);

            return new SourceHealthSnapshot(
                site,
                profileForSite.TierLabel,
                sampleCount,
                averageLatency,
                errorRate,
                cloudflareLikely,
                degraded,
                latest,
                lastLatency,
                p95Latency,
                successCount);
        }

        private void PruneLocked(DateTime nowUtc)
        {
            while (_metrics.Count > _maxSamples)
            {
                _metrics.Dequeue();
            }

            while (_metrics.Count > 0 && nowUtc - _metrics.Peek().TimestampUtc > _sampleTtl)
            {
                _metrics.Dequeue();
            }
        }
    }
}
