using Realms;

namespace OsuBeatmapUpdater.Services;

/// <param name="Beatmaps">Online beatmap ID to the local MD5 checksums. A difficulty can have several
/// checksums when lazer holds more than one copy of the same set.</param>
public sealed record LocalBeatmapSet(int OnlineId, string Artist, string Title, Dictionary<int, HashSet<string>> Beatmaps);

public sealed record LibraryScanResult(List<LocalBeatmapSet> Sets, int SkippedLocalOnly, int SkippedDeleted);

/// <summary>
/// Reads the beatmap library from osu!lazer's client.realm.
/// The database is copied to a temporary folder first so lazer is not affected
/// and the original file remains unchanged.
/// </summary>
public static class LazerLibrary
{
    public static string? DetectDataFolder()
    {
        var defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "osu");

        // If the lazer data folder was moved, storage.ini contains the new path.
        var ini = Path.Combine(defaultDir, "storage.ini");
        if (File.Exists(ini))
        {
            foreach (var line in File.ReadLines(ini))
            {
                var idx = line.IndexOf('=');
                if (idx > 0 && line[..idx].Trim().Equals("FullPath", StringComparison.OrdinalIgnoreCase))
                {
                    var path = line[(idx + 1)..].Trim();
                    if (Directory.Exists(path)) return path;
                }
            }
        }

        return Directory.Exists(defaultDir) ? defaultDir : null;
    }

    public static LibraryScanResult Read(string dataFolder, CancellationToken ct)
    {
        var source = Path.Combine(dataFolder, "client.realm");
        if (!File.Exists(source))
            throw new FileNotFoundException($"No client.realm was found in '{dataFolder}'.");

        var tempDir = Path.Combine(Path.GetTempPath(), "OsuBeatmapUpdater", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tempRealm = Path.Combine(tempDir, "client.realm");

        try
        {
            using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var dst = new FileStream(tempRealm, FileMode.Create, FileAccess.Write))
            {
                src.CopyTo(dst);
            }

            // Dynamic mode reads the schema from the file, so no version-specific
            // model classes are required.
            var config = new RealmConfiguration(tempRealm) { IsDynamic = true };
            using var realm = Realm.GetInstance(config);

            if (!realm.Schema.TryFindObjectSchema("BeatmapSet", out _))
                throw new InvalidOperationException("The database does not contain a 'BeatmapSet' class. Is this really osu!lazer's client.realm?");

            var result = new Dictionary<int, LocalBeatmapSet>();
            int skippedLocal = 0, skippedDeleted = 0;

            foreach (var set in realm.DynamicApi.All("BeatmapSet"))
            {
                ct.ThrowIfCancellationRequested();

                if (set.DynamicApi.Get<bool>("DeletePending"))
                {
                    skippedDeleted++;
                    continue;
                }

                var setOnlineId = set.DynamicApi.Get<int>("OnlineID");
                if (setOnlineId <= 0)
                {
                    skippedLocal++; // Never uploaded or locally created.
                    continue;
                }

                var beatmapsById = new Dictionary<int, HashSet<string>>(); // Online beatmap ID -> local MD5 checksums.
                string artist = "", title = "";
                var hasLocalOnlyDifficulty = false;

                foreach (var beatmap in set.DynamicApi.GetList<IRealmObject>("Beatmaps"))
                {
                    var beatmapOnlineId = beatmap.DynamicApi.Get<int>("OnlineID");
                    if (beatmapOnlineId <= 0)
                    {
                        hasLocalOnlyDifficulty = true;
                        continue;
                    }

                    var md5 = beatmap.DynamicApi.Get<string>("MD5Hash");
                    if (!string.IsNullOrEmpty(md5))
                        AddChecksum(beatmapsById, beatmapOnlineId, md5);

                    if (title.Length == 0)
                    {
                        var meta = beatmap.DynamicApi.Get<IRealmObject?>("Metadata");
                        if (meta != null)
                        {
                            artist = meta.DynamicApi.Get<string>("Artist") ?? "";
                            title = meta.DynamicApi.Get<string>("Title") ?? "";
                        }
                    }
                }

                // Skip sets with local difficulties because an update could overwrite them.
                if (hasLocalOnlyDifficulty || beatmapsById.Count == 0)
                {
                    skippedLocal++;
                    continue;
                }

                // lazer can hold several copies of one set (for example an old and an updated one).
                // Keep every checksum so a set counts as up to date if any local copy matches.
                if (result.TryGetValue(setOnlineId, out var existing))
                {
                    foreach (var (id, checksums) in beatmapsById)
                        foreach (var checksum in checksums)
                            AddChecksum(existing.Beatmaps, id, checksum);
                }
                else
                    result[setOnlineId] = new LocalBeatmapSet(
                        setOnlineId,
                        artist.Length > 0 ? artist : "(unknown)",
                        title.Length > 0 ? title : $"Set {setOnlineId}",
                        beatmapsById);
            }

            return new LibraryScanResult(result.Values.ToList(), skippedLocal, skippedDeleted);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { /* Temporary leftovers are harmless. */ }
        }
    }

    private static void AddChecksum(Dictionary<int, HashSet<string>> beatmaps, int id, string checksum)
    {
        if (!beatmaps.TryGetValue(id, out var checksums))
            beatmaps[id] = checksums = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        checksums.Add(checksum);
    }
}
