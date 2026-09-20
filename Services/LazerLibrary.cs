using Realms;

namespace OsuBeatmapUpdater.Services;

public sealed record LocalBeatmapSet(int OnlineId, string Artist, string Title, Dictionary<int, string> Beatmaps);

public sealed record LibraryScanResult(List<LocalBeatmapSet> Sets, int SkippedLocalOnly, int SkippedDeleted);

/// <summary>
/// Liest die Beatmap-Bibliothek aus der client.realm von osu!lazer.
/// Die Datenbank wird vorher in einen Temp-Ordner kopiert, damit lazer nicht gestört wird
/// und die Originaldatei garantiert unverändert bleibt.
/// </summary>
public static class LazerLibrary
{
    public static string? DetectDataFolder()
    {
        var defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "osu");

        // Wurde der lazer-Datenordner verschoben, steht der neue Pfad in storage.ini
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

            // Dynamischer Modus: Das Schema wird aus der Datei gelesen, wir brauchen keine eigenen Model-Klassen,
            // die exakt zur lazer-Version passen müssten.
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
                    skippedLocal++; // nie hochgeladen bzw. lokal bearbeitet
                    continue;
                }

                var beatmapsById = new Dictionary<int, string>(); // Beatmap-Online-ID -> lokaler MD5-Hash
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
                        beatmapsById[beatmapOnlineId] = md5;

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

                // Sets mit lokal erstellten/bearbeiteten Diffs nicht anfassen - ein Update würde sie überschreiben.
                if (hasLocalOnlyDifficulty || beatmapsById.Count == 0)
                {
                    skippedLocal++;
                    continue;
                }

                if (result.TryGetValue(setOnlineId, out var existing))
                    {
                    foreach (var kv in beatmapsById)
                        existing.Beatmaps.TryAdd(kv.Key, kv.Value);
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
            try { Directory.Delete(tempDir, true); } catch { /* Temp-Reste sind egal */ }
        }
    }
}
