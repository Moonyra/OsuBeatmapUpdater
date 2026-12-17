using System.Globalization;
using OsuBeatmapUpdater.Models;

namespace OsuBeatmapUpdater.Services;

/// <param name="Succeeded">True once the set is available in the download folder.</param>
public sealed record DownloadProgress(
    BeatmapSetEntry Entry,
    string State,
    int Completed,
    int Total,
    bool Succeeded = false);

public sealed record DownloadSummary(int Downloaded, int Failed);

public sealed class BeatmapDownloadService
{
    public const string WaitingState = "Waiting";
    public const string CancelledState = "Cancelled";

    public async Task<DownloadSummary> DownloadAsync(
        IReadOnlyList<BeatmapSetEntry> entries,
        string folder,
        string urlTemplate,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var total = entries.Count;
        var completed = 0;
        var downloaded = 0;
        var failed = 0;

        foreach (var entry in entries)
        {
            progress?.Report(new DownloadProgress(entry, WaitingState, 0, total));
        }

        await Parallel.ForEachAsync(
            entries,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 2,
                CancellationToken = cancellationToken
            },
            async (entry, token) =>
            {
                var state = "Downloading …";
                var succeeded = false;
                progress?.Report(new DownloadProgress(entry, state, Volatile.Read(ref completed), total));

                try
                {
                    var url = string.Format(CultureInfo.InvariantCulture, urlTemplate, entry.OnlineId);
                    var result = await BeatmapDownloader.DownloadAsync(
                        url,
                        folder,
                        entry.OnlineId,
                        entry.DisplayName,
                        entry.OnlineLastUpdated,
                        token);

                    Interlocked.Increment(ref downloaded);
                    succeeded = true;
                    state = result == DownloadResult.AlreadyExists ? "Already exists" : "Finished";
                }
                catch (OperationCanceledException)
                {
                    state = CancelledState;
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    state = "Error: " + ex.Message;
                }
                finally
                {
                    var finished = Interlocked.Increment(ref completed);
                    progress?.Report(new DownloadProgress(entry, state, finished, total, succeeded));
                }
            });

        return new DownloadSummary(downloaded, failed);
    }
}
