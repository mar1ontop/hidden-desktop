using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Nf10.Desktop;


public static class NewChapterNotificationPolicy
{
    public const int DefaultMinBalloonIntervalMs = 900;


    public static string BuildBody(
        string? mangaTitle,
        string? latestChapterName = null,
        bool isAnimeEpisode = false)
    {
        var title = string.IsNullOrWhiteSpace(mangaTitle)
            ? "this series"
            : mangaTitle.Trim();


        if (title.Length > 48)
        {
            title = title[..45] + "...";
        }

        var body = $"This {title} got a new {(isAnimeEpisode ? "episode" : "chapter")}.";
        var chapter = latestChapterName?.Trim();
        if (!string.IsNullOrWhiteSpace(chapter))
        {
            if (chapter.Length > 40)
            {
                chapter = chapter[..37] + "...";
            }

            body += "\n" + chapter;
        }

        return body;
    }

    public static string BuildTitle() => "Hidden";


    public static string BuildDedupeKey(string? site, string? mangaId, string? latestChapterIdOrName)
    {
        var s = (site ?? string.Empty).Trim().ToLowerInvariant();
        var m = (mangaId ?? string.Empty).Trim().ToLowerInvariant();
        var c = (latestChapterIdOrName ?? string.Empty).Trim().ToLowerInvariant();
        return $"{s}|{m}|{c}";
    }


    private static bool PassesNotifyGuards(
        bool settingEnabled,
        [NotNullWhen(true)] string? dedupeKey,
        bool hasUpdate)
        => settingEnabled && hasUpdate && !string.IsNullOrWhiteSpace(dedupeKey);

    public static bool MayNotify(
        bool settingEnabled,
        string? dedupeKey,
        ConcurrentDictionary<string, byte>? seenKeys,
        bool hasUpdate)
    {
        if (!PassesNotifyGuards(settingEnabled, dedupeKey, hasUpdate))
        {
            return false;
        }

        if (seenKeys is null)
        {
            return true;
        }

        return !seenKeys.ContainsKey(dedupeKey);
    }


    public static bool TryClaimNotify(
        bool settingEnabled,
        string? dedupeKey,
        ConcurrentDictionary<string, byte>? seenKeys,
        bool hasUpdate)
    {
        if (!PassesNotifyGuards(settingEnabled, dedupeKey, hasUpdate))
        {
            return false;
        }

        if (seenKeys is null)
        {
            return true;
        }

        return seenKeys.TryAdd(dedupeKey, 0);
    }


    public static void AbandonNotify(
        ConcurrentDictionary<string, byte>? seenKeys,
        string? dedupeKey)
    {
        if (seenKeys is null || string.IsNullOrWhiteSpace(dedupeKey))
        {
            return;
        }

        seenKeys.TryRemove(dedupeKey, out _);
    }


    public static bool ShouldNotify(
        bool settingEnabled,
        string? dedupeKey,
        ConcurrentDictionary<string, byte>? seenKeys,
        bool hasUpdate)
        => TryClaimNotify(settingEnabled, dedupeKey, seenKeys, hasUpdate);


    public static bool IsWithinThrottleWindow(
        DateTime lastBalloonUtc,
        DateTime nowUtc,
        int minIntervalMs = DefaultMinBalloonIntervalMs)
    {
        if (minIntervalMs <= 0)
        {
            return false;
        }

        if (lastBalloonUtc == DateTime.MinValue)
        {
            return false;
        }

        return (nowUtc - lastBalloonUtc).TotalMilliseconds < minIntervalMs;
    }


    public static int ThrottleDelayMs(
        DateTime lastBalloonUtc,
        DateTime nowUtc,
        int minIntervalMs = DefaultMinBalloonIntervalMs)
    {
        if (!IsWithinThrottleWindow(lastBalloonUtc, nowUtc, minIntervalMs))
        {
            return 0;
        }

        var elapsed = (nowUtc - lastBalloonUtc).TotalMilliseconds;
        return Math.Max(1, (int)Math.Ceiling(minIntervalMs - elapsed));
    }
}
