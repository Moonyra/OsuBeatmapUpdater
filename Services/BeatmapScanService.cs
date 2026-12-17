using OsuBeatmapUpdater.Models;

namespace OsuBeatmapUpdater.Services;

public sealed record ScanProgress(string Message, int CompletedRequests, int TotalRequests, bool IsIndeterminate);

public sealed record BeatmapScanResult(
    IReadOnlyList<BeatmapSetEntry> Entries,
    int ApiRequestCount,
    int SkippedLocalOnly,
    int SkippedDeleted);

public sealed class BeatmapScanService
{
    private static readonly TimeSpan RequestSpacing = TimeSpan.FromMilliseconds(300);

    public async Task<BeatmapScanResult> ScanAsync(
        string dataFolder,
        string clientId,
        string clientSecret,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(new("Reading the osu!lazer library …", 0, 0, true));

        var scan = await Task.Run(
            () => LazerLibrary.Read(dataFolder, cancellationToken),
            cancellationToken);

        var entries = scan.Sets
            .OrderBy(set => set.Artist, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(set => set.Title, StringComparer.CurrentCultureIgnoreCase)
            .Select(set => new BeatmapSetEntry
            {
                OnlineId = set.OnlineId,
                Artist = set.Artist,
                Title = set.Title,
                LocalBeatmaps = set.Beatmaps.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<string>)kv.Value)
            })
            .ToList();

        if (entries.Count == 0)
        {
            return new BeatmapScanResult(entries, 0, scan.SkippedLocalOnly, scan.SkippedDeleted);
        }

        progress?.Report(new("Authenticating with the osu! API …", 0, 0, false));

        using var api = new OsuApiClient();
        await api.AuthenticateAsync(clientId, clientSecret, cancellationToken);

        // Pass 1: compare every local difficulty, 50 per request.
        var batches = entries
            .SelectMany(entry => entry.LocalBeatmaps.Keys)
            .Distinct()
            .Chunk(OsuApiClient.MaxBatchSize)
            .ToList();

        var online = new Dictionary<int, OnlineBeatmap>();
        for (var index = 0; index < batches.Count; index++)
        {
            if (index > 0)
                await Task.Delay(RequestSpacing, cancellationToken);

            progress?.Report(new(
                $"Checking beatmaps online … Request {index + 1} / {batches.Count}",
                index,
                batches.Count,
                false));

            foreach (var beatmap in await api.GetBeatmapsAsync(batches[index], cancellationToken))
            {
                online[beatmap.Id] = beatmap;
            }
        }

        if (online.Count == 0 || !online.Values.Any(beatmap => beatmap.Checksum != null))
        {
            throw new InvalidOperationException(
                "The API returned no usable beatmap data with checksums. A comparison is not possible.");
        }

        foreach (var entry in entries)
        {
            BeatmapComparisonService.Evaluate(entry, online);
        }

        // Pass 2: sets that changed online after all of their local difficulties may have
        // gained new difficulties. Only those are fetched in full, one request per set.
        var candidates = entries
            .Where(entry => BeatmapComparisonService.MayHaveNewDifficulties(entry, online))
            .ToList();

        var total = batches.Count + candidates.Count;
        for (var index = 0; index < candidates.Count; index++)
        {
            await Task.Delay(RequestSpacing, cancellationToken);

            progress?.Report(new(
                $"Checking for new difficulties … Set {index + 1} / {candidates.Count}",
                batches.Count + index,
                total,
                false));

            var set = await api.GetBeatmapSetAsync(candidates[index].OnlineId, cancellationToken);
            if (set != null)
                BeatmapComparisonService.EvaluateFullSet(candidates[index], set);
        }

        progress?.Report(new("Finished checking beatmaps.", total, total, false));
        return new BeatmapScanResult(entries, total, scan.SkippedLocalOnly, scan.SkippedDeleted);
    }
}
