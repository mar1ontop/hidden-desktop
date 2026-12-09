using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Nf10.Desktop.Utilities;
using SherpaOnnx;

namespace Nf10.Desktop.Services;

public sealed class NarratorVoice
{
    public NarratorVoice(string id, string name, string kind, int speakerId)
    {
        Id = id;
        Name = name;
        Kind = kind;
        SpeakerId = speakerId;
    }

    public string Id { get; }
    public string Name { get; }
    public string Kind { get; }
    public int SpeakerId { get; }

    public string PreviewLine => $"Hi, I'm {Name}. I'll read this chapter for you.";
}

public readonly struct NarrationChunk
{
    public NarrationChunk(string text, bool pauseBefore)
    {
        Text = text;
        PauseBefore = pauseBefore;
    }

    public string Text { get; }
    public bool PauseBefore { get; }
}

public readonly struct NarrationCue
{
    public NarrationCue(int chunkIndex, string text, TimeSpan position, TimeSpan duration)
    {
        ChunkIndex = chunkIndex;
        Text = text ?? string.Empty;
        Position = position;
        Duration = duration;
    }

    public int ChunkIndex { get; }
    public string Text { get; }
    public TimeSpan Position { get; }
    public TimeSpan Duration { get; }
}

public static class LightNovelNarrator
{
    public const string ModelUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-multi-lang-v1_0.tar.bz2";

    public const long ModelArchiveSizeBytes = 349_886_476;

    private const int MaxDownloadBytes = 800 * 1024 * 1024;
    private const int MaxDownloadAttempts = 4;
    private const long EstimatedUnpackedModelBytes = 512L * 1024 * 1024;
    private const long MaxCachedSpeechBytes = 32L * 1024 * 1024;
    private const int ChunkCharacters = 420;
    internal const int CrossChapterPrefetchChunkCount = 3;

    /// <summary>
    /// Clips synthesized before the first word when the chapter is long enough.
    /// Two is not enough: a slow later paragraph still opens an 8 second hole.
    /// </summary>
    private const int OpeningBufferFloor = 4;

    /// <summary>Stop growing the opening buffer so Listen does not synthesize the whole chapter.</summary>
    private const int OpeningBufferCap = 6;

    private const int MaxBufferedSpeechClips = OpeningBufferCap;

    /// <summary>An unseen paragraph can still take about this long. Pull it into the opening buffer when playback slack cannot cover it.</summary>
    private const double UnseenSynthBudgetSeconds = 10;

    private static readonly Regex SpeechEncodedTagRegex = new(
        @"&lt;.*?&gt;",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SpeechTagRegex = new(
        @"</?[A-Za-z][^>]*>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex SpeechQuoteRegex = new(
        "[\"“”„«»‹›`<>\uFF02\u301D\u301E\u301F\u300C\u300D\u300E\u300F\u300A\u300B\u3008\u3009\uFF1C\uFF1E]",
        RegexOptions.Compiled);

    /// <summary>Opening or closing apostrophes. An apostrophe inside a word, as in don't, stays.</summary>
    private static readonly Regex SpeechLooseQuoteRegex = new(
        @"(?<![\p{L}\p{N}])['’‘]+|['’‘]+(?![\p{L}\p{N}])",
        RegexOptions.Compiled);

    // Compiled + shared: the static Regex.* overloads re-parsed these patterns on
    // every chapter split and every synthesized chunk.
    private static readonly Regex ParagraphSplitRegex = new(@"\n\s*\n+", RegexOptions.Compiled);
    private static readonly Regex SpeechWhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex SpeechSpaceBeforePunctuationRegex = new(@"\s+([.,!?;:])", RegexOptions.Compiled);
    private static readonly Regex SpeechLetterOrDigitRegex = new(@"[\p{L}\p{N}]", RegexOptions.Compiled);

    /// <summary>Blank line between paragraphs. Timed, so it does not grow while the next paragraph is built.</summary>
    public static readonly TimeSpan ParagraphPause = TimeSpan.FromSeconds(UserPreferencesService.DefaultLightNovelNarratorParagraphPauseSeconds);

    private static readonly NarratorVoice[] VoiceList =
    [
        new("af_nicole", "Nicole", "Girl", 6),
        new("af_bella", "Bella", "Girl", 2),
        new("af_sarah", "Sarah", "Girl", 9),
        new("af_heart", "Heart", "Girl", 3),
        new("bf_emma", "Emma", "Girl", 21),
        new("af_jessica", "Jessica", "Girl", 4),
        new("af_sky", "Sky", "Girl", 10),
        new("bf_isabella", "Isabella", "Girl", 22),
        new("am_adam", "Adam", "Boy", 11),
        new("am_michael", "Michael", "Boy", 16),
    ];

    private static readonly object EngineGate = new();
    private static readonly object PlayGate = new();
    private static readonly object SpeechCacheGate = new();
    private static readonly SemaphoreSlim ModelLifecycleGate = new(1, 1);
    private static readonly Dictionary<string, LinkedListNode<CachedSpeechAudio>> SpeechCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<CachedSpeechAudio> SpeechCacheLru = new();
    private static long _cachedSpeechBytes;
    private static SpeechBufferState? _currentSpeechBufferState;
    private static OfflineTts? _engine;
    private static CancellationTokenSource? _active;
    private static MediaPlayer? _player;
    private static DispatcherTimer? _previewTimer;
    private static bool _windowActive = true;
    private static bool _activationHooked;
    private static bool _pausedInBackground;
    private static TimeSpan _backgroundPosition;
    private static bool _userPauseApplied;
    private static int _userPausedFlag;
    private static TimeSpan _resumeAt;
    private static TimeSpan _userPauseAt;
    private static TimeSpan _activeClipDuration;

    public static IReadOnlyList<NarratorVoice> Voices => VoiceList;

    public static string ModelDirectory =>
        Path.Combine(ProjectPaths.DataDirectory(ProjectPaths.ResolveRepoRoot()), "narrator", "kokoro-multi-lang-v1_0");

    private static string DownloadCacheDirectory =>
        Path.Combine(Path.GetDirectoryName(ModelDirectory)!, "downloads");

    private static string ModelArchivePath =>
        Path.Combine(DownloadCacheDirectory, "kokoro-multi-lang-v1_0.tar.bz2");

    private static string LegacyEnglishModelDirectory =>
        Path.Combine(ProjectPaths.DataDirectory(ProjectPaths.ResolveRepoRoot()), "narrator", "kokoro-en-v0_19");

    private static string PiperDirectory =>
        Path.Combine(ProjectPaths.DataDirectory(ProjectPaths.ResolveRepoRoot()), "narrator", "piper");

    private static int _installedCache = -1;
    private static long _installedCacheTicks;
    private const long InstalledCacheTtlTicks = 5 * TimeSpan.TicksPerSecond;

    public static bool IsInstalled
    {
        get
        {
            // Checked per synthesized chunk; the folder walk is 5 IO stats, so memoize
            // briefly. Install/delete paths invalidate below.
            var cached = Volatile.Read(ref _installedCache);
            if (cached >= 0 && DateTime.UtcNow.Ticks - Volatile.Read(ref _installedCacheTicks) < InstalledCacheTtlTicks)
                return cached != 0;
            var valid = IsVoiceFolderValid(ModelDirectory);
            Volatile.Write(ref _installedCache, valid ? 1 : 0);
            Volatile.Write(ref _installedCacheTicks, DateTime.UtcNow.Ticks);
            return valid;
        }
    }

    private static void InvalidateInstalledCache() => Volatile.Write(ref _installedCache, -1);

    public static async Task DeleteInstalledAsync(CancellationToken cancellationToken = default)
    {
        await ModelLifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Stop();
            ClearSpeechCache();
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (EngineGate)
                {
                    UnloadUnsafe();
                    foreach (var directory in new[] { ModelDirectory, LegacyEnglishModelDirectory, PiperDirectory, DownloadCacheDirectory })
                    {
                        if (Directory.Exists(directory))
                        {
                            Directory.Delete(directory, recursive: true);
                        }
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            InvalidateInstalledCache();
            ModelLifecycleGate.Release();
        }
    }

    public static NarratorVoice VoiceOrDefault(string? id)
    {
        var normalized = NormalizeVoiceId(id);
        return VoiceList.First(voice => string.Equals(voice.Id, normalized, StringComparison.Ordinal));
    }

    public static string NormalizeVoiceId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return UserPreferencesService.DefaultLightNovelNarratorVoice;
        }

        switch (id.Trim().ToLowerInvariant())
        {
            case "af_bella":
            case "bella":
            case "lessac":
                return "af_bella";
            case "af_nicole":
            case "nicole":
                return "af_nicole";
            case "af_heart":
            case "heart":
                return "af_heart";
            case "bf_emma":
            case "emma":
                return "bf_emma";
            case "af_sarah":
            case "sarah":
            case "amy":
                return "af_sarah";
            case "af_jessica":
            case "jessica":
                return "af_jessica";
            case "af_sky":
            case "sky":
                return "af_sky";
            case "bf_isabella":
            case "isabella":
                return "bf_isabella";
            case "am_adam":
            case "adam":
            case "ryan":
                return "am_adam";
            case "am_michael":
            case "michael":
                return "am_michael";
            default:
                return UserPreferencesService.DefaultLightNovelNarratorVoice;
        }
    }

    public static async Task InstallAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        await ModelLifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stagingRoot = Path.Combine(Path.GetTempPath(), "hidden-narrator-" + Guid.NewGuid().ToString("N"));
        var archive = ModelArchivePath;
        try
        {
            EnsureNarratorInstallSpace(stagingRoot, archive);
            Directory.CreateDirectory(stagingRoot);
            Directory.CreateDirectory(DownloadCacheDirectory);
            progress?.Report("Downloading the voices…");
            await DownloadAsync(ModelUrl, archive, "the voices", progress, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Unpacking the voices… 0%");
            var extractDir = Path.Combine(stagingRoot, "extract");
            Directory.CreateDirectory(extractDir);
            string unpacked;
            try
            {
                await ExtractAsync(archive, extractDir, "the voices", progress, new FileInfo(archive).Length, cancellationToken).ConfigureAwait(false);
                unpacked = FindVoiceFolder(extractDir);
                ValidateVoiceFolder(unpacked);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                TryDelete(archive);
                throw;
            }

            progress?.Report("Unpacking the voices… 100%");
            Stop();
            ClearSpeechCache();
            lock (EngineGate)
            {
                UnloadUnsafe();
                CommitVoiceFolder(unpacked, ModelDirectory);
            }

            TryDeleteDirectory(PiperDirectory);
            TryDeleteDirectory(LegacyEnglishModelDirectory);
            TryDelete(archive);
            progress?.Report("Voices installed.");
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
            InvalidateInstalledCache();
            ModelLifecycleGate.Release();
        }
    }

    public static bool IsEngineReady
    {
        get
        {
            lock (EngineGate)
            {
                return _engine != null;
            }
        }
    }

    public static bool IsEngineReadyFor(NarratorVoice voice)
    {
        lock (EngineGate)
        {
            return _engine != null;
        }
    }

    public static Task WarmupAsync(CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (EngineGate)
            {
                _ = Engine();
            }
        }, cancellationToken);

    public static Task PreviewAsync(NarratorVoice voice, CancellationToken cancellationToken, Action<string>? phase = null)
    {
        var preferences = UserPreferencesService.Instance;
        return SpeakChunksAsync(
            voice,
            [new NarrationChunk(voice.PreviewLine, pauseBefore: false)],
            TimeSpan.FromSeconds(3),
            preferences.LightNovelNarratorSpeed,
            preferences.LightNovelNarratorVolume,
            TimeSpan.FromSeconds(preferences.LightNovelNarratorParagraphPauseSeconds),
            cancellationToken,
            phase);
    }

    public static bool IsUserPaused => Volatile.Read(ref _userPausedFlag) != 0;

    public static void SetUserPaused(bool paused)
    {
        Volatile.Write(ref _userPausedFlag, paused ? 1 : 0);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            ApplyUserPause();
        }
        else
        {
            dispatcher.BeginInvoke(ApplyUserPause);
        }
    }

    public static void ClearUserPause()
    {
        Volatile.Write(ref _userPausedFlag, 0);
        _userPauseApplied = false;
    }

    public static Task SpeakAsync(
        string? text,
        string? voiceId,
        CancellationToken cancellationToken,
        Action<string>? phase = null,
        Action<NarrationCue>? progress = null)
    {
        var chunks = SplitForSpeech(text);
        if (chunks.Count == 0)
        {
            return Task.CompletedTask;
        }

        var preferences = UserPreferencesService.Instance;
        return SpeakChunksAsync(
            VoiceOrDefault(voiceId),
            chunks,
            maxDuration: null,
            preferences.LightNovelNarratorSpeed,
            preferences.LightNovelNarratorVolume,
            TimeSpan.FromSeconds(preferences.LightNovelNarratorParagraphPauseSeconds),
            cancellationToken,
            phase,
            progress);
    }

    public static void Stop()
    {
        CancellationTokenSource? active;
        lock (PlayGate)
        {
            active = _active;
            _active = null;
        }

        try
        {
            active?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            StopPlayer();
        }
        else
        {
            dispatcher.Invoke(StopPlayer);
        }
    }

    public static IReadOnlyList<NarrationChunk> SplitForSpeech(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var paragraphs = ParagraphSplitRegex.Split(text.Replace("\r\n", "\n").Replace('\r', '\n'));
        var chunks = new List<NarrationChunk>();
        var pauseBeforeParagraph = false;
        foreach (var paragraph in paragraphs)
        {
            var cleaned = SpeechWhitespaceRegex.Replace(paragraph, " ").Trim();
            if (cleaned.Length < 2)
            {
                continue;
            }

            var start = 0;
            var firstPiece = true;
            while (start < cleaned.Length)
            {
                var take = Math.Min(ChunkCharacters, cleaned.Length - start);
                var end = start + take;
                if (end < cleaned.Length)
                {
                    var sentence = cleaned.LastIndexOfAny(['.', '!', '?'], end - 1, take);
                    if (sentence > start + 40)
                    {
                        end = sentence + 1;
                    }
                }

                if (end <= start)
                {
                    break;
                }

                var piece = cleaned[start..end].Trim();
                if (piece.Length >= 2)
                {
                    chunks.Add(new NarrationChunk(piece, pauseBeforeParagraph && firstPiece));
                    firstPiece = false;
                }

                start = end;
            }

            if (!firstPiece)
            {
                pauseBeforeParagraph = true;
            }
        }

        return chunks;
    }

    internal static IReadOnlyList<NarrationChunk> CrossChapterPrefetchChunks(string? text) =>
        SplitForSpeech(text).Take(CrossChapterPrefetchChunkCount).ToArray();

    internal static async Task WaitForCrossChapterPrefetchWindowAsync(CancellationToken cancellationToken)
    {
        const int minimumBufferedClips = CrossChapterPrefetchChunkCount + 1;
        var bufferState = Volatile.Read(ref _currentSpeechBufferState);
        while (bufferState is not null
            && Volatile.Read(ref bufferState.ActiveProducers) > 0
            && Volatile.Read(ref bufferState.BufferedClips) < minimumBufferedClips)
        {
            await Task.Delay(75, cancellationToken).ConfigureAwait(false);
        }
    }

    internal readonly struct NarrationTiming
    {
        public NarrationTiming(double synthesisSeconds, double audioSeconds, bool pauseBefore)
        {
            SynthesisSeconds = Math.Max(0, synthesisSeconds);
            AudioSeconds = Math.Max(0, audioSeconds);
            PauseBefore = pauseBefore;
        }

        public double SynthesisSeconds { get; }
        public double AudioSeconds { get; }
        public bool PauseBefore { get; }
    }

    /// <summary>
    /// Blank-line wait. Leftover synthesis and the 2 second pause overlap. They are never added together.
    /// </summary>
    internal static TimeSpan WaitBeforeClip(
        TimeSpan clipReadyAt,
        TimeSpan playbackEndedAt,
        bool pauseBefore,
        TimeSpan? paragraphPause = null)
    {
        var requestedPause = paragraphPause ?? ParagraphPause;
        var leftover = clipReadyAt - playbackEndedAt;
        if (leftover < TimeSpan.Zero)
        {
            leftover = TimeSpan.Zero;
        }

        if (!pauseBefore || leftover > requestedPause)
        {
            return leftover;
        }

        return requestedPause;
    }

    /// <summary>
    /// How many leading clips are synthesized before the first word. One clip of lookahead is not enough:
    /// a slow third paragraph still opens a multi-second hole. The buffer grows until every blank-line gap
    /// is the paragraph pause and a split paragraph does not stall.
    /// </summary>
    internal static int ClipsBufferedBeforePlayback(IReadOnlyList<NarrationTiming> pieces, TimeSpan? paragraphPause = null)
    {
        if (pieces == null || pieces.Count == 0)
        {
            return 0;
        }

        if (pieces.Count == 1)
        {
            return 1;
        }

        var ready = ReadyTimes(pieces);
        for (var depth = 2; depth <= pieces.Count; depth++)
        {
            if (BufferKeepsGapsTight(pieces, GapsFromBuffer(pieces, ready, depth, paragraphPause), paragraphPause))
            {
                return depth;
            }
        }

        return pieces.Count;
    }

    /// <summary>
    /// How many clips are ready before the first word. A slow paragraph that is not the second clip
    /// still has to be in this buffer, otherwise the live wait is the leftover synthesis (about 8 seconds).
    /// The count stops at <see cref="OpeningBufferCap"/> so the rest synthesize while the opening clips play.
    /// </summary>
    internal static int ClipsToBufferBeforePlayback(
        IReadOnlyList<NarrationTiming>? observed,
        int totalCount,
        TimeSpan? paragraphPause = null)
    {
        if (totalCount <= 0)
        {
            return 0;
        }

        var floor = Math.Min(totalCount, totalCount >= OpeningBufferFloor ? OpeningBufferFloor : totalCount);
        var have = observed?.Count ?? 0;
        if (have >= totalCount && have > 0)
        {
            return Math.Min(totalCount, Math.Max(1, ClipsBufferedBeforePlayback(observed!, paragraphPause)));
        }

        if (have == 0 || observed == null)
        {
            return floor;
        }

        var needed = Math.Max(floor, ClipsBufferedBeforePlayback(observed, paragraphPause));
        var slack = BufferedPlaybackSeconds(observed);
        var pullAnother = have < needed || slack + 0.05 < UnseenSynthBudgetSeconds;
        if (pullAnother && have < OpeningBufferCap)
        {
            return Math.Min(totalCount, Math.Min(OpeningBufferCap, Math.Max(needed, have + 1)));
        }

        if (have < floor)
        {
            return floor;
        }

        return Math.Min(totalCount, have);
    }

    /// <summary>
    /// How many clips <c>SpeakChunksAsync</c> synthesizes before the first word.
    /// For (0.5s synth, 1s audio), (0.5, 1, pause), (12, 4, pause) this is 3, not 2.
    /// Stopping at the second clip leaves an 8 second hole before the third.
    /// </summary>
    internal static int OpeningLead(IReadOnlyList<NarrationTiming>? pieces, TimeSpan? paragraphPause = null)
    {
        if (pieces == null || pieces.Count == 0)
        {
            return 0;
        }

        var observed = new List<NarrationTiming>(pieces.Count);
        while (observed.Count < pieces.Count && observed.Count < ClipsToBufferBeforePlayback(observed, pieces.Count, paragraphPause))
        {
            observed.Add(pieces[observed.Count]);
        }

        return observed.Count;
    }

    /// <summary>
    /// Gaps the playback loop actually waits: buffer with <see cref="OpeningLead"/>,
    /// then <see cref="WaitBeforeClip"/> from the moment the previous clip ended.
    /// </summary>
    internal static double[] PlaybackGaps(IReadOnlyList<NarrationTiming> pieces, TimeSpan? paragraphPause = null)
    {
        if (pieces == null || pieces.Count == 0)
        {
            return [];
        }

        var lead = OpeningLead(pieces, paragraphPause);
        var ready = ReadyTimes(pieces);
        var playEnd = lead == 0 ? 0d : ready[lead - 1];
        var gaps = new double[pieces.Count];
        for (var index = 0; index < pieces.Count; index++)
        {
            var arrived = Math.Max(playEnd, ready[index]);
            var spent = TimeSpan.FromSeconds(Math.Max(0, arrived - playEnd));
            var wanted = WaitBeforeClip(spent, TimeSpan.Zero, pieces[index].PauseBefore, paragraphPause);
            gaps[index] = index == 0 ? 0d : wanted.TotalSeconds;
            playEnd += wanted.TotalSeconds + pieces[index].AudioSeconds;
        }

        return gaps;
    }

    /// <summary>
    /// Quotes, angle brackets, and tags are not spoken. Kokoro reads a closing quote and a
    /// <c>&lt;</c> out loud, and a tag can stall the paragraph.
    /// </summary>
    internal static string SpeakableText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var cleaned = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        cleaned = SpeechEncodedTagRegex.Replace(cleaned, " ");
        cleaned = SpeechTagRegex.Replace(cleaned, " ");
        cleaned = cleaned
            .Replace("&quot;", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("&#34;", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("&apos;", "'", StringComparison.OrdinalIgnoreCase)
            .Replace("&#39;", "'", StringComparison.OrdinalIgnoreCase)
            .Replace("&amp;", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("&lt;", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("&gt;", " ", StringComparison.OrdinalIgnoreCase);
        cleaned = cleaned
            .Replace('\uFF01', '!')
            .Replace('\uFF1F', '?')
            .Replace('\u3002', '.')
            .Replace('\uFF0E', '.')
            .Replace('\uFF0C', ',');
        cleaned = SpeechQuoteRegex.Replace(cleaned, " ");
        cleaned = SpeechLooseQuoteRegex.Replace(cleaned, " ");
        cleaned = SpeechWhitespaceRegex.Replace(cleaned, " ");
        cleaned = SpeechSpaceBeforePunctuationRegex.Replace(cleaned, "$1");
        cleaned = cleaned.Trim();
        if (!SpeechLetterOrDigitRegex.IsMatch(cleaned))
        {
            return string.Empty;
        }

        return cleaned;
    }

    /// <summary>
    /// One synthesizer runs continuously. Playback waits until the buffered clips are ready, so a slow
    /// later paragraph is already underway before the first word. The audible blank-line gap is the
    /// paragraph pause, not the synthesis time.
    /// </summary>
    internal static double[] AudibleGaps(IReadOnlyList<NarrationTiming> pieces, TimeSpan? paragraphPause = null)
    {
        if (pieces == null || pieces.Count == 0)
        {
            return [];
        }

        var ready = ReadyTimes(pieces);
        return GapsFromBuffer(pieces, ready, ClipsBufferedBeforePlayback(pieces, paragraphPause), paragraphPause);
    }

    private static double[] ReadyTimes(IReadOnlyList<NarrationTiming> pieces)
    {
        var ready = new double[pieces.Count];
        var synthAt = 0d;
        for (var index = 0; index < pieces.Count; index++)
        {
            synthAt += pieces[index].SynthesisSeconds;
            ready[index] = synthAt;
        }

        return ready;
    }

    private static double[] GapsFromBuffer(
        IReadOnlyList<NarrationTiming> pieces,
        double[] ready,
        int depth,
        TimeSpan? paragraphPause = null)
    {
        var gaps = new double[pieces.Count];
        var buffered = Math.Clamp(depth, 1, pieces.Count);
        var playEnd = ready[buffered - 1];
        for (var index = 0; index < pieces.Count; index++)
        {
            var canStart = Math.Max(playEnd, ready[index]);
            var waited = WaitBeforeClip(
                TimeSpan.FromSeconds(canStart),
                TimeSpan.FromSeconds(playEnd),
                pieces[index].PauseBefore,
                paragraphPause);
            gaps[index] = index == 0 ? 0d : waited.TotalSeconds;
            playEnd += waited.TotalSeconds + pieces[index].AudioSeconds;
        }

        return gaps;
    }

    private static bool BufferKeepsGapsTight(
        IReadOnlyList<NarrationTiming> pieces,
        double[] gaps,
        TimeSpan? paragraphPause = null)
    {
        for (var index = 1; index < gaps.Length; index++)
        {
            if (pieces[index].PauseBefore)
            {
                if (gaps[index] > (paragraphPause ?? ParagraphPause).TotalSeconds + 0.05)
                {
                    return false;
                }
            }
            else if (gaps[index] > 0.05)
            {
                return false;
            }
        }

        return true;
    }

    private static double BufferedPlaybackSeconds(IReadOnlyList<NarrationTiming> pieces)
    {
        if (pieces == null || pieces.Count == 0)
        {
            return 0;
        }

        var ready = ReadyTimes(pieces);
        var gaps = GapsFromBuffer(pieces, ready, pieces.Count);
        var total = 0d;
        for (var index = 0; index < pieces.Count; index++)
        {
            total += gaps[index] + pieces[index].AudioSeconds;
        }

        return total;
    }

    public static int SentenceStart(string? text, int charIndex)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        if (charIndex < 0)
        {
            charIndex = 0;
        }

        if (charIndex >= text.Length)
        {
            charIndex = text.Length - 1;
        }

        var start = 0;
        for (var index = 1; index <= charIndex; index++)
        {
            if (IsSentenceBoundary(text, index))
            {
                start = index;
            }
        }

        var cursor = start;
        while (cursor < text.Length && char.IsWhiteSpace(text[cursor]) && cursor < charIndex)
        {
            cursor++;
        }

        while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
        {
            cursor++;
        }

        return cursor >= text.Length ? start : cursor;
    }

    /// <summary>Paragraph that contains <paramref name="index"/>, split on a blank line.</summary>
    internal static (int Start, int End) ParagraphSpan(string? text, int index)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (0, 0);
        }

        var at = Math.Clamp(index, 0, Math.Max(0, text.Length - 1));
        var start = 0;
        for (var cursor = 0; cursor < text.Length; cursor++)
        {
            if (!IsBlankLineBreak(text, cursor, out var after))
            {
                continue;
            }

            if (after <= at)
            {
                start = after;
                continue;
            }

            return (start, cursor);
        }

        return (start, text.Length);
    }

    private static bool IsBlankLineBreak(string text, int index, out int after)
    {
        after = index;
        if (text[index] != '\n')
        {
            return false;
        }

        var cursor = index + 1;
        while (cursor < text.Length && text[cursor] is '\r' or ' ' or '\t')
        {
            cursor++;
        }

        if (cursor >= text.Length || text[cursor] != '\n')
        {
            return false;
        }

        after = cursor + 1;
        while (after < text.Length && text[after] is '\r' or ' ' or '\t')
        {
            after++;
        }

        return true;
    }

    internal static bool ShouldJumpToSentence(bool narratorOn, double dragX, double dragY)
    {
        if (!narratorOn)
        {
            return false;
        }

        const double slop = 6d;
        return (dragX * dragX) + (dragY * dragY) <= slop * slop;
    }

    internal static bool ShouldAdvancePlayback(
        bool mediaEnded,
        TimeSpan position,
        TimeSpan duration,
        bool windowActive,
        bool wallClockCeilingElapsed,
        bool userPaused = false,
        TimeSpan positionStalledFor = default)
    {
        if (!windowActive || userPaused)
        {
            return false;
        }

        if (duration < TimeSpan.FromMilliseconds(50))
        {
            return mediaEnded || wallClockCeilingElapsed;
        }

        if (position + TimeSpan.FromMilliseconds(250) >= duration)
        {
            return true;
        }

        // The clock froze in the final second of a clip the listener was actually hearing.
        // A stall in the middle, a wall-clock timeout, or MediaEnded by itself does not skip ahead.
        return positionStalledFor >= TimeSpan.FromMilliseconds(800)
            && position > TimeSpan.FromMilliseconds(400)
            && position + TimeSpan.FromSeconds(1) >= duration;
    }

    /// <summary>
    /// The voice keeps going while Hidden is in the background. A jump from the middle of the clip
    /// to the end was not heard, so it must not advance the queue.
    /// </summary>
    internal static bool HeardClipEnd(TimeSpan previous, TimeSpan position, TimeSpan duration, bool windowActive)
    {
        if (duration < TimeSpan.FromMilliseconds(50))
        {
            return windowActive;
        }

        var nearEnd = position + TimeSpan.FromMilliseconds(250) >= duration;
        if (!nearEnd)
        {
            return false;
        }

        if (windowActive)
        {
            return true;
        }

        if (previous < TimeSpan.Zero)
        {
            return false;
        }

        if (previous + TimeSpan.FromSeconds(1) < duration
            && position - previous > TimeSpan.FromMilliseconds(700))
        {
            return false;
        }

        return true;
    }

    internal static bool BackgroundPositionJumped(bool windowActive, TimeSpan previous, TimeSpan position, TimeSpan duration)
    {
        if (windowActive || previous < TimeSpan.Zero || duration <= TimeSpan.Zero)
        {
            return false;
        }

        return position - previous > TimeSpan.FromMilliseconds(700)
            && previous + TimeSpan.FromSeconds(1) < duration
            && position + TimeSpan.FromMilliseconds(250) >= duration;
    }

    /// <summary>
    /// The player stopped on its own while the window was inactive. Kick the same clip instead of waiting.
    /// </summary>
    internal static bool ShouldKickPausedBackground(
        bool windowActive,
        bool userPaused,
        TimeSpan position,
        TimeSpan duration,
        TimeSpan stalled)
    {
        if (windowActive || userPaused || duration < TimeSpan.FromMilliseconds(50))
        {
            return false;
        }

        if (position + TimeSpan.FromMilliseconds(250) >= duration)
        {
            return false;
        }

        return stalled >= TimeSpan.FromMilliseconds(200);
    }

    /// <summary>
    /// Preview stops when the played position reaches the cap. The timer clock does not count.
    /// </summary>
    internal static bool PreviewPlaybackReachedCap(TimeSpan position, TimeSpan? cap)
    {
        return cap is TimeSpan limit && limit > TimeSpan.Zero && position >= limit;
    }

    internal static bool ShouldResumeSameClip(bool pausedInBackground, TimeSpan position, TimeSpan duration)
    {
        if (!pausedInBackground || duration <= TimeSpan.Zero)
        {
            return false;
        }

        return position + TimeSpan.FromMilliseconds(250) < duration;
    }

    internal static TimeSpan ResumePosition(TimeSpan positionWhenPaused, TimeSpan duration)
    {
        if (positionWhenPaused < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        if (duration > TimeSpan.Zero && positionWhenPaused > duration)
        {
            return duration;
        }

        return positionWhenPaused;
    }

    internal readonly struct SpokenWord
    {
        public SpokenWord(int start, int length, double startSeconds, double endSeconds)
        {
            Start = start;
            Length = length;
            StartSeconds = startSeconds;
            EndSeconds = endSeconds;
        }

        public int Start { get; }
        public int Length { get; }
        public double StartSeconds { get; }
        public double EndSeconds { get; }
    }

    internal readonly struct MappedWord
    {
        public MappedWord(int blockIndex, int start, int length, int chunkIndex, int wordIndex)
        {
            BlockIndex = blockIndex;
            Start = start;
            Length = length;
            ChunkIndex = chunkIndex;
            WordIndex = wordIndex;
        }

        public int BlockIndex { get; }
        public int Start { get; }
        public int Length { get; }
        public int ChunkIndex { get; }
        public int WordIndex { get; }
    }

    /// <summary>
    /// Spreads words across the speech. The last quarter-second is the player pad, so the last word ends before it.
    /// </summary>
    internal static SpokenWord[] WordsInClip(string? text, TimeSpan duration)
    {
        var spans = WordSpans(text);
        if (spans.Length == 0 || duration <= TimeSpan.Zero)
        {
            return [];
        }

        var seconds = duration.TotalSeconds;
        // Quiet tail kept by TightenSilence, plus the player pad. Spreading words across that silence
        // makes the highlight lag the voice.
        var reserved = Math.Min(0.85, Math.Max(0.30, seconds * 0.20));
        var speech = Math.Max(0.05, seconds - reserved);
        var weight = 0;
        foreach (var span in spans)
        {
            weight += span.Weight;
        }

        if (weight < 1)
        {
            weight = 1;
        }

        var marks = new SpokenWord[spans.Length];
        var cursor = 0d;
        for (var index = 0; index < spans.Length; index++)
        {
            var share = speech * spans[index].Weight / weight;
            var end = index == spans.Length - 1 ? speech : cursor + share;
            marks[index] = new SpokenWord(spans[index].Start, spans[index].Length, cursor, end);
            cursor = end;
        }

        return marks;
    }

    internal static int WordIndexAt(IReadOnlyList<SpokenWord> words, TimeSpan position)
    {
        if (words == null || words.Count == 0)
        {
            return -1;
        }

        var seconds = Math.Max(0, position.TotalSeconds);
        for (var index = 0; index < words.Count; index++)
        {
            if (seconds < words[index].EndSeconds || index == words.Count - 1)
            {
                return index;
            }
        }

        return words.Count - 1;
    }

    internal static int[]? MapChunkCharacters(string? body, string? chunk, int searchFrom)
    {
        if (string.IsNullOrEmpty(body) || string.IsNullOrEmpty(chunk))
        {
            return null;
        }

        if (searchFrom < 0)
        {
            searchFrom = 0;
        }

        if (searchFrom > body.Length)
        {
            return null;
        }

        var map = new int[chunk.Length];
        var bodyIndex = searchFrom;
        for (var chunkIndex = 0; chunkIndex < chunk.Length; chunkIndex++)
        {
            var character = chunk[chunkIndex];
            if (character == ' ')
            {
                if (bodyIndex >= body.Length || !char.IsWhiteSpace(body[bodyIndex]))
                {
                    return null;
                }

                map[chunkIndex] = bodyIndex;
                while (bodyIndex < body.Length && char.IsWhiteSpace(body[bodyIndex]))
                {
                    bodyIndex++;
                }

                continue;
            }

            while (bodyIndex < body.Length && char.IsWhiteSpace(body[bodyIndex]))
            {
                bodyIndex++;
            }

            if (bodyIndex >= body.Length || body[bodyIndex] != character)
            {
                return null;
            }

            map[chunkIndex] = bodyIndex;
            bodyIndex++;
        }

        return map;
    }

    internal static MappedWord[] MapSpokenWords(
        IReadOnlyList<string> blocks,
        int firstBlock,
        int sentenceStart,
        IReadOnlyList<NarrationChunk> chunks)
    {
        if (blocks == null || blocks.Count == 0 || chunks == null || chunks.Count == 0)
        {
            return [];
        }

        var results = new List<MappedWord>();
        var blockIndex = Math.Clamp(firstBlock, 0, blocks.Count - 1);
        var cursor = Math.Max(0, sentenceStart);
        for (var chunkIndex = 0; chunkIndex < chunks.Count; chunkIndex++)
        {
            int[]? map = null;
            var mappedBlock = blockIndex;
            for (var tryBlock = blockIndex; tryBlock < blocks.Count; tryBlock++)
            {
                var from = tryBlock == blockIndex ? cursor : 0;
                map = MapChunkCharacters(blocks[tryBlock], chunks[chunkIndex].Text, from);
                if (map != null)
                {
                    mappedBlock = tryBlock;
                    break;
                }
            }

            if (map == null)
            {
                continue;
            }

            var wordIndex = 0;
            foreach (var span in WordSpans(chunks[chunkIndex].Text))
            {
                if (span.Start < 0 || span.Start >= map.Length)
                {
                    continue;
                }

                results.Add(new MappedWord(mappedBlock, map[span.Start], span.Length, chunkIndex, wordIndex));
                wordIndex++;
            }

            blockIndex = mappedBlock;
            cursor = map[^1] + 1;
        }

        return results.ToArray();
    }

    private readonly struct WordSpan
    {
        public WordSpan(int start, int length, int weight)
        {
            Start = start;
            Length = length;
            Weight = weight;
        }

        public int Start { get; }
        public int Length { get; }
        public int Weight { get; }
    }

    private static WordSpan[] WordSpans(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var spans = new List<WordSpan>();
        var index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            if (index >= text.Length)
            {
                break;
            }

            var start = index;
            var weight = 0;
            while (index < text.Length && !char.IsWhiteSpace(text[index]))
            {
                weight += char.IsLetterOrDigit(text[index]) ? 2 : 1;
                index++;
            }

            spans.Add(new WordSpan(start, index - start, Math.Max(1, weight)));
        }

        return spans.ToArray();
    }

    private static bool IsSentenceBoundary(string text, int index)
    {
        var cursor = index - 1;
        var newlines = 0;
        while (cursor >= 0)
        {
            var character = text[cursor];
            if (character == '\n')
            {
                newlines++;
                cursor--;
                continue;
            }

            if (character is '\r' or ' ' or '\t' or '"' or '\'' or '”' or '’' or ')' or ']' or '»')
            {
                cursor--;
                continue;
            }

            break;
        }

        if (newlines >= 2)
        {
            return true;
        }

        if (cursor < 0 || text[cursor] is not ('.' or '!' or '?'))
        {
            return false;
        }

        if (text[cursor] == '.'
            && cursor > 0
            && char.IsDigit(text[cursor - 1])
            && index < text.Length
            && char.IsDigit(text[index]))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Drops a multi-second hole. The last word keeps its ending, and the blank line between paragraphs is the 2 second pause.
    /// </summary>
    internal static float[] TightenSilence(float[]? samples, int sampleRate)
    {
        if (samples == null || samples.Length == 0 || sampleRate <= 0)
        {
            return samples ?? [];
        }

        var peak = 0f;
        foreach (var sample in samples)
        {
            peak = Math.Max(peak, Math.Abs(sample));
        }

        // Kokoro's quiet floor often sits just above a fixed 0.015 gate and then plays as a multi-second hole.
        var gate = Math.Max(0.02f, peak * 0.08f);
        var longHole = Math.Max(1, (int)(sampleRate * 1.1));
        var breath = Math.Max(1, (int)(sampleRate * 0.4));
        var lead = Math.Max(1, (int)(sampleRate * 0.06));
        var tail = Math.Max(1, (int)(sampleRate * 0.55));
        var runs = new List<(int Start, int Length, bool Silent)>();
        var index = 0;
        while (index < samples.Length)
        {
            var silent = Math.Abs(samples[index]) <= gate;
            var start = index;
            index++;
            while (index < samples.Length && (Math.Abs(samples[index]) <= gate) == silent)
            {
                index++;
            }

            runs.Add((start, index - start, silent));
        }

        var result = new List<float>(samples.Length);
        for (var runIndex = 0; runIndex < runs.Count; runIndex++)
        {
            var (start, length, silent) = runs[runIndex];
            var copy = length;
            if (silent && runIndex == 0)
            {
                copy = Math.Min(length, lead);
            }
            else if (silent && runIndex == runs.Count - 1)
            {
                copy = Math.Min(length, tail);
            }
            else if (silent && length > longHole)
            {
                copy = breath;
            }

            for (var sampleIndex = 0; sampleIndex < copy; sampleIndex++)
            {
                result.Add(samples[start + sampleIndex]);
            }
        }

        if (result.Count == 0)
        {
            return [];
        }

        var faded = result.ToArray();
        FadeEdges(faded, sampleRate);
        var pad = Math.Max(1, (int)(sampleRate * 0.25));
        var protectedEnd = new float[faded.Length + pad];
        Array.Copy(faded, protectedEnd, faded.Length);
        return protectedEnd;
    }

    private static void FadeEdges(float[] samples, int sampleRate)
    {
        var fadeIn = Math.Min(samples.Length, Math.Max(1, (int)(sampleRate * 0.015)));
        var fadeOut = Math.Min(samples.Length, Math.Max(1, (int)(sampleRate * 0.05)));
        for (var index = 0; index < fadeIn; index++)
        {
            samples[index] *= index / (float)fadeIn;
        }

        for (var index = 0; index < fadeOut; index++)
        {
            samples[samples.Length - 1 - index] *= index / (float)fadeOut;
        }
    }

    private static async Task SpeakChunksAsync(
        NarratorVoice voice,
        IReadOnlyList<NarrationChunk> chunks,
        TimeSpan? maxDuration,
        double speechSpeed,
        double volume,
        TimeSpan paragraphPause,
        CancellationToken cancellationToken,
        Action<string>? phase,
        Action<NarrationCue>? progress = null)
    {
        Stop();
        var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (PlayGate)
        {
            _active = active;
        }

        var count = chunks.Count;
        var done = new TaskCompletionSource<SpeechClip?>[count];
        for (var index = 0; index < count; index++)
        {
            done[index] = new TaskCompletionSource<SpeechClip?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var synthSeconds = new double[count];
        var audioSeconds = new double[count];
        var bufferState = new SpeechBufferState { ActiveProducers = 1 };
        Volatile.Write(ref _currentSpeechBufferState, bufferState);
        using var synthesisWindow = new SemaphoreSlim(MaxBufferedSpeechClips, MaxBufferedSpeechClips);
        var producer = Task.Run(() =>
        {
            try
            {
            var synthClock = Stopwatch.StartNew();
            var synthMarked = 0d;
            for (var index = 0; index < count; index++)
            {
                if (active.Token.IsCancellationRequested)
                {
                    done[index].TrySetCanceled(active.Token);
                    continue;
                }

                try
                {
                    synthesisWindow.Wait(active.Token);
                }
                catch (OperationCanceledException)
                {
                    done[index].TrySetCanceled(active.Token);
                    for (var rest = index + 1; rest < count; rest++)
                    {
                        done[rest].TrySetCanceled(active.Token);
                    }

                    break;
                }

                try
                {
                    var clip = Synthesize(voice, chunks[index].Text, speechSpeed);
                    var synthNow = synthClock.Elapsed.TotalSeconds;
                    synthSeconds[index] = Math.Max(0, synthNow - synthMarked);
                    synthMarked = synthNow;
                    audioSeconds[index] = clip?.Duration.TotalSeconds ?? 0;
                    if (done[index].TrySetResult(clip))
                    {
                        Interlocked.Increment(ref bufferState.BufferedClips);
                    }
                }
                catch (Exception ex)
                {
                    if (active.Token.IsCancellationRequested)
                    {
                        done[index].TrySetCanceled(active.Token);
                        for (var rest = index + 1; rest < count; rest++)
                        {
                            done[rest].TrySetCanceled(active.Token);
                        }

                        break;
                    }

                    // One paragraph Kokoro cannot speak must not cancel the paragraphs still waiting.
                    AppLogger.Warn("ln.narrator", $"Skipped a paragraph the voice could not speak: {ex.Message}");
                    try
                    {
                        Unload();
                    }
                    catch (Exception unload)
                    {
                        AppLogger.Warn("ln.narrator", $"Could not reset the narrator after a skipped paragraph: {unload.Message}");
                    }

                    synthSeconds[index] = 0;
                    audioSeconds[index] = 0;
                    if (done[index].TrySetResult(null))
                    {
                        Interlocked.Increment(ref bufferState.BufferedClips);
                    }
                }
            }
            }
            finally
            {
                Interlocked.Decrement(ref bufferState.ActiveProducers);
            }
        });

        var played = new bool[count];
        try
        {
            phase?.Invoke(IsEngineReadyFor(voice)
                ? $"Preparing {voice.Name}…"
                : $"Loading {voice.Name}…");
            // Same loop as OpeningLead / PlaybackGaps. A slow third paragraph is inside this buffer,
            // so the blank-line wait stays about 2 seconds instead of the leftover synthesis (about 8).
            var observed = new List<NarrationTiming>(count);
            while (observed.Count < count && observed.Count < ClipsToBufferBeforePlayback(observed, count, paragraphPause))
            {
                var prime = observed.Count;
                phase?.Invoke($"Preparing paragraph {prime + 1} of {count}…");
                await done[prime].Task.ConfigureAwait(true);
                active.Token.ThrowIfCancellationRequested();
                observed.Add(new NarrationTiming(synthSeconds[prime], audioSeconds[prime], chunks[prime].PauseBefore));
            }

            var playbackEnded = DateTime.UtcNow;
            for (var index = 0; index < count; index++)
            {
                active.Token.ThrowIfCancellationRequested();
                var readyTask = done[index].Task;
                if (!readyTask.IsCompleted)
                {
                    phase?.Invoke($"Buffering paragraph {index + 1} of {count}…");
                    await readyTask.ConfigureAwait(true);
                }

                active.Token.ThrowIfCancellationRequested();
                var clip = readyTask.Result;
                Interlocked.Decrement(ref bufferState.BufferedClips);
                // Bound ready audio, rather than total chapter length. The consumer has
                // taken ownership of this clip, so the producer may prepare one replacement.
                synthesisWindow.Release();
                var spent = DateTime.UtcNow - playbackEnded;
                if (spent < TimeSpan.Zero)
                {
                    spent = TimeSpan.Zero;
                }

                // The paragraph pause overlaps whatever synthesis was still running. It is not added afterwards.
                var wanted = WaitBeforeClip(spent, TimeSpan.Zero, chunks[index].PauseBefore, paragraphPause);
                var extra = wanted - spent;
                if (extra > TimeSpan.Zero)
                {
                    await Task.Delay(extra, active.Token).ConfigureAwait(true);
                }

                phase?.Invoke($"Playing {voice.Name}.");
                if (clip != null)
                {
                    try
                    {
                        await PlayFileAsync(
                            clip.Path,
                            maxDuration,
                            clip.Duration,
                            volume,
                            active.Token,
                            index,
                            chunks[index].Text,
                            progress).ConfigureAwait(true);
                    }
                    finally
                    {
                        played[index] = true;
                        TryDelete(clip.Path);
                    }
                }

                playbackEnded = DateTime.UtcNow;
                if (maxDuration.HasValue)
                {
                    break;
                }
            }
        }
        finally
        {
            try
            {
                active.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                await producer.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            Interlocked.CompareExchange(ref _currentSpeechBufferState, null, bufferState);

            for (var index = 0; index < count; index++)
            {
                if (played[index] || !done[index].Task.IsCompletedSuccessfully)
                {
                    continue;
                }

                TryDelete(done[index].Task.Result?.Path);
            }

            lock (PlayGate)
            {
                if (ReferenceEquals(_active, active))
                {
                    _active = null;
                }
            }

            active.Dispose();
        }
    }

    private static int _audioDirectoryEnsured;

    private static void EnsureAudioDirectory(string directory)
    {
        // CreateDirectory on an existing dir still costs a syscall per chunk.
        // The race is benign: the call is idempotent.
        if (Volatile.Read(ref _audioDirectoryEnsured) != 0)
            return;
        Directory.CreateDirectory(directory);
        Volatile.Write(ref _audioDirectoryEnsured, 1);
    }

    internal static SpeechClip? Synthesize(NarratorVoice voice, string text, double speechSpeed)
    {
        if (!IsInstalled)
        {
            throw new InvalidOperationException("Narrator voices are not installed.");
        }

        var spoken = SpeakableText(text);
        if (string.IsNullOrWhiteSpace(spoken))
        {
            return null;
        }

        // A trailing space keeps the ! or period, and stops espeak treating ." or !" as a broken token.
        if (spoken.EndsWith('.') || spoken.EndsWith('!') || spoken.EndsWith('?'))
        {
            spoken += " ";
        }

        var effectiveSpeed = (float)UserPreferencesService.ClampLightNovelNarratorSpeed(speechSpeed);
        var cacheKey = SpeechCacheKey(voice.Id, effectiveSpeed, spoken);
        var directory = Path.Combine(Path.GetTempPath(), "hidden-narrator-audio");
        EnsureAudioDirectory(directory);
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".wav");
        if (TryGetCachedSpeech(cacheKey, out var cached))
        {
            try
            {
                File.WriteAllBytes(path, cached.WaveBytes);
                return new SpeechClip(path, cached.Duration);
            }
            catch (IOException ex)
            {
                TryDelete(path);
                AppLogger.Warn("ln.narrator", $"Could not reuse cached narration audio: {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                TryDelete(path);
                AppLogger.Warn("ln.narrator", $"Could not reuse cached narration audio: {ex.Message}");
            }
        }

        OfflineTtsGeneratedAudio audio;
        lock (EngineGate)
        {
            audio = Engine().Generate(spoken, effectiveSpeed, voice.SpeakerId);
        }

        try
        {
            var samples = audio.Samples;
            if (samples == null || samples.Length == 0)
            {
                throw new InvalidOperationException($"{voice.Name} did not produce audio.");
            }

            var rate = audio.SampleRate > 0 ? audio.SampleRate : 24000;
            samples = TightenSilence(samples, rate);
            if (samples.Length < rate / 25)
            {
                return null;
            }

            WriteWav(path, samples, rate);
            var duration = TimeSpan.FromSeconds(samples.Length / (double)rate);
            try
            {
                RememberSpeech(cacheKey, File.ReadAllBytes(path), duration);
            }
            catch (IOException ex)
            {
                AppLogger.Warn("ln.narrator", $"Could not cache narration audio: {ex.Message}");
            }

            return new SpeechClip(path, duration);
        }
        finally
        {
            audio.Dispose();
        }
    }

    private static string SpeechCacheKey(string voiceId, float speed, string text)
    {
        var input = Encoding.UTF8.GetBytes($"{voiceId}\n{speed.ToString("0.00", CultureInfo.InvariantCulture)}\n{text}");
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static bool TryGetCachedSpeech(string key, out CachedSpeechAudio cached)
    {
        lock (SpeechCacheGate)
        {
            if (!SpeechCache.TryGetValue(key, out var node))
            {
                cached = null!;
                return false;
            }

            SpeechCacheLru.Remove(node);
            SpeechCacheLru.AddFirst(node);
            cached = node.Value;
            return true;
        }
    }

    private static void RememberSpeech(string key, byte[] waveBytes, TimeSpan duration)
    {
        if (waveBytes.Length == 0 || waveBytes.LongLength > MaxCachedSpeechBytes)
        {
            return;
        }

        lock (SpeechCacheGate)
        {
            if (SpeechCache.Remove(key, out var oldNode))
            {
                SpeechCacheLru.Remove(oldNode);
                _cachedSpeechBytes -= oldNode.Value.WaveBytes.LongLength;
            }

            while (_cachedSpeechBytes + waveBytes.LongLength > MaxCachedSpeechBytes
                && SpeechCacheLru.Last is { } last)
            {
                SpeechCacheLru.RemoveLast();
                SpeechCache.Remove(last.Value.Key);
                _cachedSpeechBytes -= last.Value.WaveBytes.LongLength;
            }

            var entry = new CachedSpeechAudio(key, waveBytes, duration);
            SpeechCache[key] = SpeechCacheLru.AddFirst(entry);
            _cachedSpeechBytes += waveBytes.LongLength;
        }
    }

    private static void ClearSpeechCache()
    {
        lock (SpeechCacheGate)
        {
            SpeechCache.Clear();
            SpeechCacheLru.Clear();
            _cachedSpeechBytes = 0;
        }
    }

    private static OfflineTts Engine()
    {
        if (_engine != null)
        {
            return _engine;
        }

        if (!IsInstalled)
        {
            throw new InvalidOperationException("Narrator voices are not installed.");
        }

        var root = ModelDirectory;
        var config = new OfflineTtsConfig
        {
            MaxNumSentences = 8,
            SilenceScale = 0.2f,
        };
        config.Model.Kokoro.Model = Path.Combine(root, "model.onnx");
        config.Model.Kokoro.Voices = Path.Combine(root, "voices.bin");
        config.Model.Kokoro.Tokens = Path.Combine(root, "tokens.txt");
        config.Model.Kokoro.DataDir = Path.Combine(root, "espeak-ng-data");
        config.Model.Kokoro.Lexicon = string.Join(",",
            Path.Combine(root, "lexicon-us-en.txt"),
            Path.Combine(root, "lexicon-zh.txt"));
        config.Model.NumThreads = 4;
        config.Model.Debug = 0;
        config.Model.Provider = "cpu";
        var engine = new OfflineTts(config);
        if (engine.NumSpeakers < 23)
        {
            engine.Dispose();
            throw new InvalidOperationException("The narrator voice model did not load.");
        }

        _engine = engine;
        return engine;
    }

    private static void Unload()
    {
        lock (EngineGate)
        {
            UnloadUnsafe();
        }
    }

    private static void UnloadUnsafe()
    {
        _engine?.Dispose();
        _engine = null;
    }

    private static string FindVoiceFolder(string extractDir)
    {
        var candidates = Directory.EnumerateDirectories(extractDir, "*", SearchOption.AllDirectories).Prepend(extractDir);
        foreach (var dir in candidates)
        {
            if (IsVoiceFolderValid(dir))
            {
                return dir;
            }
        }

        throw new InvalidOperationException("The voice download did not contain a model.");
    }

    private static bool IsVoiceFolderValid(string directory) =>
        HasContent(Path.Combine(directory, "model.onnx"))
        && HasContent(Path.Combine(directory, "voices.bin"))
        && HasContent(Path.Combine(directory, "tokens.txt"))
        && HasContent(Path.Combine(directory, "lexicon-us-en.txt"))
        && Directory.Exists(Path.Combine(directory, "espeak-ng-data"));

    private static bool HasContent(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void ValidateVoiceFolder(string directory)
    {
        if (!IsVoiceFolderValid(directory))
        {
            throw new InvalidOperationException("The narrator archive is incomplete. Download the voices again and retry.");
        }
    }

    private static void CommitVoiceFolder(string source, string destination)
    {
        var parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        var backup = destination + ".previous-" + Guid.NewGuid().ToString("N");
        var hadExisting = Directory.Exists(destination);
        if (hadExisting)
        {
            Directory.Move(destination, backup);
        }

        try
        {
            try
            {
                Directory.Move(source, destination);
            }
            catch (IOException)
            {
                CopyDirectory(source, destination);
                Directory.Delete(source, recursive: true);
            }

            ValidateVoiceFolder(destination);
            TryDeleteDirectory(backup);
        }
        catch
        {
            TryDeleteDirectory(destination);
            if (hadExisting && Directory.Exists(backup))
            {
                try
                {
                    Directory.Move(backup, destination);
                }
                catch (Exception ex)
                {
                    AppLogger.Error("ln.narrator", "Could not restore the previous narrator model after an install failure.", ex);
                }
            }

            throw;
        }
    }

    private static void EnsureNarratorInstallSpace(string stagingRoot, string archivePath)
    {
        long archiveBytes = 0;
        if (File.Exists(archivePath))
        {
            try
            {
                var currentLength = new FileInfo(archivePath).Length;
                if (currentLength > ModelArchiveSizeBytes)
                {
                    TryDelete(archivePath);
                }
                else
                {
                    archiveBytes = currentLength;
                }
            }
            catch (IOException)
            {
            }
        }

        var remainingDownload = Math.Max(0, ModelArchiveSizeBytes - archiveBytes);
        var tempRoot = Path.GetPathRoot(Path.GetFullPath(stagingRoot));
        var dataRoot = Path.GetPathRoot(Path.GetFullPath(Path.GetDirectoryName(ModelDirectory)!));
        if (string.Equals(tempRoot, dataRoot, StringComparison.OrdinalIgnoreCase))
        {
            EnsureAvailableSpace(stagingRoot, remainingDownload + EstimatedUnpackedModelBytes);
            return;
        }

        EnsureAvailableSpace(stagingRoot, EstimatedUnpackedModelBytes);
        EnsureAvailableSpace(Path.GetDirectoryName(ModelDirectory)!, remainingDownload + EstimatedUnpackedModelBytes);
    }

    private static void EnsureAvailableSpace(string directory, long requiredBytes)
    {
        long availableBytes;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return;
            }

            availableBytes = drive.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            AppLogger.Warn("ln.narrator", $"Could not check narrator disk space: {ex.Message}");
            return;
        }

        if (availableBytes < requiredBytes)
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory)) ?? directory;
            throw new InvalidOperationException(
                $"Narrator installation needs about {FormatMegabytes(requiredBytes)} MB free on {root}.");
        }
    }

    private static async Task DownloadAsync(
        string url,
        string destination,
        string label,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        using var client = new HttpClient { Timeout = TimeSpan.FromHours(2) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("HiddenNarrator/1.0");
        Exception? lastError = null;
        for (var attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existing = File.Exists(destination) ? new FileInfo(destination).Length : 0;
            if (existing > MaxDownloadBytes || existing > ModelArchiveSizeBytes)
            {
                TryDelete(destination);
                existing = 0;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (existing > 0)
            {
                request.Headers.Range = new RangeHeaderValue(existing, null);
            }

            try
            {
                using var response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    if (existing > 0 && response.Content.Headers.ContentRange?.Length == existing)
                    {
                        progress?.Report($"Downloaded {label}. {FormatMegabytes(existing)} MB ready to unpack.");
                        return;
                    }

                    TryDelete(destination);
                    if (attempt == MaxDownloadAttempts)
                    {
                        throw new HttpRequestException("The narrator download could not be resumed.");
                    }

                    continue;
                }

                var append = response.StatusCode == System.Net.HttpStatusCode.PartialContent;
                if (append && (response.Content.Headers.ContentRange?.From != existing
                    || response.Content.Headers.ContentRange.Length is null))
                {
                    TryDelete(destination);
                    if (attempt == MaxDownloadAttempts)
                    {
                        throw new IOException("The narrator server returned an invalid download range.");
                    }

                    continue;
                }

                if (!append)
                {
                    existing = 0;
                }

                response.EnsureSuccessStatusCode();
                var total = append
                    ? response.Content.Headers.ContentRange!.Length
                    : response.Content.Headers.ContentLength;
                if (total is > MaxDownloadBytes)
                {
                    throw new InvalidOperationException("The voice download is larger than expected.");
                }

                var expected = total ?? ModelArchiveSizeBytes;
                EnsureAvailableSpace(directory, Math.Max(0, expected - existing) + 32L * 1024 * 1024);
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var output = new FileStream(
                    destination,
                    append ? FileMode.Append : FileMode.Create,
                    FileAccess.Write,
                    FileShare.None);
                var buffer = new byte[1024 * 128];
                var readTotal = existing;
                var lastReport = -1;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    readTotal += read;
                    if (readTotal > MaxDownloadBytes)
                    {
                        throw new InvalidOperationException("The voice download is larger than expected.");
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    var displayTotal = total ?? ModelArchiveSizeBytes;
                    var percent = (int)Math.Clamp(readTotal * 100 / displayTotal, 0, total.HasValue ? 100 : 99);
                    if (percent >= lastReport + 5)
                    {
                        lastReport = percent;
                        var estimate = total.HasValue ? string.Empty : "~";
                        progress?.Report($"Downloading {label}… {percent.ToString(CultureInfo.InvariantCulture)}% ({FormatMegabytes(readTotal)} / {estimate}{FormatMegabytes(displayTotal)} MB)");
                    }
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                var completedBytes = new FileInfo(destination).Length;
                if (completedBytes != expected)
                {
                    throw new IOException("The narrator download ended early. Retrying from the last saved byte.");
                }

                if (completedBytes == 0)
                {
                    throw new IOException("The narrator download was empty.");
                }

                progress?.Report($"Downloaded {label}. {FormatMegabytes(completedBytes)} MB ready to unpack.");
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                lastError = ex;
                if (attempt == MaxDownloadAttempts)
                {
                    break;
                }

                var partial = File.Exists(destination) ? new FileInfo(destination).Length : 0;
                progress?.Report(partial > 0
                    ? $"Connection interrupted. Resuming at {FormatMegabytes(partial)} MB…"
                    : "Connection interrupted. Retrying narrator download…");
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new HttpRequestException("The narrator download failed after several attempts. Try again when the connection is stable.", lastError);
    }

    private static string FormatMegabytes(long bytes) =>
        (bytes / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture);

    private static async Task ExtractAsync(
        string archive,
        string destination,
        string label,
        IProgress<string>? progress,
        long archiveBytes,
        CancellationToken cancellationToken)
    {
        var tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
        if (!File.Exists(tar))
        {
            throw new InvalidOperationException("Windows tar is not available, so the voices could not be unpacked.");
        }

        var expectedBytes = Math.Max((long)(archiveBytes * 1.25), 1L);
        var start = new ProcessStartInfo
        {
            FileName = tar,
            Arguments = $"-xjf \"{archive}\" -C \"{destination}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start tar.");
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            while (!process.HasExited)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var written = FolderBytes(destination);
                var percent = (int)Math.Clamp(written * 100 / expectedBytes, 0, 99);
                progress?.Report($"Unpacking {label}… {percent.ToString(CultureInfo.InvariantCulture)}%");
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ln.narrator", $"Could not stop unpacking: {ex.Message}");
            }

            throw;
        }

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr)
                ? "The voice archive could not be unpacked."
                : stderr.Trim());
        }
    }

    private static long FolderBytes(string root)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                }
            }
        }
        catch (IOException)
        {
        }

        return total;
    }

    private static Task PlayFileAsync(
        string path,
        TimeSpan? maxDuration,
        TimeSpan clipDuration,
        double volume,
        CancellationToken cancellationToken,
        int chunkIndex = 0,
        string? chunkText = null,
        Action<NarrationCue>? progress = null)
    {
        var dispatcher = Application.Current?.Dispatcher
            ?? throw new InvalidOperationException("Narration can only play while Hidden is open.");
        EnsureActivationHook();
        _activeClipDuration = clipDuration;

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.BeginInvoke(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                done.TrySetCanceled(cancellationToken);
                return;
            }

            StopPlayer();
            _userPauseApplied = IsUserPaused;
            _resumeAt = TimeSpan.Zero;
            if (IsUserPaused)
            {
                _userPauseAt = TimeSpan.Zero;
            }

            _activeClipDuration = clipDuration;
            _windowActive = Application.Current?.Windows.OfType<Window>().Any(window => window.IsActive) ?? true;
            var player = new MediaPlayer();
            player.Volume = UserPreferencesService.ClampLightNovelNarratorVolume(volume);
            _player = player;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            var finished = false;
            var stalled = TimeSpan.Zero;
            var lastPosition = TimeSpan.MinValue;
            var mediaEnded = false;
            CancellationTokenRegistration registration = default;
            void Finish()
            {
                if (finished)
                {
                    return;
                }

                finished = true;
                timer.Stop();
                registration.Dispose();
                if (ReferenceEquals(_previewTimer, timer))
                {
                    _previewTimer = null;
                }

                if (ReferenceEquals(_player, player))
                {
                    try
                    {
                        player.Stop();
                        player.Close();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("ln.narrator", $"Could not stop narration: {ex.Message}");
                    }

                    _player = null;
                }

                done.TrySetResult();
            }

            timer.Tick += (_, _) =>
            {
                if (finished || cancellationToken.IsCancellationRequested)
                {
                    Finish();
                    return;
                }

                TimeSpan position;
                try
                {
                    position = player.Position;
                }
                catch (Exception)
                {
                    return;
                }

                if (IsUserPaused)
                {
                    if (!_userPauseApplied)
                    {
                        _userPauseAt = position;
                        _userPauseApplied = true;
                        try
                        {
                            player.Pause();
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("ln.narrator", $"Could not pause narration: {ex.Message}");
                        }
                    }

                    return;
                }

                if (_userPauseApplied)
                {
                    try
                    {
                        player.Position = ResumePosition(_userPauseAt, clipDuration);
                        player.Play();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("ln.narrator", $"Could not resume narration: {ex.Message}");
                    }

                    _userPauseApplied = false;
                    stalled = TimeSpan.Zero;
                    lastPosition = TimeSpan.MinValue;
                    return;
                }

                var previous = lastPosition;
                if (BackgroundPositionJumped(_windowActive, previous, position, clipDuration))
                {
                    try
                    {
                        player.Position = previous < TimeSpan.Zero ? TimeSpan.Zero : previous;
                        player.Play();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("ln.narrator", $"Could not keep narration playing: {ex.Message}");
                    }

                    return;
                }

                if (position == lastPosition)
                {
                    stalled += timer.Interval;
                }
                else
                {
                    stalled = TimeSpan.Zero;
                    lastPosition = position;
                }

                if (!_windowActive && position == previous && previous >= TimeSpan.Zero)
                {
                    _pausedInBackground = true;
                    _backgroundPosition = position;
                }
                else if (!_windowActive && previous >= TimeSpan.Zero && position != previous)
                {
                    _pausedInBackground = false;
                    _backgroundPosition = position;
                }

                if (ShouldKickPausedBackground(_windowActive, userPaused: false, position, clipDuration, stalled))
                {
                    _pausedInBackground = true;
                    _backgroundPosition = position;
                    try
                    {
                        player.Play();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("ln.narrator", $"Could not keep narration playing: {ex.Message}");
                    }
                }

                // Preview ends when playback itself reaches the cap. A running timer does not skip ahead.
                if (PreviewPlaybackReachedCap(position, maxDuration))
                {
                    Finish();
                    return;
                }

                try
                {
                    progress?.Invoke(new NarrationCue(chunkIndex, chunkText ?? string.Empty, position, clipDuration));
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("ln.narrator", $"Could not follow the spoken word: {ex.Message}");
                }

                // Advance only after this clip was actually heard. A pause in the background does not skip ahead.
                var heardEnd = _windowActive
                    ? true
                    : HeardClipEnd(previous, position, clipDuration, windowActive: false);
                var stallForGate = _windowActive ? stalled : TimeSpan.Zero;
                if (ShouldAdvancePlayback(mediaEnded, position, clipDuration, heardEnd, wallClockCeilingElapsed: false, userPaused: false, stallForGate))
                {
                    Finish();
                }
            };
            _previewTimer = timer;
            player.MediaEnded += (_, _) =>
            {
                mediaEnded = true;
                TimeSpan position = TimeSpan.Zero;
                try
                {
                    position = player.Position;
                }
                catch (Exception)
                {
                }

                if (IsUserPaused)
                {
                    return;
                }

                if (BackgroundPositionJumped(_windowActive, lastPosition, position, clipDuration))
                {
                    try
                    {
                        player.Position = lastPosition < TimeSpan.Zero ? TimeSpan.Zero : lastPosition;
                        player.Play();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("ln.narrator", $"Could not keep narration playing: {ex.Message}");
                    }

                    return;
                }

                var heardEnd = _windowActive
                    ? position + TimeSpan.FromMilliseconds(250) >= clipDuration
                    : HeardClipEnd(lastPosition, position, clipDuration, windowActive: false);
                if (ShouldAdvancePlayback(mediaEnded: true, position, clipDuration, heardEnd, wallClockCeilingElapsed: false, userPaused: false))
                {
                    Finish();
                }
            };
            player.MediaFailed += (_, args) =>
            {
                done.TrySetException(args.ErrorException ?? new InvalidOperationException("The voice preview could not play."));
                Finish();
            };
            registration = cancellationToken.Register(() => dispatcher.BeginInvoke(Finish));
            timer.Start();
            player.Open(new Uri(path));
            if (IsUserPaused)
            {
                _userPauseApplied = true;
                _userPauseAt = TimeSpan.Zero;
            }
            else
            {
                _userPauseApplied = false;
                player.Play();
            }
        });
        return done.Task;
    }

    private static void EnsureActivationHook()
    {
        if (_activationHooked)
        {
            return;
        }

        var app = Application.Current;
        if (app == null)
        {
            return;
        }

        _activationHooked = true;
        app.Deactivated += (_, _) => OnActivationChanged(active: false);
        app.Activated += (_, _) => OnActivationChanged(active: true);
    }

    private static void OnActivationChanged(bool active)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            return;
        }

        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => OnActivationChanged(active));
            return;
        }

        _windowActive = active;
        var player = _player;
        if (player == null || IsUserPaused)
        {
            return;
        }

        if (!active)
        {
            try
            {
                _backgroundPosition = player.Position;
                player.Play();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ln.narrator", $"Could not keep narration playing: {ex.Message}");
            }

            return;
        }

        if (!ShouldResumeSameClip(_pausedInBackground, _backgroundPosition, _activeClipDuration))
        {
            _pausedInBackground = false;
            return;
        }

        try
        {
            player.Position = ResumePosition(_backgroundPosition, _activeClipDuration);
            player.Play();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.narrator", $"Could not resume narration: {ex.Message}");
        }

        _pausedInBackground = false;
    }

    private static void ApplyUserPause()
    {
        var player = _player;
        if (player == null)
        {
            return;
        }

        if (IsUserPaused)
        {
            if (_userPauseApplied)
            {
                return;
            }

            TimeSpan position;
            try
            {
                position = player.Position;
            }
            catch (Exception)
            {
                position = TimeSpan.Zero;
            }

            _userPauseAt = position;
            _userPauseApplied = true;
            try
            {
                player.Pause();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ln.narrator", $"Could not pause narration: {ex.Message}");
            }

            return;
        }

        if (!_userPauseApplied)
        {
            return;
        }

        _userPauseApplied = false;
        try
        {
            player.Position = ResumePosition(_userPauseAt, _activeClipDuration);
            player.Play();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.narrator", $"Could not resume narration: {ex.Message}");
        }
    }

    private static void StopPlayer()
    {
        _previewTimer?.Stop();
        _previewTimer = null;
        if (_player == null)
        {
            return;
        }

        try
        {
            _player.Stop();
            _player.Close();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.narrator", $"Could not stop narration: {ex.Message}");
        }

        _player = null;
    }

    private static void WriteWav(string path, float[] samples, int sampleRate)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        var dataBytes = samples.Length * 2;
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);
        // One bulk write instead of a BinaryWriter call per sample.
        var pcm = new short[samples.Length];
        for (var i = 0; i < samples.Length; i++)
            pcm[i] = (short)Math.Round(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
        var pcmBytes = new byte[pcm.Length * 2];
        Buffer.BlockCopy(pcm, 0, pcmBytes, 0, pcmBytes.Length);
        writer.Write(pcmBytes);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.narrator", $"Could not delete narration audio: {ex.Message}");
        }
    }

    private static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.narrator", $"Could not remove a narrator folder: {ex.Message}");
        }
    }

    private sealed class SpeechBufferState
    {
        public int ActiveProducers;
        public int BufferedClips;
    }

    private sealed record CachedSpeechAudio(string Key, byte[] WaveBytes, TimeSpan Duration);

    internal sealed class SpeechClip
    {
        public SpeechClip(string path, TimeSpan duration)
        {
            Path = path;
            Duration = duration;
        }

        public string Path { get; }
        public TimeSpan Duration { get; }
    }
}
