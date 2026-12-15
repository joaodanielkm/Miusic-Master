using System.Text.Json;
using MiusicMaster.Models;

namespace MiusicMaster.Services;

public record TrackMetadata(string Title, string? Author, string? Thumbnail);

/// <summary>Busca título/thumbnail via oEmbed público do YouTube e do Spotify (sem chave de API).</summary>
public class MetadataService(HttpClient http, ILogger<MetadataService> logger)
{
    public async Task<TrackMetadata> FetchAsync(ParsedLink link, CancellationToken ct = default)
    {
        var oembed = link.Provider == Provider.Spotify
            ? $"https://open.spotify.com/oembed?url={Uri.EscapeDataString(link.NormalizedUrl)}"
            : $"https://www.youtube.com/oembed?url={Uri.EscapeDataString($"https://www.youtube.com/watch?v={link.ExternalId}")}&format=json";

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var res = await http.GetAsync(oembed, cts.Token);
            if (!res.IsSuccessStatusCode)
                return Fallback(link);

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
            var root = doc.RootElement;
            var title = root.TryGetProperty("title", out var t) ? t.GetString() : null;
            var author = root.TryGetProperty("author_name", out var a) ? a.GetString() : null;
            var thumb = root.TryGetProperty("thumbnail_url", out var th) ? th.GetString() : null;
            // só aceita miniatura https e textos de tamanho razoável
            if (thumb is not null && (thumb.Length > 500 || !thumb.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                thumb = null;
            return new TrackMetadata(
                string.IsNullOrWhiteSpace(title) ? Fallback(link).Title : Clip(title!, 200),
                author is null ? null : Clip(author, 120),
                thumb);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao buscar metadados de {Url}", link.NormalizedUrl);
            return Fallback(link);
        }
    }

    private static string Clip(string s, int max) => s.Length > max ? s[..max] : s;

    private static TrackMetadata Fallback(ParsedLink link) => new(link.Provider switch
    {
        Provider.Spotify => $"Spotify: {link.ExternalId}",
        Provider.YouTubeMusic => $"YouTube Music: {link.ExternalId}",
        _ => $"YouTube: {link.ExternalId}"
    }, null, null);
}
