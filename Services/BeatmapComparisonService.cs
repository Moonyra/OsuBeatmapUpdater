using System.Globalization;
using OsuBeatmapUpdater.Models;

namespace OsuBeatmapUpdater.Services;

public static class BeatmapComparisonService
{
    // A set whose online "last updated" is this much newer than all of its known difficulties
    // changed in some other way, most likely through a newly added difficulty.
    private static readonly TimeSpan SetChangeTolerance = TimeSpan.FromMinutes(10);

    public static void Evaluate(
        BeatmapSetEntry entry,
        IReadOnlyDictionary<int, OnlineBeatmap> online)
    {
        var changed = 0;
        var removed = 0;
        DateTimeOffset? latest = null;

        foreach (var (id, localChecksums) in entry.LocalBeatmaps)
        {
            if (!online.TryGetValue(id, out var beatmap))
            {
                removed++;
                continue;
            }

            if (beatmap.Checksum != null && !localChecksums.Contains(beatmap.Checksum))
            {
                changed++;
            }

            latest = Max(latest, beatmap.LastUpdated);
            latest = Max(latest, beatmap.SetLastUpdated);
        }

        entry.OnlineLastUpdated = latest;
        var lastUpdated = FormatDate(latest);

        if (removed == entry.LocalBeatmaps.Count)
        {
            entry.Status = EntryStatus.NotFoundOnline;
            entry.Details = "None of the difficulties are still available online.";
        }
        else if (changed > 0 || removed > 0)
        {
            var details = new List<string>();
            if (changed > 0) details.Add($"{changed} {Difficulties(changed)} changed");
            if (removed > 0) details.Add($"{removed} {Difficulties(removed)} removed online");

            entry.Status = EntryStatus.Outdated;
            entry.Details = $"{string.Join(", ", details)} (updated online: {lastUpdated})";
            entry.IsSelected = true;
        }
        else
        {
            entry.Status = EntryStatus.UpToDate;
            entry.Details = $"Last updated: {lastUpdated}";
        }
    }

    /// <summary>
    /// True if an up-to-date set changed online after all of its local difficulties did.
    /// Such sets are then checked one by one for difficulties that are missing locally.
    /// </summary>
    public static bool MayHaveNewDifficulties(
        BeatmapSetEntry entry,
        IReadOnlyDictionary<int, OnlineBeatmap> online)
    {
        if (entry.Status != EntryStatus.UpToDate)
            return false;

        DateTimeOffset? setUpdated = null;
        DateTimeOffset? newestDifficulty = null;

        foreach (var id in entry.LocalBeatmaps.Keys)
        {
            if (!online.TryGetValue(id, out var beatmap))
                continue;

            setUpdated = Max(setUpdated, beatmap.SetLastUpdated);
            newestDifficulty = Max(newestDifficulty, beatmap.LastUpdated);
        }

        return setUpdated is { } set && newestDifficulty is { } difficulty
            && set - difficulty > SetChangeTolerance;
    }

    /// <summary>Marks the entry as incomplete if the online set has difficulties that are missing locally.</summary>
    public static void EvaluateFullSet(BeatmapSetEntry entry, OnlineBeatmapSet set)
    {
        var added = set.BeatmapIds.Count(id => !entry.LocalBeatmaps.ContainsKey(id));
        if (added == 0)
            return;

        entry.OnlineLastUpdated = Max(entry.OnlineLastUpdated, set.LastUpdated);
        entry.Status = EntryStatus.Incomplete;
        entry.Details = $"{added} new {Difficulties(added)} online (updated online: {FormatDate(entry.OnlineLastUpdated)})";
        entry.IsSelected = true;
    }

    private static string Difficulties(int count) => count == 1 ? "difficulty" : "difficulties";

    private static string FormatDate(DateTimeOffset? date) =>
        date?.ToLocalTime().ToString("d", CultureInfo.CurrentCulture) ?? "?";

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : (a > b ? a : b);
}
