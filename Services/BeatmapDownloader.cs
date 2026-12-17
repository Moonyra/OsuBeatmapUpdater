using System.Net;

namespace OsuBeatmapUpdater.Services;

public enum DownloadResult
{
    Downloaded,
    AlreadyExists
}

public static class BeatmapDownloader
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("OsuBeatmapUpdater/1.0");
        return client;
    }

    public static async Task<DownloadResult> DownloadAsync(
        string url, string folder, int setId, string displayName, DateTimeOffset? onlineLastUpdated, CancellationToken ct)
    {
        var target = Path.Combine(folder, $"{setId} {Sanitize(displayName)}.osz");

        // Reuse an earlier download only if it was made after the set's last online update.
        // Otherwise it is an older version and gets replaced.
        if (File.Exists(target) &&
            (onlineLastUpdated is null || File.GetLastWriteTimeUtc(target) > onlineLastUpdated.Value.UtcDateTime))
            return DownloadResult.AlreadyExists;

        var tmp = target + ".part";

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);

                var retryable = resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500;
                if (retryable && attempt < 4)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
                    continue;
                }

                resp.EnsureSuccessStatusCode();

                await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    await resp.Content.CopyToAsync(fs, ct);
                break;
            }

            // An .osz file is a ZIP archive beginning with "PK". Reject mirror error pages.
            bool isZip;
            using (var fs = File.OpenRead(tmp))
            {
                var header = new byte[2];
                isZip = fs.ReadAtLeast(header, 2, throwOnEndOfStream: false) == 2 && header[0] == (byte)'P' && header[1] == (byte)'K';
            }

            if (!isZip)
                throw new InvalidDataException("The mirror response is not a valid .osz file.");

            File.Move(tmp, target, overwrite: true);
            return DownloadResult.Downloaded;
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* Ignore cleanup errors. */ }
            throw;
        }
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray())
            .Trim()
            .TrimEnd('.', ' ');
        return cleaned.Length > 100 ? cleaned[..100].TrimEnd('.', ' ') : cleaned;
    }
}
