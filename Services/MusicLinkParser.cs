using System.Text.RegularExpressions;
using MiusicMaster.Models;

namespace MiusicMaster.Services;

public record ParsedLink(Provider Provider, string ExternalId, string NormalizedUrl);

/// <summary>Interpreta links do YouTube, YouTube Music e Spotify.</summary>
public static partial class MusicLinkParser
{
    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex YouTubeIdRegex();

    [GeneratedRegex(@"^spotify:(track|album|playlist|episode|show):([A-Za-z0-9]{22})$", RegexOptions.IgnoreCase)]
    private static partial Regex SpotifyUriRegex();

    [GeneratedRegex(@"^/(?:intl-[a-z]{2}(?:-[a-z]{2})?/)?(track|album|playlist|episode|show)/([A-Za-z0-9]{22})", RegexOptions.IgnoreCase)]
    private static partial Regex SpotifyPathRegex();

    [GeneratedRegex(@"^/(?:shorts|embed|live|v)/([A-Za-z0-9_-]{11})")]
    private static partial Regex YouTubePathRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{10,64}$")]
    private static partial Regex PlaylistIdRegex();

    /// <summary>Lê o parâmetro list= de um link do YouTube / YouTube Music.</summary>
    public static bool TryParsePlaylist(string? input, out string playlistId, out bool isMusic)
    {
        playlistId = "";
        isMusic = false;
        if (string.IsNullOrWhiteSpace(input)) return false;
        input = input.Trim();
        if (!input.Contains("://")) input = "https://" + input;
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)) return false;

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        isMusic = host == "music.youtube.com";
        if (!(isMusic || host is "youtube.com" or "m.youtube.com" or "youtu.be")) return false;

        var list = System.Web.HttpUtility.ParseQueryString(uri.Query)["list"];
        if (string.IsNullOrEmpty(list) || !PlaylistIdRegex().IsMatch(list)) return false;
        playlistId = list;
        return true;
    }

    public static bool TryParse(string? input, out ParsedLink? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(input)) return false;
        input = input.Trim();

        var spotifyUri = SpotifyUriRegex().Match(input);
        if (spotifyUri.Success)
        {
            var type = spotifyUri.Groups[1].Value.ToLowerInvariant();
            var id = spotifyUri.Groups[2].Value;
            result = new ParsedLink(Provider.Spotify, $"{type}/{id}", $"https://open.spotify.com/{type}/{id}");
            return true;
        }

        if (!input.Contains("://")) input = "https://" + input;
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)) return false;

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];

        // Spotify
        if (host == "open.spotify.com" || host == "play.spotify.com")
        {
            var m = SpotifyPathRegex().Match(uri.AbsolutePath);
            if (!m.Success) return false;
            var type = m.Groups[1].Value.ToLowerInvariant();
            var id = m.Groups[2].Value;
            result = new ParsedLink(Provider.Spotify, $"{type}/{id}", $"https://open.spotify.com/{type}/{id}");
            return true;
        }

        // youtu.be/ID
        if (host == "youtu.be")
        {
            var id = uri.AbsolutePath.Trim('/').Split('/')[0];
            if (!YouTubeIdRegex().IsMatch(id)) return false;
            result = new ParsedLink(Provider.YouTube, id, $"https://www.youtube.com/watch?v={id}");
            return true;
        }

        var isMusic = host == "music.youtube.com";
        var isYouTube = isMusic || host == "youtube.com" || host == "m.youtube.com" || host == "youtube-nocookie.com";
        if (!isYouTube) return false;

        string? videoId = null;
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var v = query["v"];
        if (!string.IsNullOrEmpty(v) && YouTubeIdRegex().IsMatch(v)) videoId = v;
        else
        {
            var pm = YouTubePathRegex().Match(uri.AbsolutePath);
            if (pm.Success) videoId = pm.Groups[1].Value;
        }

        if (videoId is null) return false;

        var provider = isMusic ? Provider.YouTubeMusic : Provider.YouTube;
        var normalized = isMusic
            ? $"https://music.youtube.com/watch?v={videoId}"
            : $"https://www.youtube.com/watch?v={videoId}";
        result = new ParsedLink(provider, videoId, normalized);
        return true;
    }
}
