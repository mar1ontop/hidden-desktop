using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;


public sealed class AnimeSkipMetadataService
{
    private const int MaxResponseBytes = 256 * 1024;
    private static readonly HttpClient Http = CreateHttpClient();


    private static readonly ConcurrentDictionary<string, TimedTask<IReadOnlyList<AnimeSkipInterval>>> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, TimedTask<int?>> MalIdCache = new(StringComparer.Ordinal);
    private static readonly TimeSpan PositiveCacheTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan InFlightCacheTtl = TimeSpan.FromMinutes(3);
    private const int MaxCachedEntriesPerLookup = 512;
    private static readonly Regex EpisodeNumberRegex = new(@"(?:episode|ep\.?|e)\s*(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TitleNoiseRegex = new(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled);
    private static readonly string[] FlatTitleProperties = ["title", "title_english", "title_japanese"];
    private static readonly string[] NestedTitleProperties = ["romaji", "english", "native"];

    public static AnimeSkipMetadataService Instance { get; } = new();

    private AnimeSkipMetadataService() { }

    public Task<IReadOnlyList<AnimeSkipInterval>> GetOpeningIntervalsAsync(string? seriesTitle, string? episodeTitle)
    {
        var title = NormalizeTitle(seriesTitle);
        var episode = TryParseEpisodeNumber(episodeTitle);
        if (title.Length == 0 || episode is null)
        {
            return Task.FromResult<IReadOnlyList<AnimeSkipInterval>>([]);
        }

        var key = title + "|" + episode.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return GetCachedAsync(
            Cache,
            key,
            () => ResolveOpeningIntervalsAsync(seriesTitle!.Trim(), episode.Value),
            GetOpeningIntervalsCacheTtl);
    }

    private static async Task<IReadOnlyList<AnimeSkipInterval>> ResolveOpeningIntervalsAsync(string title, double episode)
    {
        try
        {
            var normalizedTitle = NormalizeTitle(title);
            var malId = await GetCachedAsync(
                    MalIdCache,
                    normalizedTitle,
                    () => FindConfidentMalIdAsync(title),
                    GetMalIdCacheTtl)
                .ConfigureAwait(false);
            if (malId is null)
            {
                return [];
            }

            var url = $"https://api.aniskip.com/v2/skip-times/{malId.Value}/{episode.ToString(System.Globalization.CultureInfo.InvariantCulture)}?types=op&types=mixed-op&episodeLength=0";
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || IsOversized(response))
            {
                return [];
            }

            var json = await BoundedHttpContentReader.ReadUtf8Async(response.Content, MaxResponseBytes).ConfigureAwait(false);

            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("found", out var found) || found.ValueKind != JsonValueKind.True
                || !document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var intervals = new List<AnimeSkipInterval>();
            foreach (var result in results.EnumerateArray())
            {
                var type = result.TryGetProperty("skipType", out var typeValue) ? typeValue.GetString() : null;
                if (!string.Equals(type, "op", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(type, "mixed-op", StringComparison.OrdinalIgnoreCase)
                    || !result.TryGetProperty("interval", out var interval)
                    || !TryReadFiniteNumber(interval, "startTime", out var start)
                    || !TryReadFiniteNumber(interval, "endTime", out var end))
                {
                    continue;
                }

                var referenceLength = TryReadFiniteNumber(result, "episodeLength", out var value) ? value : 0;
                if (start < 0 || end <= start || end - start > 300 || end > 21_600)
                {
                    continue;
                }

                intervals.Add(new AnimeSkipInterval(start, end, referenceLength));
            }

            return intervals.OrderBy(item => item.StartSeconds).Take(2).ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or System.IO.InvalidDataException)
        {
            AppLogger.Info("anime.skip", $"Automatic opening timings unavailable ({ex.GetType().Name}).");
            return [];
        }
    }

    private static async Task<int?> FindConfidentMalIdAsync(string title)
    {
        try
        {
            var jikanMatch = await FindConfidentMalIdFromJikanAsync(title).ConfigureAwait(false);
            if (jikanMatch is not null)
            {
                return jikanMatch;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or System.IO.InvalidDataException)
        {
            AppLogger.Info("anime.skip", $"Jikan title lookup unavailable ({ex.GetType().Name}); trying AniList.");
        }

        return await FindConfidentMalIdFromAniListAsync(title).ConfigureAwait(false);
    }

    private static async Task<int?> FindConfidentMalIdFromJikanAsync(string title)
    {
        var requestUrl = "https://api.jikan.moe/v4/anime?q=" + Uri.EscapeDataString(title) + "&limit=5&sfw";
        using var response = await Http.GetAsync(requestUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || IsOversized(response))
        {
            return null;
        }

        var json = await BoundedHttpContentReader.ReadUtf8Async(response.Content, MaxResponseBytes).ConfigureAwait(false);

        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var requested = NormalizeTitle(title);
        var candidates = data.EnumerateArray()
            .Select(item => new { Id = TryReadInt(item, "mal_id"), Score = ScoreCandidate(requested, item) })
            .Where(item => item.Id is > 0)
            .OrderByDescending(item => item.Score)
            .Take(2)
            .ToArray();
        if (candidates.Length == 0 || candidates[0].Score < 0.88
            || candidates.Length > 1 && candidates[0].Score - candidates[1].Score < 0.08)
        {
            return null;
        }

        return candidates[0].Id;
    }

    private static async Task<int?> FindConfidentMalIdFromAniListAsync(string title)
    {
        const string query = "query($search:String!){Media(search:$search,type:ANIME){idMal title{romaji english native}}}";
        var payload = JsonSerializer.Serialize(new { query, variables = new { search = title } });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://graphql.anilist.co")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || IsOversized(response))
        {
            return null;
        }

        var json = await BoundedHttpContentReader.ReadUtf8Async(response.Content, MaxResponseBytes).ConfigureAwait(false);

        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out var data)
            || !data.TryGetProperty("Media", out var media)
            || media.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var malId = TryReadInt(media, "idMal");
        return malId is > 0 && ScoreCandidate(NormalizeTitle(title), media) >= 0.88 ? malId : null;
    }

    internal static double ScoreCandidate(string requested, JsonElement item)
    {
        var names = new List<string>();
        foreach (var property in FlatTitleProperties)
        {
            if (item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String)
            {
                names.Add(value.GetString() ?? string.Empty);
            }
        }

        if (item.TryGetProperty("title", out var nestedTitle) && nestedTitle.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in NestedTitleProperties)
            {
                if (nestedTitle.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    names.Add(value.GetString() ?? string.Empty);
                }
            }
        }

        if (item.TryGetProperty("titles", out var titles) && titles.ValueKind == JsonValueKind.Array)
        {
            names.AddRange(titles.EnumerateArray()
                .Where(value => value.TryGetProperty("title", out var titleValue) && titleValue.ValueKind == JsonValueKind.String)
                .Select(value => value.GetProperty("title").GetString() ?? string.Empty));
        }

        return names.Select(name => Similarity(requested, NormalizeTitle(name))).DefaultIfEmpty(0).Max();
    }

    private static double Similarity(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0) return 0;
        if (string.Equals(left, right, StringComparison.Ordinal)) return 1;
        var leftTokens = left.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var rightTokens = right.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var shared = leftTokens.Intersect(rightTokens).Count();
        return (2d * shared) / (leftTokens.Count + rightTokens.Count);
    }

    private static double? TryParseEpisodeNumber(string? value)
    {
        var match = EpisodeNumberRegex.Match(value ?? string.Empty);
        return match.Success && double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed) && parsed > 0 && parsed <= 10_000
            ? parsed
            : null;
    }

    private static string NormalizeTitle(string? value)
    {
        // Compiled + shared: the static Regex.Replace overload re-parsed the
        // pattern on every title and every candidate comparison.
        var normalized = TitleNoiseRegex.Replace((value ?? string.Empty).ToLowerInvariant(), " ").Trim();
        return normalized.Length <= 240 ? normalized : normalized[..240];
    }

    private static bool IsOversized(HttpResponseMessage response) => response.Content.Headers.ContentLength is > MaxResponseBytes;

    private static bool TryReadFiniteNumber(JsonElement item, string name, out double value)
    {
        value = 0;
        return item.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetDouble(out value)
            && double.IsFinite(value);
    }

    private static int? TryReadInt(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.TryGetInt32(out var parsed) ? parsed : null;

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        })
        {
            Timeout = TimeSpan.FromSeconds(6),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Hidden/3.0 (anime skip metadata)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    private static async Task<T> GetCachedAsync<T>(
        ConcurrentDictionary<string, TimedTask<T>> cache,
        string key,
        Func<Task<T>> factory,
        Func<T, TimeSpan> lifetimeSelector)
    {
        var entry = GetCurrentCacheEntry(cache, key, factory);
        try
        {
            var value = await entry.Value.Value.ConfigureAwait(false);
            entry.SetExpiry(DateTime.UtcNow + lifetimeSelector(value));
            return value;
        }
        catch
        {


            entry.SetExpiry(DateTime.UtcNow);
            throw;
        }
    }

    private static TimedTask<T> GetCurrentCacheEntry<T>(
        ConcurrentDictionary<string, TimedTask<T>> cache,
        string key,
        Func<Task<T>> factory)
    {
        while (true)
        {
            var now = DateTime.UtcNow;
            if (cache.TryGetValue(key, out var existing) && !existing.IsExpired(now))
            {
                return existing;
            }

            var replacement = new TimedTask<T>(
                new Lazy<Task<T>>(factory, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication),
                now + InFlightCacheTtl);

            if (existing is null)
            {
                TrimCacheToCapacity(cache, now);
                if (cache.TryAdd(key, replacement))
                {
                    return replacement;
                }
            }
            else if (cache.TryUpdate(key, replacement, existing))
            {
                return replacement;
            }
        }
    }

    private static void TrimCacheToCapacity<T>(ConcurrentDictionary<string, TimedTask<T>> cache, DateTime now)
    {
        foreach (var item in cache)
        {
            if (item.Value.IsExpired(now))
            {
                cache.TryRemove(item.Key, out _);
            }
        }

        var excess = cache.Count - MaxCachedEntriesPerLookup + 1;
        if (excess <= 0)
        {
            return;
        }

        foreach (var item in cache
                     .OrderBy(static item => item.Value.ExpiryUtcTicks)
                     .Take(excess))
        {
            cache.TryRemove(item.Key, out _);
        }
    }

    internal static TimeSpan GetOpeningIntervalsCacheTtl(IReadOnlyCollection<AnimeSkipInterval>? intervals) =>
        intervals is { Count: > 0 } ? PositiveCacheTtl : NegativeCacheTtl;

    internal static TimeSpan GetMalIdCacheTtl(int? malId) =>
        malId is > 0 ? PositiveCacheTtl : NegativeCacheTtl;

    private sealed class TimedTask<T>
    {
        private long _expiryUtcTicks;

        public TimedTask(Lazy<Task<T>> value, DateTime expiryUtc)
        {
            Value = value;
            SetExpiry(expiryUtc);
        }

        public Lazy<Task<T>> Value { get; }

        public bool IsExpired(DateTime now) => now.Ticks >= System.Threading.Volatile.Read(ref _expiryUtcTicks);

        public long ExpiryUtcTicks => System.Threading.Volatile.Read(ref _expiryUtcTicks);

        public void SetExpiry(DateTime expiryUtc) =>
            System.Threading.Volatile.Write(ref _expiryUtcTicks, expiryUtc.Ticks);
    }
}

public readonly record struct AnimeSkipInterval(double StartSeconds, double EndSeconds, double ReferenceEpisodeLengthSeconds);
