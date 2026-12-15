using System.Text.Json;
using System.Xml;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;

namespace MiusicMaster.Services;

public record YouTubeSearchResult(string VideoId, string Title, string Channel, string? Thumbnail, int? DurationSeconds);

public record YouTubePlaylistItem(string VideoId, string Title, string? Channel, string? Thumbnail);

/// <summary>
/// Busca por nome e leitura de playlists pela YouTube Data API v3.
/// A chave fica só no servidor ("YouTube:ApiKey"). A cota grátis é de 10.000 unidades por dia:
/// cada busca gasta ~101 (search + videos), cada página de playlist (50 itens) gasta 1.
/// </summary>
public class YouTubeDataService(HttpClient http, IMemoryCache cache, IConfiguration config, ILogger<YouTubeDataService> logger)
{
    private readonly string? _apiKey = config["YouTube:ApiKey"] is { Length: > 0 } k ? k : null;
    private readonly string _baseUrl = (config["YouTube:BaseUrl"] ?? "https://www.googleapis.com/youtube/v3").TrimEnd('/');
    private readonly int _searchesPerDay = config.GetValue("YouTube:BuscasPorDia", 90);
    private readonly object _quotaLock = new();
    private DateOnly _quotaDay;
    private int _searchesToday;

    public bool Enabled => _apiKey is not null;

    // A cota do Google zera à meia-noite do horário do Pacífico.
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    public async Task<IReadOnlyList<YouTubeSearchResult>> SearchAsync(string query, CancellationToken ct)
    {
        EnsureEnabled();
        query = string.Join(' ', (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (query.Length < 2) throw new HubException("Digite pelo menos 2 letras para buscar.");
        if (query.Length > 100) query = query[..100];

        var cacheKey = "yt-search:" + query.ToLowerInvariant();
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<YouTubeSearchResult>? cached) && cached is not null)
            return cached;

        TakeSearchQuota();

        var search = await GetJsonAsync("search", new()
        {
            ["part"] = "snippet",
            ["type"] = "video",
            ["videoEmbeddable"] = "true",
            ["videoCategoryId"] = "10", // Música
            ["maxResults"] = "8",
            ["regionCode"] = "BR",
            ["q"] = query,
        }, ct);

        var results = new List<YouTubeSearchResult>();
        foreach (var item in Items(search))
        {
            if (!item.TryGetProperty("id", out var id) || !id.TryGetProperty("videoId", out var vid)) continue;
            var sn = item.GetProperty("snippet");
            results.Add(new YouTubeSearchResult(
                vid.GetString()!,
                Decode(Str(sn, "title")),
                Decode(Str(sn, "channelTitle")),
                Thumb(sn),
                null));
        }

        // Duração de cada resultado (1 unidade para todos juntos).
        if (results.Count > 0)
        {
            var videos = await GetJsonAsync("videos", new()
            {
                ["part"] = "contentDetails",
                ["id"] = string.Join(',', results.Select(r => r.VideoId)),
            }, ct);
            var durations = new Dictionary<string, int>();
            foreach (var v in Items(videos))
            {
                try
                {
                    var iso = v.GetProperty("contentDetails").GetProperty("duration").GetString();
                    if (iso is not null) durations[Str(v, "id")] = (int)XmlConvert.ToTimeSpan(iso).TotalSeconds;
                }
                catch (FormatException) { /* transmissões ao vivo etc. */ }
            }
            results = results.Select(r => r with { DurationSeconds = durations.TryGetValue(r.VideoId, out var d) ? d : null }).ToList();
        }

        cache.Set(cacheKey, (IReadOnlyList<YouTubeSearchResult>)results, TimeSpan.FromHours(12));
        return results;
    }

    /// <summary>Lê até <paramref name="max"/> vídeos públicos da playlist, na ordem.</summary>
    public async Task<IReadOnlyList<YouTubePlaylistItem>> GetPlaylistAsync(string playlistId, int max, CancellationToken ct)
    {
        EnsureEnabled();
        var cacheKey = $"yt-playlist:{playlistId}:{max}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<YouTubePlaylistItem>? cached) && cached is not null)
            return cached;

        var items = new List<YouTubePlaylistItem>();
        string? pageToken = null;
        for (var page = 0; page < 4 && items.Count < max; page++)
        {
            var args = new Dictionary<string, string>
            {
                ["part"] = "snippet,contentDetails,status",
                ["maxResults"] = "50",
                ["playlistId"] = playlistId,
            };
            if (pageToken is not null) args["pageToken"] = pageToken;
            var json = await GetJsonAsync("playlistItems", args, ct);

            foreach (var item in Items(json))
            {
                var privacy = item.TryGetProperty("status", out var st) ? Str(st, "privacyStatus") : "public";
                if (privacy is not ("public" or "unlisted")) continue; // vídeo privado ou apagado
                var sn = item.GetProperty("snippet");
                var videoId = item.TryGetProperty("contentDetails", out var cd) ? Str(cd, "videoId") : "";
                if (videoId.Length != 11) continue;
                var channel = Str(sn, "videoOwnerChannelTitle");
                items.Add(new YouTubePlaylistItem(videoId, Decode(Str(sn, "title")),
                    channel.Length > 0 ? Decode(channel) : null, Thumb(sn)));
                if (items.Count >= max) break;
            }

            pageToken = json.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
            if (pageToken is null) break;
        }

        cache.Set(cacheKey, (IReadOnlyList<YouTubePlaylistItem>)items, TimeSpan.FromMinutes(10));
        return items;
    }

    // ---------- internos ----------

    private void EnsureEnabled()
    {
        if (!Enabled) throw new HubException("A busca do YouTube não está configurada neste servidor. Cole um link.");
    }

    private void TakeSearchQuota()
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTime.UtcNow, Pacific));
        lock (_quotaLock)
        {
            if (today != _quotaDay) { _quotaDay = today; _searchesToday = 0; }
            if (_searchesToday >= _searchesPerDay)
                throw new HubException("As buscas de hoje acabaram (limite grátis do YouTube). Cole o link da música.");
            _searchesToday++;
        }
    }

    private async Task<JsonElement> GetJsonAsync(string resource, Dictionary<string, string> args, CancellationToken ct)
    {
        args["key"] = _apiKey!;
        var url = $"{_baseUrl}/{resource}?" + string.Join('&', args.Select(a => $"{a.Key}={Uri.EscapeDataString(a.Value)}"));

        HttpResponseMessage res;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            res = await http.GetAsync(url, cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "YouTube Data API ({Resource}) não respondeu", resource);
            throw new HubException("O YouTube não respondeu. Tente de novo em instantes.");
        }

        using (res)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode)
                return JsonDocument.Parse(body).RootElement.Clone();

            var reason = "";
            try
            {
                using var err = JsonDocument.Parse(body);
                reason = err.RootElement.GetProperty("error").GetProperty("errors")[0].GetProperty("reason").GetString() ?? "";
            }
            catch { /* corpo inesperado */ }

            // Nunca registra a URL: ela contém a chave.
            logger.LogWarning("YouTube Data API ({Resource}) respondeu {Status} {Reason}", resource, (int)res.StatusCode, reason);
            throw reason switch
            {
                "quotaExceeded" or "dailyLimitExceeded" or "rateLimitExceeded" =>
                    new HubException("As buscas de hoje acabaram (limite grátis do YouTube). Cole o link da música."),
                "playlistNotFound" =>
                    new HubException("Playlist não encontrada. Ela precisa ser pública ou não listada."),
                "playlistItemsNotAccessible" =>
                    new HubException("Essa playlist é privada. Mude para pública ou não listada para importar."),
                _ => new HubException("O YouTube recusou o pedido. Tente de novo mais tarde.")
            };
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement root) =>
        root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray()
            : [];

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string? Thumb(JsonElement snippet)
    {
        if (!snippet.TryGetProperty("thumbnails", out var th)) return null;
        foreach (var size in new[] { "medium", "default", "high" })
            if (th.TryGetProperty(size, out var t) && Str(t, "url") is { Length: > 0 } url && url.StartsWith("https://"))
                return url;
        return null;
    }

    // A busca devolve títulos com entidades HTML (&amp;, &#39;).
    private static string Decode(string s)
    {
        s = System.Net.WebUtility.HtmlDecode(s);
        return s.Length > 200 ? s[..200] : s;
    }
}
