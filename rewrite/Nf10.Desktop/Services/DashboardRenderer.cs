using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Nf10.Core.Models;

namespace Nf10.Desktop.Services;

internal sealed record DashboardLatestRowPlan(IReadOnlyList<MangaCard> Cards);

internal sealed record DashboardRenderPlan(
    IReadOnlyList<MangaCard> HeroCards,
    IReadOnlyList<MangaCard> LatestCards,
    IReadOnlyList<DashboardLatestRowPlan> LatestRows,
    IReadOnlyList<MangaCard> PopularCards,
    bool SkipHeroPopularRender = false);

internal sealed class DashboardRenderer
{
    internal const int MaxHeroCards = 60;

    public DashboardRenderPlan BuildPlan(HomePayload? payload, bool isSearchModeActive)
    {
        if (payload is null)
        {
            return new DashboardRenderPlan([], [], [], [], isSearchModeActive);
        }

        var latest = DedupeCards(payload.Updated ?? []);
        var latestRows = BuildLatestRows(latest, isSearchModeActive);
        if (isSearchModeActive)
        {

            return new DashboardRenderPlan([], latest, latestRows, [], SkipHeroPopularRender: true);
        }

        var heroCards = BuildHeroCards(payload);
        var popularCards = BuildPopularCards(payload);

        return new DashboardRenderPlan(heroCards, latest, latestRows, popularCards);
    }

    public static (List<MangaCard> Immediate, List<MangaCard> Deferred) PartitionHeroCards(
        IReadOnlyList<MangaCard> heroCards,
        int immediateCount)
    {
        return PartitionCards(heroCards, immediateCount);
    }

    public static (List<MangaCard> Immediate, List<MangaCard> Deferred) PartitionLatestCards(
        IReadOnlyList<MangaCard> latestCards,
        int immediateCount)
    {
        return PartitionCards(latestCards, immediateCount);
    }

    public static (List<MangaCard> Immediate, List<MangaCard> Deferred) PartitionPopularCards(
        IReadOnlyList<MangaCard> popularCards,
        int immediateCount)
    {
        return PartitionCards(popularCards, immediateCount);
    }

    private static (List<MangaCard> Immediate, List<MangaCard> Deferred) PartitionCards(
        IReadOnlyList<MangaCard>? cards,
        int immediateCount)
    {
        var materialized = MaterializeCards(cards);
        if (materialized.Count == 0)
        {
            return ([], []);
        }

        if (immediateCount <= 0)
        {
            return ([], materialized);
        }

        if (materialized.Count <= immediateCount)
        {
            return (materialized, []);
        }

        var immediate = new List<MangaCard>(immediateCount);
        var deferred = new List<MangaCard>(materialized.Count - immediateCount);
        for (var i = 0; i < materialized.Count; i++)
        {
            if (i < immediateCount)
            {
                immediate.Add(materialized[i]);
            }
            else
            {
                deferred.Add(materialized[i]);
            }
        }

        return (immediate, deferred);
    }

    public static List<List<MangaCard>> ChunkCards(IReadOnlyList<MangaCard>? cards, int chunkSize)
    {
        var materialized = MaterializeCards(cards);
        if (materialized.Count == 0 || chunkSize <= 0)
        {
            return [];
        }

        var chunkCount = (materialized.Count + chunkSize - 1) / chunkSize;
        var chunks = new List<List<MangaCard>>(chunkCount);
        for (var offset = 0; offset < materialized.Count; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, materialized.Count - offset);
            var chunk = new List<MangaCard>(count);
            for (var i = 0; i < count; i++)
            {
                chunk.Add(materialized[offset + i]);
            }

            chunks.Add(chunk);
        }

        return chunks;
    }

    public static int GetLatestColumnCount(bool isSearchModeActive) =>
        isSearchModeActive ? 3 : 2;

    public static int GetLatestRowCount(int cardCount, bool isSearchModeActive)
    {
        if (cardCount <= 0)
        {
            return 0;
        }

        var cols = GetLatestColumnCount(isSearchModeActive);
        return (cardCount + cols - 1) / cols;
    }

    public static string BuildLayoutFingerprint(bool isSearchModeActive) =>
        $"cols:{GetLatestColumnCount(isSearchModeActive)}|skipHeroPopular:{isSearchModeActive}";

    public static string BuildRenderSignature(
        IReadOnlyList<MangaCard> heroCards,
        IReadOnlyList<MangaCard> latestCards,
        IReadOnlyList<MangaCard> popularCards,
        bool isSearchModeActive)
    {
        var signature = new StringBuilder(256);
        signature.Append(BuildLayoutFingerprint(isSearchModeActive));
        signature.Append('|');
        AppendCardKeys(signature, heroCards);
        signature.Append('|');
        AppendCardKeys(signature, latestCards);
        signature.Append('|');
        AppendCardKeys(signature, popularCards);
        return signature.ToString();
    }

    private static void AppendCardKeys(StringBuilder signature, IReadOnlyList<MangaCard> cards)
    {
        var wroteKey = false;
        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            if (card is null)
            {
                continue;
            }

            if (wroteKey)
            {
                signature.Append('\u001f');
            }

            signature.Append(BuildCardKey(card));
            wroteKey = true;
        }
    }

    public IReadOnlyList<DashboardLatestRowPlan> BuildLatestRows(IReadOnlyList<MangaCard> cards, bool isSearchModeActive)
    {
        var filteredCards = MaterializeCards(cards);
        var cols = GetLatestColumnCount(isSearchModeActive);
        var rows = new List<DashboardLatestRowPlan>(GetLatestRowCount(filteredCards.Count, isSearchModeActive));

        for (var i = 0; i < filteredCards.Count; i += cols)
        {
            var rowCards = new List<MangaCard>(cols);
            for (var c = 0; c < cols && (i + c) < filteredCards.Count; c++)
            {
                rowCards.Add(filteredCards[i + c]);
            }

            rows.Add(new DashboardLatestRowPlan(rowCards));
        }

        return rows;
    }

    public UIElement CreateHeroItem(
        MangaCard card,
        Func<string?, UIElement> createPosterImage,
        Func<MangaCard, Task> openSeriesAsync,
        Action<string?> setHeroBackdrop,
        Action<UIElement, double> attachHoverScaleAnimation,
        Action<MangaCard>? onPrefetchSeries = null)
    {
        return DashboardCardFactory.CreateHeroItem(
            card,
            createPosterImage,
            openSeriesAsync,
            setHeroBackdrop,
            attachHoverScaleAnimation,
            onPrefetchSeries);
    }

    public UIElement CreateLatestCard(
        MangaCard card,
        int column,
        bool isSearchModeActive,
        string sourceLabel,
        bool hasReadProgress,
        string? continueLabel,
        string? cachedLatestChapter,
        Func<string?, UIElement> createPosterImage,
        Func<MangaCard, Task> openSeriesAsync,
        Action<UIElement, double> attachHoverScaleAnimation,
        Action<Button> attachButtonRipple,
        Func<Border> createSweepOverlay,
        Action<Button, Border> attachOverlaySweep,
        Action<TextBlock> onLatestChapterTextCreated,
        Action<MangaCard>? onPrefetchSeries = null)
    {
        return DashboardCardFactory.CreateLatestCard(
            card,
            column,
            isSearchModeActive,
            sourceLabel,
            hasReadProgress,
            continueLabel,
            cachedLatestChapter,
            createPosterImage,
            openSeriesAsync,
            attachHoverScaleAnimation,
            attachButtonRipple,
            createSweepOverlay,
            attachOverlaySweep,
            onLatestChapterTextCreated,
            onPrefetchSeries);
    }

    public UIElement CreatePopularItem(
        int rank,
        MangaCard card,
        string sourceLabel,
        string? cachedLatestChapter,
        Func<string?, UIElement> createPosterImage,
        Func<MangaCard, Task> openSeriesAsync,
        Action<UIElement, double> attachHoverScaleAnimation,
        Action<Button> attachButtonRipple,
        Func<Border> createSweepOverlay,
        Action<Button, Border> attachOverlaySweep,
        Action<TextBlock> onLatestChapterTextCreated,
        Action<MangaCard>? onPrefetchSeries = null)
    {
        return DashboardCardFactory.CreatePopularItem(
            rank,
            card,
            sourceLabel,
            cachedLatestChapter,
            createPosterImage,
            openSeriesAsync,
            attachHoverScaleAnimation,
            attachButtonRipple,
            createSweepOverlay,
            attachOverlaySweep,
            onLatestChapterTextCreated,
            onPrefetchSeries);
    }

    public static string BuildCardKey(MangaCard card)
    {
        if (card is null)
        {
            return string.Empty;
        }

        return $"{card.Source}|{card.Id}";
    }

    private static List<MangaCard> BuildHeroCards(HomePayload payload)
    {
        var popular = payload.Popular ?? [];
        var updated = payload.Updated ?? [];
        var heroSeed = popular.Count > 0
            ? popular.Concat(updated)
            : updated.AsEnumerable();

        return DedupeCards(heroSeed, MaxHeroCards);
    }

    private static List<MangaCard> BuildPopularCards(HomePayload payload)
    {
        return DedupeCards(payload.Popular ?? []);
    }

    private static List<MangaCard> DedupeCards(IEnumerable<MangaCard> cards, int? maxCount = null)
    {
        if (maxCount is <= 0)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = maxCount.HasValue
            ? new List<MangaCard>(maxCount.Value)
            : new List<MangaCard>();

        foreach (var card in cards)
        {
            if (card is null)
            {
                continue;
            }

            if (!seen.Add(BuildCardKey(card)))
            {
                continue;
            }

            result.Add(card);
            if (maxCount.HasValue && result.Count >= maxCount.Value)
            {
                break;
            }
        }

        return result;
    }

    private static List<MangaCard> MaterializeCards(IReadOnlyList<MangaCard>? cards)
    {
        if (cards is null || cards.Count == 0)
        {
            return [];
        }


        if (cards is List<MangaCard> materialized && materialized.All(static card => card is not null))
        {
            return materialized;
        }

        return cards.Where(static card => card is not null).ToList();
    }
}
