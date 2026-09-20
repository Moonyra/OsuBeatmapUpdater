using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace OsuBeatmapUpdater.Services;

public sealed record OnlineBeatmapSet(int Id, string Status, DateTimeOffset? LastUpdated, HashSet<string> Checksums);

public sealed record OnlineBeatmap(int Id, int SetId, string? Checksum, DateTimeOffset? LastUpdated);

/// <summary>Minimaler osu!-API-v2-Client (Client-Credentials, nur öffentliche Daten).</summary>
public sealed class OsuApiClient : IDisposable
{
    // Token wird zwischengespeichert, damit nicht bei jedem Klick auf "Bibliothek prüfen"
    // ein neuer Token angefordert wird (der Token-Endpunkt hat ein strenges Rate-Limit).
    private static readonly object TokenLock = new();
    private static string? _cachedToken;
    private static string? _cachedKey;
    private static DateTime _cachedExpiryUtc;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private string? _token;

    public OsuApiClient()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("OsuBeatmapUpdater/1.0");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task AuthenticateAsync(string clientId, string clientSecret, CancellationToken ct)
    {
        var key = clientId + ":" + clientSecret;

        lock (TokenLock)
        {
            if (_cachedToken != null && _cachedKey == key && DateTime.UtcNow < _cachedExpiryUtc)
            {
                _token = _cachedToken;
                return;
            }
        }

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["grant_type"] = "client_credentials",
            ["scope"] = "public"
        });

        using var resp = await _http.PostAsync("https://osu.ppy.sh/oauth/token", content, ct);

        if (!resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var wait = resp.Headers.RetryAfter?.Delta;
                    var hint = wait is { } w ? $" (about {Math.Ceiling(w.TotalSeconds)} seconds)" : " (a few minutes)";
                throw new InvalidOperationException(
                    "The osu! API is currently blocking sign-ins because of too many requests (HTTP 429). " +
                    $"Your credentials are not necessarily incorrect. Please wait{hint} and try again.");
            }

            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
                throw new InvalidOperationException(
                    $"The osu! API rejected the credentials (HTTP {(int)resp.StatusCode}). Check the client ID and client secret.");

            throw new InvalidOperationException($"Sign-in to the osu! API failed (HTTP {(int)resp.StatusCode}).");
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        _token = doc.RootElement.GetProperty("access_token").GetString();

        var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var seconds)
            ? seconds
            : 3600;

        lock (TokenLock)
        {
            _cachedToken = _token;
            _cachedKey = key;
            _cachedExpiryUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 300));
        }
    }

    public const int MaxBatchSize = 50;

    /// <summary>
    /// Fragt bis zu 50 Difficulties in einer einzigen Anfrage ab (GET /beatmaps?ids[]=...).
    /// IDs, die online nicht (mehr) existieren, fehlen einfach in der Antwort.
    /// </summary>
    public async Task<List<OnlineBeatmap>> GetBeatmapsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        if (_token is null) throw new InvalidOperationException("Not authenticated.");
        if (ids.Count == 0) return new List<OnlineBeatmap>();
        if (ids.Count > MaxBatchSize) throw new ArgumentException($"Maximal {MaxBatchSize} IDs pro Anfrage.", nameof(ids));

        var url = "https://osu.ppy.sh/api/v2/beatmaps?" + string.Join("&", ids.Select(i => $"ids%5B%5D={i}"));

        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

            using var resp = await _http.SendAsync(req, ct);

            if (resp.StatusCode == HttpStatusCode.TooManyRequests && attempt < 6)
            {
                var wait = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10 * attempt);
                if (wait > TimeSpan.FromMinutes(2)) wait = TimeSpan.FromMinutes(2);
                await Task.Delay(wait, ct);
                continue;
            }

            resp.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var result = new List<OnlineBeatmap>();

            if (doc.RootElement.TryGetProperty("beatmaps", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var bm in arr.EnumerateArray())
                {
                    if (bm.ValueKind != JsonValueKind.Object) continue;
                    if (!bm.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id)) continue;

                    var setId = bm.TryGetProperty("beatmapset_id", out var sEl) && sEl.TryGetInt32(out var sid) ? sid : 0;
                    var checksum = bm.TryGetProperty("checksum", out var cEl) && cEl.ValueKind == JsonValueKind.String
                        ? cEl.GetString()
                        : null;

                    DateTimeOffset? lastUpdated = null;
                    if (bm.TryGetProperty("last_updated", out var luEl) && luEl.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(luEl.GetString(), out var parsed))
                        lastUpdated = parsed;

                    result.Add(new OnlineBeatmap(id, setId, checksum, lastUpdated));
                }
            }

            return result;
        }
    }

    /// <returns>null, wenn das Set online nicht (mehr) existiert.</returns>
    public async Task<OnlineBeatmapSet?> GetBeatmapSetAsync(int id, CancellationToken ct)
    {
        if (_token is null) throw new InvalidOperationException("Not authenticated.");

        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://osu.ppy.sh/api/v2/beatmapsets/{id}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

            using var resp = await _http.SendAsync(req, ct);

            if (resp.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (resp.StatusCode == HttpStatusCode.TooManyRequests && attempt < 6)
            {
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
                continue;
            }

            resp.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;

            var checksums = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("beatmaps", out var beatmaps) && beatmaps.ValueKind == JsonValueKind.Array)
            {
                foreach (var bm in beatmaps.EnumerateArray())
                {
                    if (bm.TryGetProperty("checksum", out var c) && c.ValueKind == JsonValueKind.String)
                        checksums.Add(c.GetString()!);
                }
            }

            DateTimeOffset? lastUpdated = null;
            if (root.TryGetProperty("last_updated", out var lu) && lu.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(lu.GetString(), out var parsed))
                lastUpdated = parsed;

            var status = root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String
                ? st.GetString() ?? ""
                : "";

            return new OnlineBeatmapSet(id, status, lastUpdated, checksums);
        }
    }

    public void Dispose() => _http.Dispose();
}
