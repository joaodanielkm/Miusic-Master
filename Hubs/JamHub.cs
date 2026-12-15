using Microsoft.AspNetCore.SignalR;
using MiusicMaster.Models;
using MiusicMaster.Services;

namespace MiusicMaster.Hubs;

public class JamHub(RoomManager rooms, MetadataService metadata, YouTubeDataService youtube, ILogger<JamHub> logger) : Hub
{
    // ---------- Entrar / sair ----------

    public async Task<JoinResult> CreateRoom(string name)
    {
        await HandleLeave();
        var (room, me) = rooms.CreateRoom(Context.ConnectionId, name);
        await Groups.AddToGroupAsync(Context.ConnectionId, room.Code);
        logger.LogInformation("Sala {Code} criada por {Name}", room.Code, me.Name);
        lock (room.Sync) return new JoinResult(me.Id, room.Snapshot(), room.Messages.ToArray());
    }

    public async Task<JoinResult> JoinRoom(string code, string name)
    {
        if (code is null || code.Length > 12) throw new HubException("Sala não encontrada. Confira o código.");
        await HandleLeave();
        var (room, me) = rooms.JoinRoom(Context.ConnectionId, code, name);
        await Groups.AddToGroupAsync(Context.ConnectionId, room.Code);
        await Clients.OthersInGroup(room.Code).SendAsync("Notice", $"{me.Name} entrou na sala.");
        await Broadcast(room);
        lock (room.Sync) return new JoinResult(me.Id, room.Snapshot(), room.Messages.ToArray());
    }

    public async Task LeaveRoom()
    {
        await HandleLeave();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await HandleLeave();
        await base.OnDisconnectedAsync(exception);
    }

    private async Task HandleLeave()
    {
        var (room, left, hostChanged) = rooms.LeaveCurrent(Context.ConnectionId);
        if (room is null || left is null) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, room.Code);
        if (room.Participants.Count == 0) return;
        await Clients.Group(room.Code).SendAsync("Notice", $"{left.Name} saiu da sala.");
        if (hostChanged)
        {
            var newHost = room.Participants.FirstOrDefault(p => p.IsHost);
            if (newHost is not null)
                await Clients.Group(room.Code).SendAsync("Notice", $"{newHost.Name} agora é o host.");
        }
        await Broadcast(room);
    }

    public async Task SendMessage(string text, string? gif)
    {
        var (code, message) = rooms.SendMessage(Context.ConnectionId, text, gif);
        await Clients.Group(code).SendAsync("ChatMessage", code, message);
    }

    // ---------- Fila ----------

    public async Task AddTrack(string url)
    {
        if (url is null || url.Length > 500 || !MusicLinkParser.TryParse(url, out var link) || link is null)
            throw new HubException("Link não reconhecido. Use um link do YouTube, YouTube Music ou Spotify.");

        var meta = await metadata.FetchAsync(link, Context.ConnectionAborted);
        var room = rooms.AddTrack(Context.ConnectionId, link, meta);
        await Broadcast(room);
    }

    /// <summary>Busca músicas no YouTube pelo nome.</summary>
    public async Task<IReadOnlyList<YouTubeSearchResult>> SearchYouTube(string query)
    {
        rooms.EnsureCanAdd(Context.ConnectionId);
        return await youtube.SearchAsync(query ?? "", Context.ConnectionAborted);
    }

    /// <summary>Coloca na fila as músicas de uma playlist do YouTube / YouTube Music.</summary>
    public async Task<ImportResult> ImportPlaylist(string url)
    {
        if (url is null || url.Length > 500 || !MusicLinkParser.TryParsePlaylist(url, out var playlistId, out var isMusic))
            throw new HubException("Link de playlist não reconhecido.");
        if (playlistId.StartsWith("RD"))
            throw new HubException("Mixes automáticos do YouTube não podem ser importados. Use uma playlist criada por alguém.");
        if (playlistId is "LL" or "WL" or "LM")
            throw new HubException("Essa playlist é privada da sua conta. Crie uma playlist pública ou não listada.");

        rooms.EnsureCanImport(Context.ConnectionId);
        var items = await youtube.GetPlaylistAsync(playlistId, RoomManager.MaxQueue, Context.ConnectionAborted);
        if (items.Count == 0) throw new HubException("A playlist está vazia ou só tem vídeos privados.");

        var provider = isMusic ? Provider.YouTubeMusic : Provider.YouTube;
        var tracks = items.Select(i => (
            new ParsedLink(provider, i.VideoId, isMusic
                ? $"https://music.youtube.com/watch?v={i.VideoId}"
                : $"https://www.youtube.com/watch?v={i.VideoId}"),
            new TrackMetadata(i.Title, i.Channel, i.Thumbnail)));

        var (room, added, stopped) = rooms.AddTracks(Context.ConnectionId, tracks);
        if (added > 0) await Broadcast(room);
        logger.LogInformation("Playlist {Playlist} importada na sala {Code}: {Added} de {Total}", playlistId, room.Code, added, items.Count);
        return new ImportResult(added, items.Count, stopped);
    }

    public async Task RemoveTrack(string trackId)
    {
        await Broadcast(rooms.RemoveTrack(Context.ConnectionId, trackId));
    }

    public async Task MoveTrack(string trackId, int newIndex)
    {
        await Broadcast(rooms.MoveTrack(Context.ConnectionId, trackId, newIndex));
    }

    // ---------- Reprodução ----------

    public async Task Play() => await Broadcast(rooms.Play(Context.ConnectionId));

    public async Task Pause() => await Broadcast(rooms.Pause(Context.ConnectionId));

    public async Task Seek(double seconds) => await Broadcast(rooms.Seek(Context.ConnectionId, seconds));

    public async Task Skip() => await Broadcast(rooms.Skip(Context.ConnectionId));

    public async Task PlayTrack(string trackId) => await Broadcast(rooms.PlayTrack(Context.ConnectionId, trackId));

    public async Task TrackEnded(string trackId)
    {
        var room = rooms.TrackEnded(Context.ConnectionId, trackId);
        if (room is not null) await Broadcast(room);
    }

    /// <summary>Chamado periodicamente pelo host para manter todos alinhados.</summary>
    public async Task SyncPosition(double seconds, bool playing)
    {
        var (room, isHost) = rooms.SyncPosition(Context.ConnectionId, seconds, playing);
        if (isHost)
            await Clients.OthersInGroup(room.Code).SendAsync("PositionSync", seconds, playing);
    }

    // ---------- Host ----------

    public async Task SetPermission(string participantId, string permission, bool value)
    {
        var room = rooms.SetPermission(Context.ConnectionId, participantId, permission, value);
        await Broadcast(room);
    }

    public async Task SetDefaultPermission(string permission, bool value)
    {
        var room = rooms.SetDefaultPermission(Context.ConnectionId, permission, value);
        await Broadcast(room);
    }

    public async Task Kick(string participantId)
    {
        var (room, kicked) = rooms.Kick(Context.ConnectionId, participantId);
        await Clients.Client(kicked.ConnectionId).SendAsync("Kicked");
        await Groups.RemoveFromGroupAsync(kicked.ConnectionId, room.Code);
        await Clients.Group(room.Code).SendAsync("Notice", $"{kicked.Name} foi removido da sala.");
        await Broadcast(room);
    }

    public async Task TransferHost(string participantId)
    {
        var room = rooms.TransferHost(Context.ConnectionId, participantId);
        var newHost = room.Participants.FirstOrDefault(p => p.IsHost);
        await Clients.Group(room.Code).SendAsync("Notice", $"{newHost?.Name} agora é o host.");
        await Broadcast(room);
    }

    public async Task Rename(string name)
    {
        var (room, notice) = rooms.Rename(Context.ConnectionId, name);
        if (notice is null) return;
        await Clients.Group(room.Code).SendAsync("ChatMessage", room.Code, notice);
        await Broadcast(room);
    }

    private Task Broadcast(Room room)
    {
        RoomState snapshot;
        lock (room.Sync) { snapshot = room.Snapshot(); }
        return Clients.Group(room.Code).SendAsync("StateUpdated", snapshot);
    }
}
