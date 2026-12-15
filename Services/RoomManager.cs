using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.SignalR;
using MiusicMaster.Models;

namespace MiusicMaster.Services;

/// <summary>Estado em memória de todas as salas. Toda regra de permissão vive aqui.</summary>
public class RoomManager(StickerStore stickers)
{
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    // Limites para ninguém lotar o servidor ou a fila dos outros.
    public const int MaxRooms = 100;
    public const int MaxParticipantsPerRoom = 50;
    public const int MaxQueue = 200;
    public const int MaxQueuedPerPerson = 15;
    private const int MaxHistory = 50;
    private const double MaxPositionSeconds = 24 * 3600;
    private readonly ConcurrentDictionary<string, Room> _rooms = new();
    private readonly ConcurrentDictionary<string, (string Code, string ParticipantId)> _connections = new();

    public Room? Get(string code) =>
        _rooms.TryGetValue(Normalize(code), out var room) ? room : null;

    public static string Normalize(string code) => (code ?? "").Trim().ToUpperInvariant();

    public (Room Room, Participant Me) CreateRoom(string connectionId, string name)
    {
        name = CleanName(name);

        if (_rooms.Count >= MaxRooms)
            throw new HubException("O servidor já tem salas demais abertas. Entre em uma sala existente.");

        Room room;
        do
        {
            room = new Room { Code = GenerateCode() };
        } while (!_rooms.TryAdd(room.Code, room));

        var host = new Participant
        {
            ConnectionId = connectionId,
            Name = name,
            IsHost = true,
            Permissions = Permissions.All()
        };

        lock (room.Sync)
        {
            room.HostId = host.Id;
            room.Participants.Add(host);
        }
        _connections[connectionId] = (room.Code, host.Id);
        return (room, host);
    }

    public (Room Room, Participant Me) JoinRoom(string connectionId, string code, string name)
    {
        name = CleanName(name);
        var room = Get(code) ?? throw new HubException("Sala não encontrada. Confira o código.");

        var me = new Participant
        {
            ConnectionId = connectionId,
            Name = name,
            Permissions = room.DefaultPermissions.Clone()
        };

        lock (room.Sync)
        {
            if (room.Participants.Count >= MaxParticipantsPerRoom)
                throw new HubException("A sala está cheia.");
            room.Participants.Add(me);
        }
        _connections[connectionId] = (room.Code, me.Id);
        return (room, me);
    }

    /// <summary>Retorna a sala mesmo quando vazia para remover a conexão do grupo SignalR.</summary>
    public (Room? Room, Participant? Left, bool HostChanged) LeaveCurrent(string connectionId)
    {
        if (!_connections.TryRemove(connectionId, out var entry)) return (null, null, false);
        if (!_rooms.TryGetValue(entry.Code, out var room)) return (null, null, false);

        Participant? left;
        var hostChanged = false;
        lock (room.Sync)
        {
            left = room.Participants.FirstOrDefault(p => p.Id == entry.ParticipantId);
            if (left is null) return (room, null, false);
            room.Participants.Remove(left);

            if (room.Participants.Count == 0)
            {
                _rooms.TryRemove(room.Code, out _);
                return (room, left, false);
            }

            if (left.IsHost)
            {
                var next = room.Participants.OrderBy(p => p.JoinedAt).First();
                PromoteHost(room, next);
                hostChanged = true;
            }
        }
        return (room, left, hostChanged);
    }

    public (string Code, ChatMessage Message) SendMessage(string connectionId, string? text, string? gif)
    {
        var (room, me) = Require(connectionId);
        text = text?.Trim() ?? "";
        if (text.Length > 500 || (text.Length == 0 && gif is null))
            throw new HubException("Escreva até 500 caracteres ou escolha um GIF.");

        if (gif is not null && !ValidGif(gif) && !stickers.ContainsUrl(gif))
            throw new HubException("Escolha um GIF da galeria.");

        lock (room.Sync)
        {
            if (!room.Participants.Contains(me)) throw new HubException("Você saiu da sala.");
            var now = DateTimeOffset.UtcNow;
            if (now - me.LastMessageAt < TimeSpan.FromMilliseconds(600))
                throw new HubException("Aguarde um instante para enviar outra mensagem.");
            me.LastMessageAt = now;
            var message = new ChatMessage(++room.LastMessageId, me.Id, me.Name, text, gif, now);
            RememberMessage(room, message);
            return (room.Code, message);
        }
    }

    private static bool ValidGif(string gif) =>
        gif is "/gifs/bis.gif" or "/gifs/amei.gif" or "/gifs/hit.gif" or "/gifs/dj.gif"
            or "/gifs/kkk.gif" or "/gifs/danca.gif"
        || (gif.Length <= 1024 && System.Text.RegularExpressions.Regex.IsMatch(gif,
            @"\Ahttps://media[0-4]?\.giphy\.com/media/(?:[a-zA-Z0-9_=-]+(?:\.[a-zA-Z0-9_=-]+)*/)*[a-zA-Z0-9_-]+\.gif(?:\?[a-zA-Z0-9_=&%.-]+)?\z"));

    // ---------- Fila ----------

    public Room AddTrack(string connectionId, ParsedLink link, TrackMetadata meta)
    {
        var (room, me) = Require(connectionId);
        Demand(me, nameof(Permissions.AddTracks), "adicionar músicas");

        var track = NewTrack(link, meta, me);

        lock (room.Sync)
        {
            if (room.Queue.Count >= MaxQueue)
                throw new HubException("A fila está cheia. Espere algumas músicas tocarem.");
            if (!me.IsHost && room.Queue.Count(t => t.AddedById == me.Id) >= MaxQueuedPerPerson)
                throw new HubException($"Você já tem {MaxQueuedPerPerson} músicas na fila. Espere algumas tocarem.");

            if (room.Current is null)
            {
                room.Current = track;
                room.SetPosition(0, true);
            }
            else
            {
                room.Queue.Add(track);
            }
        }
        return room;
    }

    /// <summary>Confere se a pessoa está numa sala e pode adicionar músicas (usado antes de gastar cota do YouTube).</summary>
    public void EnsureCanAdd(string connectionId)
    {
        var (_, me) = Require(connectionId);
        Demand(me, nameof(Permissions.AddTracks), "adicionar músicas");
    }

    /// <summary>Confere se a pessoa pode importar playlist (o host pode bloquear).</summary>
    public void EnsureCanImport(string connectionId)
    {
        var (_, me) = Require(connectionId);
        Demand(me, nameof(Permissions.AddTracks), "adicionar músicas");
        Demand(me, nameof(Permissions.ImportPlaylists), "importar playlists");
    }

    /// <summary>
    /// Adiciona várias músicas de uma vez (importação de playlist), até onde os limites deixam.
    /// Retorna quantas entraram e, se parou antes, o motivo.
    /// </summary>
    public (Room Room, int Added, string? StoppedBecause) AddTracks(string connectionId,
        IEnumerable<(ParsedLink Link, TrackMetadata Meta)> tracks)
    {
        var (room, me) = Require(connectionId);
        Demand(me, nameof(Permissions.AddTracks), "adicionar músicas");
        Demand(me, nameof(Permissions.ImportPlaylists), "importar playlists");

        var added = 0;
        string? stopped = null;
        lock (room.Sync)
        {
            foreach (var (link, meta) in tracks)
            {
                if (room.Current is not null && room.Queue.Count >= MaxQueue)
                {
                    stopped = "a fila está cheia";
                    break;
                }
                if (!me.IsHost && room.Queue.Count(t => t.AddedById == me.Id) >= MaxQueuedPerPerson)
                {
                    stopped = $"cada pessoa pode ter até {MaxQueuedPerPerson} músicas na fila";
                    break;
                }

                var track = NewTrack(link, meta, me);
                if (room.Current is null)
                {
                    room.Current = track;
                    room.SetPosition(0, true);
                }
                else room.Queue.Add(track);
                added++;
            }
        }
        return (room, added, stopped);
    }

    private static Track NewTrack(ParsedLink link, TrackMetadata meta, Participant me) => new()
    {
        Provider = link.Provider,
        ExternalId = link.ExternalId,
        Url = link.NormalizedUrl,
        Title = meta.Title,
        Author = meta.Author,
        Thumbnail = meta.Thumbnail,
        AddedById = me.Id,
        AddedByName = me.Name
    };

    public Room RemoveTrack(string connectionId, string trackId)
    {
        var (room, me) = Require(connectionId);
        lock (room.Sync)
        {
            var track = room.Queue.FirstOrDefault(t => t.Id == trackId)
                        ?? throw new HubException("Música não está mais na fila.");
            if (track.AddedById != me.Id)
                Demand(me, nameof(Permissions.RemoveTracks), "remover músicas de outras pessoas");
            room.Queue.Remove(track);
        }
        return room;
    }

    public Room MoveTrack(string connectionId, string trackId, int newIndex)
    {
        var (room, me) = Require(connectionId);
        Demand(me, nameof(Permissions.RemoveTracks), "reordenar a fila");
        lock (room.Sync)
        {
            var idx = room.Queue.FindIndex(t => t.Id == trackId);
            if (idx < 0) throw new HubException("Música não está mais na fila.");
            var track = room.Queue[idx];
            room.Queue.RemoveAt(idx);
            newIndex = Math.Clamp(newIndex, 0, room.Queue.Count);
            room.Queue.Insert(newIndex, track);
        }
        return room;
    }

    // ---------- Reprodução ----------

    public Room Play(string connectionId)
    {
        var (room, me) = Require(connectionId);
        Demand(me, nameof(Permissions.ControlPlayback), "controlar a reprodução");
        lock (room.Sync)
        {
            if (room.Current is null) throw new HubException("Nada para tocar.");
            room.SetPosition(room.CurrentPosition(), true);
        }
        return room;
    }

    public Room Pause(string connectionId)
    {
        var (room, me) = Require(connectionId);
        Demand(me, nameof(Permissions.ControlPlayback), "controlar a reprodução");
        lock (room.Sync)
        {
            room.SetPosition(room.CurrentPosition(), false);
        }
        return room;
    }

    public Room Seek(string connectionId, double seconds)
    {
        var (room, me) = Require(connectionId);
        Demand(me, nameof(Permissions.ControlPlayback), "controlar a reprodução");
        if (!ValidPosition(seconds)) throw new HubException("Posição inválida.");
        lock (room.Sync)
        {
            room.SetPosition(seconds, room.IsPlaying);
        }
        return room;
    }

    public Room Skip(string connectionId)
    {
        var (room, me) = Require(connectionId);
        Demand(me, nameof(Permissions.Skip), "pular músicas");
        lock (room.Sync) { Advance(room); }
        return room;
    }

    public Room PlayTrack(string connectionId, string trackId)
    {
        var (room, me) = Require(connectionId);
        Demand(me, nameof(Permissions.Skip), "pular para uma música");
        lock (room.Sync)
        {
            var idx = room.Queue.FindIndex(t => t.Id == trackId);
            if (idx < 0) throw new HubException("Música não está mais na fila.");
            AddToHistory(room, room.Current);
            room.Current = room.Queue[idx];
            room.Queue.RemoveAt(idx);
            room.SetPosition(0, true);
        }
        return room;
    }

    /// <summary>Só o host informa o fim da faixa: o player dele é a fonte da verdade.</summary>
    public Room? TrackEnded(string connectionId, string trackId)
    {
        var (room, me) = Require(connectionId);
        if (!me.IsHost) return null;
        lock (room.Sync)
        {
            if (room.Current?.Id != trackId) return null;
            Advance(room);
        }
        return room;
    }

    public (Room Room, bool IsHost) SyncPosition(string connectionId, double seconds, bool playing)
    {
        var (room, me) = Require(connectionId);
        if (!me.IsHost || !ValidPosition(seconds)) return (room, false);
        lock (room.Sync)
        {
            room.SetPosition(seconds, playing);
        }
        return (room, true);
    }

    // ---------- Host / permissões ----------

    public Room SetPermission(string connectionId, string participantId, string permission, bool value)
    {
        var (room, me) = RequireHost(connectionId);
        lock (room.Sync)
        {
            var target = room.Participants.FirstOrDefault(p => p.Id == participantId)
                         ?? throw new HubException("Participante não encontrado.");
            if (target.IsHost) throw new HubException("O host sempre tem todas as permissões.");
            if (!target.Permissions.TrySet(permission, value))
                throw new HubException("Permissão desconhecida.");
        }
        return room;
    }

    public Room SetDefaultPermission(string connectionId, string permission, bool value)
    {
        var (room, _) = RequireHost(connectionId);
        lock (room.Sync)
        {
            if (!room.DefaultPermissions.TrySet(permission, value))
                throw new HubException("Permissão desconhecida.");
        }
        return room;
    }

    public (Room Room, Participant Kicked) Kick(string connectionId, string participantId)
    {
        var (room, me) = RequireHost(connectionId);
        Participant target;
        lock (room.Sync)
        {
            target = room.Participants.FirstOrDefault(p => p.Id == participantId)
                     ?? throw new HubException("Participante não encontrado.");
            if (target.Id == me.Id) throw new HubException("Você não pode remover a si mesmo.");
            room.Participants.Remove(target);
        }
        _connections.TryRemove(target.ConnectionId, out _);
        return (room, target);
    }

    public Room TransferHost(string connectionId, string participantId)
    {
        var (room, _) = RequireHost(connectionId);
        lock (room.Sync)
        {
            var target = room.Participants.FirstOrDefault(p => p.Id == participantId)
                         ?? throw new HubException("Participante não encontrado.");
            PromoteHost(room, target);
        }
        return room;
    }

    private static void RememberMessage(Room room, ChatMessage message)
    {
        room.Messages.Enqueue(message);
        if (room.Messages.Count > 50) room.Messages.Dequeue();
    }

    public (Room Room, ChatMessage? Notice) Rename(string connectionId, string name)
    {
        var (room, me) = Require(connectionId);
        if (string.IsNullOrWhiteSpace(name)) throw new HubException("Digite um apelido.");
        var newName = CleanName(name);
        lock (room.Sync)
        {
            if (!room.Participants.Contains(me)) throw new HubException("Você saiu da sala.");
            if (newName == me.Name) return (room, null);
            var notice = new ChatMessage(++room.LastMessageId, me.Id, me.Name,
                $"{me.Name} mudou de nome para {newName}.", null, DateTimeOffset.UtcNow, IsNotice: true);
            me.Name = newName;
            RememberMessage(room, notice);
            return (room, notice);
        }
    }

    // ---------- Internos ----------

    private static void PromoteHost(Room room, Participant next)
    {
        foreach (var p in room.Participants)
        {
            if (p.IsHost)
            {
                p.IsHost = false;
                p.Permissions = room.DefaultPermissions.Clone();
            }
        }
        next.IsHost = true;
        next.Permissions = Permissions.All();
        room.HostId = next.Id;
    }

    private static bool ValidPosition(double seconds) =>
        double.IsFinite(seconds) && seconds >= 0 && seconds <= MaxPositionSeconds;

    private static void AddToHistory(Room room, Track? track)
    {
        if (track is null) return;
        room.History.Add(track);
        if (room.History.Count > MaxHistory) room.History.RemoveRange(0, room.History.Count - MaxHistory);
    }

    private static void Advance(Room room)
    {
        AddToHistory(room, room.Current);
        if (room.Queue.Count > 0)
        {
            room.Current = room.Queue[0];
            room.Queue.RemoveAt(0);
            room.SetPosition(0, true);
        }
        else
        {
            room.Current = null;
            room.SetPosition(0, false);
        }
    }

    private (Room Room, Participant Me) Require(string connectionId)
    {
        if (!_connections.TryGetValue(connectionId, out var entry))
            throw new HubException("Você não está em uma sala.");
        if (!_rooms.TryGetValue(entry.Code, out var room))
            throw new HubException("A sala foi encerrada.");
        Participant? me;
        lock (room.Sync)
        {
            me = room.Participants.FirstOrDefault(p => p.Id == entry.ParticipantId);
        }
        if (me is null) throw new HubException("Você não está mais nesta sala.");
        return (room, me);
    }

    private (Room Room, Participant Me) RequireHost(string connectionId)
    {
        var pair = Require(connectionId);
        if (!pair.Me.IsHost) throw new HubException("Somente o host pode fazer isso.");
        return pair;
    }

    private static void Demand(Participant p, string permission, string action)
    {
        if (p.IsHost) return;
        if (!p.Permissions.Has(permission))
            throw new HubException($"Você não tem permissão para {action}. Peça ao host.");
    }

    private static string CleanName(string? name)
    {
        // sem caracteres de controle nem invisíveis (quebras de linha, zero-width etc.)
        name = new string((name ?? "")
            .Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)
            .Select(c => char.IsControl(c) ? ' ' : c)
            .ToArray());
        name = string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (name.Length == 0) name = "Anônimo";
        return name.Length > 24 ? name[..24] : name;
    }

    private static string GenerateCode()
    {
        Span<char> chars = stackalloc char[6];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
        return new string(chars);
    }
}
