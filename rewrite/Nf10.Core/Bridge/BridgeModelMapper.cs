using Nf10.Core.Models;

namespace Nf10.Core.Bridge;


public static class BridgeModelMapper
{
    internal const int MaxCardsPerPayload = 500;
    internal const int MaxChaptersPerPayload = 20_000;
    internal const int MaxChapterPagesPerPayload = 1_000;
    private const int MaxEpisodeVariantsPerPayload = 3;
    private const int MaxEpisodesPerVariant = 10_000;
    public const int MaxIdentifierLength = 1_024;
    public const int MaxTitleLength = 512;
    private const int MaxDescriptionLength = 32_768;
    private const int MaxUrlLength = 8_192;
    public const int MaxLatestHintLength = 256;
    private const int MaxSubtitleLanguageLength = 64;

    public static MangaCard ToMangaCard(BridgeMangaCardDto card, string source, string? normalizedImageUrl = null)
    {
        ArgumentNullException.ThrowIfNull(card);
        var id = LimitText(card.ResolveId(), MaxIdentifierLength);
        var title = LimitText(card.ResolveTitle(), MaxTitleLength);
        if (string.IsNullOrWhiteSpace(title))
        {
            title = string.IsNullOrWhiteSpace(id) ? "Untitled" : id;
        }

        var latestHint = LimitText(card.ResolveLatestChapterHint(), MaxLatestHintLength);
        return new MangaCard
        {
            Id = id,
            Title = title,
            ImageUrl = LimitUrl(normalizedImageUrl ?? card.ResolveImage()),
            Source = source,
            LatestChapterHint = string.IsNullOrWhiteSpace(latestHint) ? null : latestHint,
        };
    }

    public static bool IsLikelyInvalidCard(BridgeMangaCardDto? card)
    {
        if (card is null)
        {
            return true;
        }

        var id = card.ResolveId();
        if (string.IsNullOrWhiteSpace(id) || id.Length > MaxIdentifierLength)
        {
            return true;
        }

        var title = LimitText(card.ResolveTitle(), MaxTitleLength);
        var looksLikeChapterTitle = BridgeCardHeuristics.LooksLikeChapterTitle(title);
        if (id.All(char.IsDigit) && looksLikeChapterTitle)
        {
            return true;
        }

        var image = card.ResolveImage();
        if (looksLikeChapterTitle && string.IsNullOrWhiteSpace(image))
        {
            return true;
        }

        return false;
    }

    public static HomePayload ToHomePayload(
        BridgeHomePayloadDto? payload,
        string source,
        Func<BridgeMangaCardDto, string, MangaCard> mapCard)
    {
        ArgumentNullException.ThrowIfNull(mapCard);
        if (payload is null)
        {
            return new HomePayload();
        }

        var popular = MapCards(payload.Popular, source, mapCard);

        if (popular.Count == 0 && payload.Featured is { Count: > 0 })
        {
            popular = MapCards(payload.Featured, source, mapCard);
        }

        return new HomePayload
        {
            Updated = MapCards(payload.Updated, source, mapCard),
            Popular = popular,
        };
    }

    public static LatestBatchResult ToLatestBatchResult(
        BridgeLatestBatchPayloadDto? payload,
        string source,
        int requestedOffset,
        int requestedLimit,
        Func<BridgeMangaCardDto, string, MangaCard> mapCard)
    {
        ArgumentNullException.ThrowIfNull(mapCard);
        var rawCards = payload?.Cards ?? [];
        var safeRequestedLimit = Math.Clamp(requestedLimit, 1, MaxCardsPerPayload);
        var sourceCardCount = Math.Min(rawCards.Count, safeRequestedLimit);
        var seen = new HashSet<(string Source, string Id)>(CardKeyComparer.Instance);
        var cards = new List<MangaCard>(sourceCardCount);
        foreach (var card in MapCards(rawCards.Take(sourceCardCount), source, mapCard))
        {
            if (seen.Add((card.Source, card.Id)))
            {
                cards.Add(card);
            }
        }

        var fallbackNextOffset = AdvanceOffset(requestedOffset, sourceCardCount);
        var nextOffset = payload?.NextOffset ?? fallbackNextOffset;
        if (nextOffset <= requestedOffset || nextOffset > fallbackNextOffset)
        {
            nextOffset = fallbackNextOffset;
        }

        var hasMore = (payload?.HasMore ?? sourceCardCount >= safeRequestedLimit)
            && nextOffset > requestedOffset;
        return new LatestBatchResult
        {
            Cards = cards,
            HasMore = hasMore,
            NextOffset = Math.Max(nextOffset, requestedOffset),
        };
    }

    public static MangaDetails ToMangaDetails(
        BridgeMangaDetailsDto? details,
        string source,
        string fallbackMangaId,
        Func<string, string>? normalizeImageUrl = null)
    {
        var id = ResolveIdWithFallback(details?.ResolveId(), fallbackMangaId);

        var title = details?.ResolveTitle() is { Length: > 0 } resolvedTitle
            ? LimitText(resolvedTitle, MaxTitleLength)
            : id;
        var description = LimitText(details?.ResolveDescription(), MaxDescriptionLength);
        var resolvedImage = details?.ResolveImage() ?? string.Empty;
        var image = LimitUrl(normalizeImageUrl?.Invoke(resolvedImage) ?? resolvedImage);

        return new MangaDetails
        {
            Id = id,
            Title = title,
            Description = description,
            ImageUrl = image,
            Source = source,
        };
    }

    public static ChapterItem ToChapterItem(BridgeChapterDto chapter)
    {
        ArgumentNullException.ThrowIfNull(chapter);
        var id = LimitText(chapter.ResolveId(), MaxIdentifierLength);
        var name = LimitText(chapter.ResolveName(), MaxTitleLength);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = string.IsNullOrWhiteSpace(id) ? "Chapter" : $"Chapter {id}";
        }

        return new ChapterItem
        {
            Id = id,
            Name = name,
            IsRead = false,
        };
    }

    public static EpisodeVariantSet ToEpisodeVariantSet(BridgeEpisodeVariantSetDto payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var variants = new List<EpisodeVariant>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in payload.Variants)
        {
            if (variants.Count >= MaxEpisodeVariantsPerPayload)
            {
                break;
            }

            if (candidate is null)
            {
                continue;
            }

            var rawVariantId = ScraperBridgeJson.TrimOrEmpty(candidate.ResolveId());
            if (rawVariantId.Length > MaxIdentifierLength)
            {
                continue;
            }

            var id = NormalizeEpisodeVariantId(rawVariantId);
            if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
            {
                continue;
            }

            var episodes = MapChapterItems(candidate.Episodes, MaxEpisodesPerVariant);
            if (episodes.Count == 0)
            {
                continue;
            }

            var label = LimitText(candidate.ResolveLabel(), MaxTitleLength);
            variants.Add(new EpisodeVariant
            {
                Id = id,
                Label = string.IsNullOrWhiteSpace(label)
                    ? (id switch
                    {
                        "dub" => "Dub",
                        "sub" => "Sub",
                        _ => "Default",
                    })
                    : label,
                Episodes = episodes,
            });
        }

        var rawDefaultId = ScraperBridgeJson.TrimOrEmpty(payload.ResolveDefaultVariant());
        var defaultId = rawDefaultId.Length <= MaxIdentifierLength
            ? NormalizeEpisodeVariantId(rawDefaultId)
            : string.Empty;
        if (!variants.Any(variant => string.Equals(variant.Id, defaultId, StringComparison.OrdinalIgnoreCase)))
        {
            defaultId = variants.FirstOrDefault()?.Id ?? string.Empty;
        }

        return new EpisodeVariantSet
        {
            DefaultVariantId = defaultId,
            Variants = variants,
            Servers = payload.Servers
                .Where(static server => server is not null)
                .Take(8)
                .Select(server => new EpisodePlayerServer
                {
                    Id = ScraperBridgeJson.TrimOrEmpty(server.Id).ToLowerInvariant(),
                    Label = LimitText(server.Label, 64),
                    Host = ScraperBridgeJson.TrimOrEmpty(server.Host).ToLowerInvariant().TrimEnd('.'),
                })
                .Where(server => IsBridgeVariantId(server.Id)
                    && !string.IsNullOrWhiteSpace(server.Label)
                    && server.Host.Length is > 0 and <= 253
                    && server.Host.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
                .GroupBy(static server => server.Id, StringComparer.OrdinalIgnoreCase)
                .Select(static group => group.First())
                .ToArray(),
        };
    }

    internal static string NormalizeEpisodeVariantId(string? value)
    {
        var normalized = ScraperBridgeJson.TrimOrEmpty(value).ToLowerInvariant();
        return normalized switch
        {
            "sub" or "subbed" or "subtitle" or "subtitles" => "sub",
            "dub" or "dubbed" => "dub",
            "default" or "primary" => "default",
            _ => IsBridgeVariantId(normalized) ? normalized : string.Empty,
        };
    }

    private static bool IsBridgeVariantId(string value)
    {
        if (value.Length == 0 || value.Length > 32 || value[0] < 'a' || value[0] > 'z')
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            var ch = value[i];
            if ((ch < 'a' || ch > 'z') && (ch < '0' || ch > '9') && ch != '_' && ch != '-')
            {
                return false;
            }
        }

        return true;
    }

    public static ChapterContent ToChapterContent(
        BridgeChapterDetailsDto details,
        string fallbackMangaId,
        string fallbackChapterId)
    {
        ArgumentNullException.ThrowIfNull(details);
        var mangaId = ResolveIdWithFallback(details.ResolveMangaId(fallbackMangaId), fallbackMangaId);
        var chapterId = ResolveIdWithFallback(details.ResolveChapterId(fallbackChapterId), fallbackChapterId);

        return new ChapterContent
        {
            MangaId = mangaId,
            ChapterId = chapterId,
            PageUrls = ResolveBoundedPageUrls(details.ResolvePages()),
            Text = details.ResolveText(),
        };
    }

    public static EpisodePlayInfo ToEpisodePlayInfo(
        BridgeChapterDetailsDto details,
        string site,
        string fallbackSeriesId,
        string fallbackEpisodeId,
        string? title = null)
    {
        ArgumentNullException.ThrowIfNull(details);
        var seriesId = ResolveIdWithFallback(details.ResolveMangaId(fallbackSeriesId), fallbackSeriesId);
        var episodeId = ResolveIdWithFallback(details.ResolveChapterId(fallbackEpisodeId), fallbackEpisodeId);

        var pageUrl = LimitUrl(details.ResolveStreamPageUrl());
        if (string.IsNullOrWhiteSpace(pageUrl) && !string.IsNullOrWhiteSpace(episodeId))
        {

            if (episodeId.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                pageUrl = LimitUrl(episodeId);
            }
        }

        var embed = LimitUrl(details.ResolveEmbedUrl());
        if (string.IsNullOrWhiteSpace(embed))
        {
            embed = null;
        }

        var stream = LimitUrl(details.ResolveStreamUrl());
        if (string.IsNullOrWhiteSpace(stream))
        {
            stream = null;
        }

        var streamRef = LimitUrl(details.ResolveStreamReferer());
        if (string.IsNullOrWhiteSpace(streamRef))
        {
            streamRef = !string.IsNullOrWhiteSpace(pageUrl) ? pageUrl : embed;
        }

        var subtitleTracks = details.ResolveSubtitleTracks();
        var subLang = LimitText(details.ResolveSubtitleLanguage(), MaxSubtitleLanguageLength);
        if (string.IsNullOrWhiteSpace(subLang))
        {
            subLang = LimitText(
                subtitleTracks.FirstOrDefault(static track => track.IsDefault && !string.IsNullOrWhiteSpace(track.Language))?.Language
                    ?? subtitleTracks.FirstOrDefault(static track => !string.IsNullOrWhiteSpace(track.Language))?.Language
                    ?? subLang,
                MaxSubtitleLanguageLength);
        }

        return new EpisodePlayInfo
        {
            Site = site,
            SeriesId = seriesId,
            EpisodeId = episodeId,
            Title = string.IsNullOrWhiteSpace(title) ? episodeId : LimitText(title, MaxTitleLength),
            PageUrl = pageUrl,
            EmbedUrl = embed,
            StreamUrl = stream,
            StreamReferer = streamRef,


            HasSubtitles = details.ResolveHasSubtitles(defaultValue: subtitleTracks.Count > 0),
            SubtitleLanguage = string.IsNullOrEmpty(subLang) ? "en" : subLang,
            SubtitleTracks = subtitleTracks,
        };
    }

    public static List<MangaCard> MapCards(
        IEnumerable<BridgeMangaCardDto>? cards,
        string source,
        Func<BridgeMangaCardDto, string, MangaCard> mapCard)
    {
        ArgumentNullException.ThrowIfNull(mapCard);
        if (cards is null)
        {
            return [];
        }

        var results = new List<MangaCard>();
        foreach (var card in cards)
        {
            if (results.Count >= MaxCardsPerPayload)
            {
                break;
            }

            if (IsLikelyInvalidCard(card))
            {
                continue;
            }

            results.Add(mapCard(card, source));
        }

        return results;
    }

    public static IReadOnlyList<ChapterItem> MapChapterItems(
        IEnumerable<BridgeChapterDto>? chapters,
        int maximumCount = MaxChaptersPerPayload)
    {
        var results = new List<ChapterItem>();
        if (chapters is null || maximumCount <= 0)
        {
            return results;
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chapter in chapters)
        {
            if (results.Count >= maximumCount || results.Count >= MaxChaptersPerPayload)
            {
                break;
            }

            if (chapter is null)
            {
                continue;
            }

            var rawId = ScraperBridgeJson.TrimOrEmpty(chapter.ResolveId());
            if (rawId.Length > MaxIdentifierLength)
            {
                continue;
            }

            var mapped = ToChapterItem(chapter);
            if (string.IsNullOrWhiteSpace(mapped.Id) || !seenIds.Add(mapped.Id))
            {
                continue;
            }

            results.Add(mapped);
        }

        return results;
    }

    private static IReadOnlyList<string> ResolveBoundedPageUrls(IReadOnlyList<string>? rawPages)
    {
        var pages = new List<string>();
        if (rawPages is null)
        {
            return pages;
        }

        foreach (var rawPage in rawPages)
        {
            if (pages.Count >= MaxChapterPagesPerPayload)
            {
                break;
            }

            var page = LimitUrl(rawPage);
            if (string.IsNullOrWhiteSpace(page))
            {
                continue;
            }

            pages.Add(page);
        }

        return pages;
    }

    public static string LimitUrl(string? value)
    {
        var trimmed = ScraperBridgeJson.TrimOrEmpty(value);
        if (trimmed.Length > MaxUrlLength || trimmed.Any(char.IsControl))
        {
            return string.Empty;
        }

        return trimmed;
    }

    public static string LimitText(string? value, int maximumLength)
    {
        var trimmed = ScraperBridgeJson.TrimOrEmpty(value);
        return trimmed.Length <= maximumLength ? trimmed : trimmed[..maximumLength];
    }

    private static string ResolveIdWithFallback(string? resolvedId, string fallbackId)
    {
        var id = LimitText(resolvedId, MaxIdentifierLength);
        return string.IsNullOrWhiteSpace(id) ? LimitText(fallbackId, MaxIdentifierLength) : id;
    }

    private static int AdvanceOffset(int offset, int amount)
    {
        if (amount <= 0 || offset >= int.MaxValue - amount)
        {
            return Math.Max(0, offset);
        }

        return Math.Max(0, offset) + amount;
    }

    private sealed class CardKeyComparer : IEqualityComparer<(string Source, string Id)>
    {
        public static readonly CardKeyComparer Instance = new();
        public bool Equals((string Source, string Id) x, (string Source, string Id) y) =>
            string.Equals(x.Source, y.Source, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Id, y.Id, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Source, string Id) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Source ?? string.Empty),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Id ?? string.Empty));
    }
}
