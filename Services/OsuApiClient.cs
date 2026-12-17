using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace OsuBeatmapUpdater.Services;

/// <summary>A beatmap set as returned by GET /beatmapsets/{id}.</summary>
public sealed record OnlineBeatmapSet(int Id, DateTimeOffset? LastUpdated, IReadOnlySet<int> BeatmapIds);

/// <summary>A single difficulty as returned by GET /beatmaps, including the parent set's last update.</summary>
public sealed record OnlineBeatmap(int Id, int SetId, string? Checksum, DateTimeOffset? LastUpdated, DateTimeOffset? SetLastUpdated);

/// <summary>Minimal osu! API v2 client using client credentials and public data.</summary>
public sealed class OsuApiClient : IDisposable
{
    public const int MaxBatchSize = 50;
    private const int MaxAttempts = 5;

    // Cache the token so each library check does not request a new one.
    // The token endpoint has a strict rate limit.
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

    /// <summary>
    /// Requests up to 50 difficulties in one call (GET /beatmaps?ids[]=...).
    /// IDs that no longer exist online are omitted from the response.
    /// </summary>
    public async Task<List<OnlineBeatmap>> GetBeatmapsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return new List<OnlineBeatmap>();
        if (ids.Count > MaxBatchSize) throw new ArgumentException($"At most {MaxBatchSize} IDs per request.", nameof(ids));

        var url = "https://osu.ppy.sh/api/v2/beatmaps?" + string.Join("&", ids.Select(i => $"ids%5B%5D={i}"));
        var result = new List<OnlineBeatmap>();

        using var doc = await GetJsonAsync(url, ct);
        if (doc is null) return result;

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

                // The parent set is included in this endpoint's response; it is used to spot
                // sets that changed online without any of the local difficulties changing.
                DateTimeOffset? setLastUpdated = bm.TryGetProperty("beatmapset", out var setEl) && setEl.ValueKind == JsonValueKind.Object
                    ? ReadDate(setEl, "last_updated")
                    : null;

                result.Add(new OnlineBeatmap(id, setId, checksum, ReadDate(bm, "last_updated"), setLastUpdated));
            }
        }

        return result;
    }

    /// <returns>null if the set does not exist online.</returns>
    public async Task<OnlineBeatmapSet?> GetBeatmapSetAsync(int id, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"https://osu.ppy.sh/api/v2/beatmapsets/{id}", ct);
        if (doc is null) return null;

        var root = doc.RootElement;
        var ids = new HashSet<int>();
        if (root.TryGetProperty("beatmaps", out var beatmaps) && beatmaps.ValueKind == JsonValueKind.Array)
        {
            foreach (var bm in beatmaps.EnumerateArray())
            {
                if (bm.ValueKind == JsonValueKind.Object && bm.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var beatmapId))
                    ids.Add(beatmapId);
            }
        }

        return new OnlineBeatmapSet(id, ReadDate(root, "last_updated"), ids);
    }

    /// <summary>
    /// Sends an authenticated GET request. Retries on rate limits, server errors and timeouts.
    /// Returns null on HTTP 404.
    /// </summary>
    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        if (_token is null) throw new InvalidOperationException("Not authenticated.");

        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, ct);
            }
            catch (Exception ex) when (attempt < MaxAttempts && !ct.IsCancellationRequested
                                       && ex is HttpRequestException or TaskCanceledException)
            {
                // Network error or HttpClient timeout.
                await Task.Delay(RetryDelay(attempt, null), ct);
                continue;
            }

            using (resp)
            {
                var status = resp.StatusCode;

                if ((status == HttpStatusCode.TooManyRequests || (int)status >= 500) && attempt < MaxAttempts)
                {
                    await Task.Delay(RetryDelay(attempt, resp.Headers.RetryAfter?.Delta), ct);
                    continue;
                }

                if (status == HttpStatusCode.NotFound)
                    return null;

                if (status == HttpStatusCode.Unauthorized)
                {
                    InvalidateCachedToken();
                    throw new InvalidOperationException(
                        "The osu! API no longer accepts the access token (HTTP 401). Please run the check again.");
                }

                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"The osu! API returned HTTP {(int)status}.", null, status);

                return JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            }
        }
    }

    private static TimeSpan RetryDelay(int attempt, TimeSpan? retryAfter)
    {
        var wait = retryAfter ?? TimeSpan.FromSeconds(5 * attempt);
        return wait > TimeSpan.FromMinutes(2) ? TimeSpan.FromMinutes(2) : wait;
    }

    private static void InvalidateCachedToken()
    {
        lock (TokenLock)
        {
            _cachedToken = null;
            _cachedKey = null;
        }
    }

    private static DateTimeOffset? ReadDate(JsonElement element, string property) =>
        element.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;

    public void Dispose() => _http.Dispose();
}
