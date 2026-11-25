using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nf10.Desktop.Services;

[assembly: InternalsVisibleTo("Nf10.Desktop.E2ETests")]
[assembly: InternalsVisibleTo("Nf10.Desktop.PhysicsTests")]

namespace Nf10.Desktop;

internal static class PerfTelemetry
{
    private const int MaxMetricKeys = 64;
    private const int MaxMetricNameLength = 64;

    private sealed class MetricSnapshot
    {
        internal long Count;
        internal double LastMs;
        internal double MeanMs;
        internal double MaxMs;
    }

    private sealed class PerfScope : IDisposable
    {
        private readonly string _metric;
        private readonly Stopwatch _stopwatch;
        private bool _disposed;

        internal PerfScope(string metric)
        {
            _metric = metric;
            _stopwatch = Stopwatch.StartNew();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stopwatch.Stop();
            Record(_metric, _stopwatch.Elapsed.TotalMilliseconds);
        }
    }

    private static readonly object Sync = new();
    private static readonly Dictionary<string, MetricSnapshot> Metrics = new(StringComparer.OrdinalIgnoreCase);

    internal static IDisposable Track(string metric)
    {
        if (!TryNormalizeMetric(metric, out var normalizedMetric))
        {
            return NoOpScope.Instance;
        }

        return new PerfScope(normalizedMetric);
    }

    internal static void Record(string metric, double elapsedMs)
    {
        if (!TryNormalizeMetric(metric, out var normalizedMetric) || elapsedMs < 0)
        {
            return;
        }

        string? perfLogLine = null;
        string? droppedMetric = null;

        lock (Sync)
        {
            if (!Metrics.TryGetValue(normalizedMetric, out var snapshot))
            {
                if (Metrics.Count >= MaxMetricKeys)
                {
                    droppedMetric = normalizedMetric;
                }
                else
                {
                    snapshot = new MetricSnapshot();
                    Metrics[normalizedMetric] = snapshot;
                }
            }

            if (snapshot is not null)
            {
                snapshot.Count++;
                snapshot.LastMs = elapsedMs;
                snapshot.MaxMs = Math.Max(snapshot.MaxMs, elapsedMs);
                snapshot.MeanMs += (elapsedMs - snapshot.MeanMs) / snapshot.Count;

                if (snapshot.Count % 10 == 0)
                {
                    perfLogLine = $"[perf] {normalizedMetric}: last={snapshot.LastMs:0.0}ms avg={snapshot.MeanMs:0.0}ms max={snapshot.MaxMs:0.0}ms n={snapshot.Count}";
                }
            }
        }

        if (droppedMetric != null)
        {
            AppLogger.Debug("perf", $"MaxMetricKeys ({MaxMetricKeys}) exceeded; dropping metric '{droppedMetric}'.");
        }

        if (perfLogLine != null)
        {
            AppLogger.Debug("perf", perfLogLine.Replace("[perf] ", string.Empty, StringComparison.Ordinal));
        }
    }

    internal static string SnapshotInline(params string[] metrics)
    {
        if (metrics.Length == 0)
        {
            return string.Empty;
        }

        lock (Sync)
        {
            var parts = new List<string>(metrics.Length);
            foreach (var metric in metrics)
            {
                if (string.IsNullOrWhiteSpace(metric) || !Metrics.TryGetValue(metric, out var value))
                {
                    continue;
                }

                parts.Add($"{metric} last {value.LastMs:0}ms avg {value.MeanMs:0}ms");
            }

            return parts.Count == 0 ? string.Empty : string.Join(" | ", parts);
        }
    }

    private static bool TryNormalizeMetric(string? metric, out string normalizedMetric)
    {
        normalizedMetric = metric?.Trim() ?? string.Empty;
        if (normalizedMetric.Length == 0 || normalizedMetric.Length > MaxMetricNameLength)
        {
            return false;
        }

        foreach (var ch in normalizedMetric)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '.' && ch != '_' && ch != '-')
            {
                return false;
            }
        }

        return true;
    }

    private sealed class NoOpScope : IDisposable
    {
        internal static readonly NoOpScope Instance = new();

        private NoOpScope()
        {
        }

        public void Dispose()
        {
        }
    }
}
