using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;

namespace Nf10.Desktop.Services.Ambient;


internal sealed class AmbientTelemetryLogger
{
    public static AmbientTelemetryLogger Instance { get; } = new();

    public bool IsEnabled { get; set; } = true;


    private const int MaxRoutineInMemoryRecords = 20_000;
    private const int MaxAnomalyInMemoryRecords = 512;
    private const long MaxPersistentLogBytes = 10 * 1024 * 1024;
    private readonly object _lock = new();
    private readonly Queue<TransitionRecord> _routineRecords = new();
    private readonly List<TransitionRecord> _anomalyRecords = new();
    private readonly ConcurrentQueue<(string Path, string Line)> _pendingFileLines = new();
    private int _pendingFileLineCount;
    private int _fileFlushActive;
    private string? _logFilePath;
    private bool _persistentCaptureTruncated;

    internal sealed record TransitionRecord
    {
        [JsonPropertyName("timestamp")]
        public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;

        [JsonPropertyName("chapter")]
        public string ChapterId { get; init; } = "";

        [JsonPropertyName("event")]
        public string EventType { get; init; } = "";

        [JsonPropertyName("from_panel")]
        public string? FromPanel { get; init; }

        [JsonPropertyName("to_panel")]
        public string? ToPanel { get; init; }

        [JsonPropertyName("delta_e_oklab")]
        public double DeltaEOklab { get; init; }

        [JsonPropertyName("duration_ms")]
        public int DurationMs { get; init; }

        [JsonPropertyName("elapsed_ms")]
        public double ElapsedMs { get; init; }

        [JsonPropertyName("progress")]
        public double Progress { get; init; }

        [JsonPropertyName("scroll_offset")]
        public double ScrollOffset { get; init; }

        [JsonPropertyName("scroll_velocity")]
        public double ScrollVelocity { get; init; }

        [JsonPropertyName("displayed_dominant_hex")]
        public string DisplayedDominantHex { get; init; } = "";

        [JsonPropertyName("target_dominant_hex")]
        public string TargetDominantHex { get; init; } = "";

        [JsonPropertyName("is_crossfading_texture")]
        public bool IsCrossfadingTexture { get; init; }

        [JsonPropertyName("texture_blend")]
        public double TextureBlend { get; init; }

        [JsonPropertyName("current_visible_fraction")]
        public double CurrentVisibleFraction { get; init; }

        [JsonPropertyName("next_visible_fraction")]
        public double NextVisibleFraction { get; init; }

        [JsonPropertyName("distance_to_next_px")]
        public double DistanceToNextPixels { get; init; }

        [JsonPropertyName("decision")]
        public string Decision { get; init; } = "";

        [JsonPropertyName("anomalies")]
        public List<string> Anomalies { get; init; } = new();
    }

    private AmbientTelemetryLogger()
    {
        TryRemoveOversizedPersistentCapture(Path.Combine(
            AppDataPaths.LocalApplicationData,
            "NF10",
            "logs",
            "ambient_transitions.jsonl"));
    }

    public void SetLogFilePath(string? path)
    {
        lock (_lock)
        {
            TryRemoveOversizedPersistentCapture(path);
            _logFilePath = path;
            _persistentCaptureTruncated = false;
            ClearRecordsLocked();
        }
    }

    internal static bool TryRemoveOversizedPersistentCapture(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= MaxPersistentLogBytes)
                return false;


            info.Delete();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            ClearRecordsLocked();
        }
    }

    public IReadOnlyList<TransitionRecord> GetRecords()
    {
        lock (_lock)
        {
            var snapshot = new TransitionRecord[_anomalyRecords.Count + _routineRecords.Count];
            _anomalyRecords.CopyTo(snapshot, 0);
            _routineRecords.CopyTo(snapshot, _anomalyRecords.Count);
            return snapshot;
        }
    }

    public void RecordTransitionStep(
        string chapterId,
        string eventType,
        string? fromPanel,
        string? toPanel,
        AmbientPalette displayed,
        AmbientPalette target,
        double scrollOffset,
        double scrollVelocity,
        int durationMs,
        double elapsedMs,
        double progress,
        bool isCrossfadingTexture,
        double textureBlend,
        bool isDirectCommit = false)
    {
        if (!IsEnabled) return;

        double deltaE = AmbientColorEngine.OklabPaletteDistance(displayed, target);
        var anomalies = new List<string>();


        if (deltaE > 5.0 && elapsedMs < 50.0 && progress >= 0.95 && !isDirectCommit)
        {
            anomalies.Add("instant_palette_snap");
        }


        if (isDirectCommit && deltaE > 4.0)
        {
            anomalies.Add("direct_commit_bypass");
        }

        var record = new TransitionRecord
        {
            TimestampUtc = DateTime.UtcNow,
            ChapterId = chapterId,
            EventType = eventType,
            FromPanel = SanitizePanelIdentity(fromPanel),
            ToPanel = SanitizePanelIdentity(toPanel),
            DeltaEOklab = Math.Round(deltaE, 2),
            DurationMs = durationMs,
            ElapsedMs = Math.Round(elapsedMs, 1),
            Progress = Math.Round(progress, 3),
            ScrollOffset = Math.Round(scrollOffset, 1),
            ScrollVelocity = Math.Round(scrollVelocity, 1),
            DisplayedDominantHex = ColorToHex(displayed.DominantLeft),
            TargetDominantHex = ColorToHex(target.DominantLeft),
            IsCrossfadingTexture = isCrossfadingTexture,
            TextureBlend = Math.Round(textureBlend, 3),
            Anomalies = anomalies,
        };

        string? persistPath;
        lock (_lock)
        {
            persistPath = AddRecordLocked(record);
        }

        if (persistPath is not null)
            EnqueueFileLine(persistPath, record);
    }

    public void RecordPanelDecision(
        AmbientPanelTrackingDecision tracking,
        string decision,
        double deltaE,
        int durationMs,
        double scrollOffset,
        double scrollVelocity)
    {
        if (!IsEnabled) return;

        var record = new TransitionRecord
        {
            TimestampUtc = DateTime.UtcNow,
            EventType = "panel_decision",
            FromPanel = SanitizePanelIdentity(tracking.CurrentUrl),
            ToPanel = SanitizePanelIdentity(tracking.NextUrl),
            DeltaEOklab = Math.Round(deltaE, 2),
            DurationMs = durationMs,
            ScrollOffset = Math.Round(scrollOffset, 1),
            ScrollVelocity = Math.Round(scrollVelocity, 1),
            CurrentVisibleFraction = Math.Round(tracking.CurrentVisibleFraction, 3),
            NextVisibleFraction = Math.Round(tracking.NextVisibleFraction, 3),
            DistanceToNextPixels = Math.Round(tracking.DistanceToNextPixels, 1),
            Decision = decision,
        };

        string? persistPath;
        lock (_lock)
        {
            persistPath = AddRecordLocked(record);
        }

        if (persistPath is not null)
            EnqueueFileLine(persistPath, record);
    }

    private string? AddRecordLocked(TransitionRecord record)
    {
        if (record.Anomalies.Count > 0)
        {
            if (_anomalyRecords.Count >= MaxAnomalyInMemoryRecords)
                _anomalyRecords.RemoveAt(0);
            _anomalyRecords.Add(record);
        }
        else
        {
            if (_routineRecords.Count >= MaxRoutineInMemoryRecords)
                _routineRecords.Dequeue();
            _routineRecords.Enqueue(record);
        }

        if (string.IsNullOrWhiteSpace(_logFilePath) || _persistentCaptureTruncated)
            return null;

        return _logFilePath;
    }

    private void EnqueueFileLine(string path, TransitionRecord record)
    {
        // Serialized off the lock: records are immutable once built, and the
        // queue below is lock-free, so recorders never wait on JSON + IO state.
        string line;
        try
        {
            line = JsonSerializer.Serialize(record) + Environment.NewLine;
        }
        catch
        {
            return;
        }

        if (Interlocked.Increment(ref _pendingFileLineCount) <= MaxRoutineInMemoryRecords)
        {
            _pendingFileLines.Enqueue((path, line));
            if (Interlocked.CompareExchange(ref _fileFlushActive, 1, 0) == 0)
            {
                _ = Task.Run(FlushPendingFileLines);
            }
        }
        else
        {
            Interlocked.Decrement(ref _pendingFileLineCount);
        }
    }

    private void FlushPendingFileLines()
    {
        try
        {
            // One open stream per path run instead of a stat + open + append + close
            // per line. The per-line cap check and drop-the-rest truncation match
            // the previous behavior; only the syscalls are batched.
            string? openPath = null;
            FileStream? stream = null;
            long currentSize = 0;
            try
            {
                while (_pendingFileLines.TryDequeue(out var pending))
                {
                    Interlocked.Decrement(ref _pendingFileLineCount);
                    try
                    {
                        if (!string.Equals(openPath, pending.Path, StringComparison.Ordinal))
                        {
                            stream?.Dispose();
                            stream = null;
                            var directory = Path.GetDirectoryName(pending.Path);
                            if (!string.IsNullOrWhiteSpace(directory))
                                Directory.CreateDirectory(directory);
                            currentSize = File.Exists(pending.Path) ? new FileInfo(pending.Path).Length : 0;
                            openPath = pending.Path;
                        }

                        var bytes = Encoding.UTF8.GetBytes(pending.Line);
                        if (currentSize + bytes.Length > MaxPersistentLogBytes)
                        {
                            lock (_lock)
                            {
                                _persistentCaptureTruncated = true;
                            }

                            while (_pendingFileLines.TryDequeue(out _))
                            {
                                Interlocked.Decrement(ref _pendingFileLineCount);
                            }

                            return;
                        }

                        stream ??= new FileStream(
                            openPath!,
                            FileMode.Append,
                            FileAccess.Write,
                            FileShare.Read,
                            bufferSize: 4096,
                            FileOptions.SequentialScan);
                        stream.Write(bytes, 0, bytes.Length);
                        currentSize += bytes.Length;
                    }
                    catch
                    {
                        try { stream?.Dispose(); } catch { }
                        stream = null;
                        openPath = null;
                    }
                }
            }
            finally
            {
                try { stream?.Dispose(); } catch { }
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _fileFlushActive, 0);
            if (!_pendingFileLines.IsEmpty && Interlocked.CompareExchange(ref _fileFlushActive, 1, 0) == 0)
            {
                _ = Task.Run(FlushPendingFileLines);
            }
        }
    }

    private void ClearRecordsLocked()
    {
        _routineRecords.Clear();
        _anomalyRecords.Clear();
    }

    private static string ColorToHex(Color color)
        => $"#{color.R:X2}{color.G:X2}{color.B:X2}";


    private static readonly ConcurrentDictionary<string, string?> SanitizedPanelCache = new(StringComparer.Ordinal);
    private const int MaxSanitizedPanelEntries = 1024;

    internal static string? SanitizePanelIdentity(string? panel)
    {
        if (string.IsNullOrWhiteSpace(panel))
        {
            return panel;
        }

        // Pure function of the URL, called per transition step for the same few
        // panels. Bounded cache; a clear just recomputes a fingerprint.
        if (SanitizedPanelCache.TryGetValue(panel, out var cached))
            return cached;
        var sanitized = SanitizePanelIdentityCore(panel);
        if (SanitizedPanelCache.Count > MaxSanitizedPanelEntries)
            SanitizedPanelCache.Clear();
        SanitizedPanelCache[panel] = sanitized;
        return sanitized;
    }

    private static string? SanitizePanelIdentityCore(string panel)
    {
        if (!Uri.TryCreate(panel, UriKind.Absolute, out var uri))
        {
            return panel;
        }

        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(panel)))[..12];
        if (uri.IsFile)
        {
            return $"local#{fingerprint}";
        }

        if (!string.IsNullOrWhiteSpace(uri.Host))
        {
            var authority = uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}";
            return $"{uri.Scheme}://{authority}#{fingerprint}";
        }

        return $"{uri.Scheme}#{fingerprint}";
    }
}
