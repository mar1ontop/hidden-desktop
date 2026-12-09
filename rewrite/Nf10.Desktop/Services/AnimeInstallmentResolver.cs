using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nf10.Desktop.Services;


internal static class AnimeInstallmentResolver
{
    private const string Endpoint = "https://graphql.anilist.co";
    private const int MaxResponseBytes = 512 * 1024;
    private const int MaxCacheEntries = 512;
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };


    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim RequestGate = new(2, 2);
    private static readonly TimeSpan PositiveCacheTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan InFlightCacheTtl = TimeSpan.FromMinutes(3);
    private static readonly Regex IdentityNoise = new("[^a-z0-9]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ExplicitSeason = new(
        @"\b(?:season\s*(?<direct>\d{1,2})|(?<ordinal>\d{1,2})(?:st|nd|rd|th)\s+season)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static long _externalUnavailableUntilUtcTicks;
    private const string Query = """
        query ($search: String!) {
          Page(perPage: 5) {
            media(search: $search, type: ANIME) {
              id format title { romaji english native }
              relations { edges { relationType node { id format title { romaji english native } } } }
            }
          }
        }
        """;

    private const string ByIdQuery = """
        query ($id: Int!) {
          Media(id: $id, type: ANIME) {
            id format title { romaji english native }
            relations { edges { relationType node { id format title { romaji english native } } } }
          }
        }
        """;

    public static Task<AnimeInstallment?> ResolveAsync(string? sourceTitle, CancellationToken cancellationToken)
    {
        var title = (sourceTitle ?? string.Empty).Trim();
        var explicitSeason = TryResolveExplicitSeason(title);
        if (explicitSeason is not null)
        {
            return Task.FromResult<AnimeInstallment?>(explicitSeason);
        }

        var key = NormalizeTitle(title);
        if (key.Length < 3 || title.Length > 180)
        {
            return Task.FromResult<AnimeInstallment?>(null);
        }


        return AwaitCachedResolutionAsync(key, title, cancellationToken);
    }

    private static async Task<AnimeInstallment?> AwaitCachedResolutionAsync(
        string key,
        string title,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = GetCurrentCacheEntry(key, title);
        try
        {
            var resolved = await entry.Value.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            entry.SetExpiry(DateTime.UtcNow + GetCacheTtl(resolved));
            return resolved;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {

            throw;
        }
        catch
        {


            entry.SetExpiry(DateTime.UtcNow);
            throw;
        }
    }

    private static CacheEntry GetCurrentCacheEntry(string key, string title)
    {
        while (true)
        {
            var now = DateTime.UtcNow;
            if (Cache.TryGetValue(key, out var existing) && !existing.IsExpired(now))
            {
                return existing;
            }

            var replacement = new CacheEntry(
                new Lazy<Task<AnimeInstallment?>>(
                    () => ResolveCoreAsync(title),
                    LazyThreadSafetyMode.ExecutionAndPublication),
                now + InFlightCacheTtl);

            if (existing is null)
            {
                TrimCache(now);
                if (Cache.TryAdd(key, replacement))
                {
                    return replacement;
                }
            }
            else if (Cache.TryUpdate(key, replacement, existing))
            {
                return replacement;
            }
        }
    }

    private static void TrimCache(DateTime now)
    {
        foreach (var item in Cache)
        {
            if (item.Value.IsExpired(now))
            {
                Cache.TryRemove(item.Key, out _);
            }
        }

        var excess = Cache.Count - MaxCacheEntries + 1;
        if (excess <= 0)
        {
            return;
        }

        foreach (var item in Cache
                     .OrderBy(static pair => pair.Value.ExpiryUtcTicks)
                     .Take(excess))
        {
            Cache.TryRemove(item.Key, out _);
        }
    }

    internal static TimeSpan GetCacheTtl(AnimeInstallment? installment) =>
        installment is null ? NegativeCacheTtl : PositiveCacheTtl;

    private static async Task<AnimeInstallment?> ResolveCoreAsync(string sourceTitle)
    {
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _externalUnavailableUntilUtcTicks))
        {
            return null;
        }

        try
        {
            var media = await QueryAsync(Query, new { search = sourceTitle }).ConfigureAwait(false);
            // Cheap exact pass first: most lookups match modulo case, which skips
            // the regex normalization below entirely.
            var match = media.FirstOrDefault(candidate =>
                string.Equals(sourceTitle, candidate.Romaji, StringComparison.OrdinalIgnoreCase)
                || string.Equals(sourceTitle, candidate.English, StringComparison.OrdinalIgnoreCase)
                || string.Equals(sourceTitle, candidate.Native, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                var normalizedSource = NormalizeTitle(sourceTitle);
                match = media.FirstOrDefault(candidate =>
                    string.Equals(normalizedSource, NormalizeTitle(candidate.Romaji), StringComparison.Ordinal)
                    || string.Equals(normalizedSource, NormalizeTitle(candidate.English), StringComparison.Ordinal)
                    || string.Equals(normalizedSource, NormalizeTitle(candidate.Native), StringComparison.Ordinal));
            }


            if (match is null || !string.Equals(match.Format, "TV", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var season = 1;
            var visited = new HashSet<int> { match.Id };
            var current = match;
            while (season < 12)
            {
                var prequel = current.RelationEdges.FirstOrDefault(edge =>
                    string.Equals(edge.RelationType, "PREQUEL", StringComparison.OrdinalIgnoreCase)
                    && edge.Node is not null
                    && string.Equals(edge.Node.Format, "TV", StringComparison.OrdinalIgnoreCase)
                    && !visited.Contains(edge.Node.Id));
                if (prequel?.Node is null)
                {
                    break;
                }

                visited.Add(prequel.Node.Id);
                season++;
                current = prequel.Node;


                var next = (await QueryAsync(ByIdQuery, new { id = current.Id }).ConfigureAwait(false)).FirstOrDefault();
                if (next is null)
                {
                    return null;
                }
                current = next;
            }

            return new AnimeInstallment(season);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
        {
            AppLogger.Warn("anime.installment", $"Canonical season lookup unavailable ({ex.GetType().Name}).");
            return null;
        }
    }

    private static async Task<List<AnimeMedia>> QueryAsync(string query, object variables)
    {
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _externalUnavailableUntilUtcTicks))
        {
            return [];
        }

        await RequestGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _externalUnavailableUntilUtcTicks))
            {
                return [];
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json"),
            };
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if ((int)response.StatusCode is 403 or 429 or >= 500)
            {


                Interlocked.Exchange(ref _externalUnavailableUntilUtcTicks, DateTime.UtcNow.AddMinutes(15).Ticks);
                AppLogger.Warn("anime.installment", $"Canonical season lookup paused after HTTP {(int)response.StatusCode}.");
                return [];
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            {
                throw new InvalidDataException("AniList response exceeded the allowed size.");
            }

            var json = await BoundedHttpContentReader.ReadUtf8Async(response.Content, MaxResponseBytes).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize<AniListResponse>(json, JsonOptions);
            if (result?.Data?.Page?.Media is { } pageMedia)
            {
                return pageMedia;
            }

            return result?.Data?.Media is { } single ? [single] : [];
        }
        finally
        {
            RequestGate.Release();
        }
    }

    private static string NormalizeTitle(string? value) =>
        IdentityNoise.Replace((value ?? string.Empty).ToLowerInvariant(), string.Empty);

    internal static AnimeInstallment? TryResolveExplicitSeason(string? title)
    {
        var match = ExplicitSeason.Match(title ?? string.Empty);
        if (!match.Success)
        {
            return null;
        }

        var numeric = match.Groups["direct"].Success
            ? match.Groups["direct"].Value
            : match.Groups["ordinal"].Value;
        return int.TryParse(numeric, out var season) && season is >= 1 and <= 99
            ? new AnimeInstallment(season)
            : null;
    }

    internal sealed record AnimeInstallment(int SeasonNumber);

    private sealed class CacheEntry
    {
        private long _expiryUtcTicks;

        public CacheEntry(Lazy<Task<AnimeInstallment?>> value, DateTime expiryUtc)
        {
            Value = value;
            SetExpiry(expiryUtc);
        }

        public Lazy<Task<AnimeInstallment?>> Value { get; }

        public bool IsExpired(DateTime now) =>
            now.Ticks >= Volatile.Read(ref _expiryUtcTicks);

        public long ExpiryUtcTicks => Volatile.Read(ref _expiryUtcTicks);

        public void SetExpiry(DateTime expiryUtc) =>
            Volatile.Write(ref _expiryUtcTicks, expiryUtc.Ticks);
    }

    private sealed class AniListResponse { public AniListData? Data { get; set; } }
    private sealed class AniListData { public AniListPage? Page { get; set; } public AnimeMedia? Media { get; set; } }
    private sealed class AniListPage { public List<AnimeMedia>? Media { get; set; } }
    private sealed class AnimeMedia
    {
        public int Id { get; set; }
        public string? Format { get; set; }
        public AnimeTitles? Title { get; set; }
        public AnimeRelations? Relations { get; set; }
        public string? Romaji => Title?.Romaji;
        public string? English => Title?.English;
        public string? Native => Title?.Native;
        public IEnumerable<AnimeRelation> RelationEdges => Relations?.Edges ?? [];
    }
    private sealed class AnimeTitles { public string? Romaji { get; set; } public string? English { get; set; } public string? Native { get; set; } }
    private sealed class AnimeRelations { public List<AnimeRelation>? Edges { get; set; } }
    private sealed class AnimeRelation { public string? RelationType { get; set; } public AnimeMedia? Node { get; set; } }
}
