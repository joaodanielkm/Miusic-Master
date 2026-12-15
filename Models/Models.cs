namespace MiusicMaster.Models;

public enum Provider
{
    YouTube,
    YouTubeMusic,
    Spotify
}

/// <summary>Permissões que um participante pode ter dentro da sala.</summary>
public class Permissions
{
    public bool AddTracks { get; set; } = true;
    public bool RemoveTracks { get; set; }
    public bool ControlPlayback { get; set; }
    public bool Skip { get; set; }
    /// <summary>Importar playlist inteira. Começa liberado; o host pode bloquear.</summary>
    public bool ImportPlaylists { get; set; } = true;

    public static readonly string[] Names = [nameof(AddTracks), nameof(RemoveTracks), nameof(ControlPlayback), nameof(Skip), nameof(ImportPlaylists)];

    public static Permissions All() => new()
    {
        AddTracks = true,
        RemoveTracks = true,
        ControlPlayback = true,
        Skip = true,
        ImportPlaylists = true
    };

    public Permissions Clone() => (Permissions)MemberwiseClone();

    public bool Has(string name) => name switch
    {
        nameof(AddTracks) => AddTracks,
        nameof(RemoveTracks) => RemoveTracks,
        nameof(ControlPlayback) => ControlPlayback,
        nameof(Skip) => Skip,
        nameof(ImportPlaylists) => ImportPlaylists,
        _ => false
    };

    public bool TrySet(string name, bool value)
    {
        switch (name)
        {
            case nameof(AddTracks): AddTracks = value; return true;
            case nameof(RemoveTracks): RemoveTracks = value; return true;
            case nameof(ControlPlayback): ControlPlayback = value; return true;
            case nameof(Skip): Skip = value; return true;
            case nameof(ImportPlaylists): ImportPlaylists = value; return true;
            default: return false;
        }
    }
}

public class Participant
{
    public DateTimeOffset LastMessageAt { get; set; }
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string ConnectionId { get; set; }
    public required string Name { get; set; }
    public bool IsHost { get; set; }
    public Permissions Permissions { get; set; } = new();
    public DateTimeOffset JoinedAt { get; init; } = DateTimeOffset.UtcNow;
}

public class Track
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required Provider Provider { get; init; }
    /// <summary>ID do vídeo (YouTube) ou "tipo/id" do Spotify, ex.: "track/4uLU6hMCjMI75M1A2tKUQC".</summary>
    public required string ExternalId { get; init; }
    public required string Url { get; init; }
    public string Title { get; set; } = "";
    public string? Author { get; set; }
    public string? Thumbnail { get; set; }
    public required string AddedById { get; init; }
    public required string AddedByName { get; init; }
    public DateTimeOffset AddedAt { get; init; } = DateTimeOffset.UtcNow;
}

public class Room
{
    public Queue<ChatMessage> Messages { get; } = new();
    public long LastMessageId { get; set; }
    public required string Code { get; init; }
    public string HostId { get; set; } = "";
    public List<Participant> Participants { get; } = [];
    public List<Track> Queue { get; } = [];
    public List<Track> History { get; } = [];
    public Track? Current { get; set; }
    public bool IsPlaying { get; set; }
    public double Position { get; set; }
    public DateTimeOffset PositionUpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Permissions DefaultPermissions { get; set; } = new();
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
    public object Sync { get; } = new();

    public double CurrentPosition()
    {
        if (!IsPlaying) return Position;
        return Position + (DateTimeOffset.UtcNow - PositionUpdatedAt).TotalSeconds;
    }

    public void SetPosition(double seconds, bool playing)
    {
        Position = Math.Max(0, seconds);
        IsPlaying = playing;
        PositionUpdatedAt = DateTimeOffset.UtcNow;
    }

    public RoomState Snapshot() => new(
        Code,
        HostId,
        Participants.Select(p => new ParticipantDto(p.Id, p.Name, p.IsHost, p.Permissions.Clone(), p.JoinedAt)).ToList(),
        Queue.ToList(),
        History.TakeLast(10).ToList(),
        Current,
        IsPlaying,
        CurrentPosition(),
        DefaultPermissions.Clone());
}

public record ParticipantDto(string Id, string Name, bool IsHost, Permissions Permissions, DateTimeOffset JoinedAt);

public record RoomState(
    string Code,
    string HostId,
    IReadOnlyList<ParticipantDto> Participants,
    IReadOnlyList<Track> Queue,
    IReadOnlyList<Track> History,
    Track? Current,
    bool IsPlaying,
    double Position,
    Permissions DefaultPermissions);

public record ChatMessage(long Id, string AuthorId, string Author, string Text, string? Gif, DateTimeOffset SentAt,
    bool IsNotice = false);
public record JoinResult(string ParticipantId, RoomState State, ChatMessage[] Messages);

/// <summary>Resultado da importação de playlist: quantas entraram, quantas a playlist tinha e por que parou.</summary>
public record ImportResult(int Added, int Total, string? StoppedBecause);
