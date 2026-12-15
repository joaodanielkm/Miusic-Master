using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.SignalR;

namespace MiusicMaster.Services;

/// <summary>
/// Limita quantas chamadas cada conexão pode fazer ao hub, para ninguém travar a jam
/// com cliques repetidos ou scripts. Quem insiste demais depois de bloqueado é desconectado.
/// </summary>
public class HubRateLimitFilter(IConfiguration config, ILogger<HubRateLimitFilter> logger) : IHubFilter
{
    /// <summary>Conexões abertas ao mesmo tempo vindas do mesmo IP ("Seguranca:ConexoesPorIp").</summary>
    private readonly int _maxConnectionsPerIp = config.GetValue("Seguranca:ConexoesPorIp", 30);

    /// <summary>Recusas seguidas antes de derrubar a conexão.</summary>
    private const int MaxRejectionsBeforeAbort = 60;

    private static readonly Dictionary<string, string> MethodBucket = new()
    {
        ["CreateRoom"] = "entrar",
        ["JoinRoom"] = "entrar",
        ["AddTrack"] = "adicionar",
        ["SearchYouTube"] = "buscar",
        ["ImportPlaylist"] = "importar",
        ["SyncPosition"] = "sync",
        ["TrackEnded"] = "sync",
    };

    private readonly ConcurrentDictionary<string, int> _connectionsPerIp = new();

    private sealed class ConnectionLimits : IDisposable
    {
        public string Ip = "";
        public int Rejections;
        public readonly Dictionary<string, RateLimiter> Buckets = new()
        {
            // cliques em geral: até 15 seguidos, recarrega 4 por segundo
            ["geral"] = Bucket(15, 4, TimeSpan.FromSeconds(1)),
            // criar/entrar em sala: até 5 seguidos, recarrega 1 a cada 10 s
            ["entrar"] = Bucket(5, 1, TimeSpan.FromSeconds(10)),
            // adicionar música (cada uma consulta o YouTube/Spotify): até 5 seguidas, 1 a cada 5 s
            ["adicionar"] = Bucket(5, 1, TimeSpan.FromSeconds(5)),
            // busca no YouTube (gasta cota do servidor): até 4 seguidas, 1 a cada 5 s
            ["buscar"] = Bucket(4, 1, TimeSpan.FromSeconds(5)),
            // importar playlist: até 2 seguidas, 1 a cada 30 s
            ["importar"] = Bucket(2, 1, TimeSpan.FromSeconds(30)),
            // sincronização do host (a cada 4 s) e fim de faixa
            ["sync"] = Bucket(5, 1, TimeSpan.FromSeconds(1)),
        };

        private static TokenBucketRateLimiter Bucket(int tokens, int refill, TimeSpan period) => new(new()
        {
            TokenLimit = tokens,
            TokensPerPeriod = refill,
            ReplenishmentPeriod = period,
            QueueLimit = 0,
            AutoReplenishment = true
        });

        public void Dispose()
        {
            foreach (var b in Buckets.Values) b.Dispose();
        }
    }

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        var hub = context.Context;
        var ip = hub.GetHttpContext()?.Connection.RemoteIpAddress?.ToString() ?? "desconhecido";
        var count = _connectionsPerIp.AddOrUpdate(ip, 1, (_, n) => n + 1);
        var limits = new ConnectionLimits { Ip = ip };
        hub.Items[typeof(ConnectionLimits)] = limits;

        if (count > _maxConnectionsPerIp)
        {
            logger.LogWarning("IP {Ip} passou de {Max} conexões abertas; recusando", ip, _maxConnectionsPerIp);
            hub.Abort();
            return;
        }

        logger.LogInformation("Conexão {Id} aberta de {Ip}", hub.ConnectionId, ip);
        await next(context);
    }

    public async Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception,
        Func<HubLifetimeContext, Exception?, Task> next)
    {
        try
        {
            await next(context, exception);
        }
        finally
        {
            if (context.Context.Items.TryGetValue(typeof(ConnectionLimits), out var obj) && obj is ConnectionLimits limits)
            {
                _connectionsPerIp.AddOrUpdate(limits.Ip, 0, (_, n) => Math.Max(0, n - 1));
                _connectionsPerIp.TryRemove(new KeyValuePair<string, int>(limits.Ip, 0));
                limits.Dispose();
            }
        }
    }

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocation,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var hub = invocation.Context;
        if (hub.Items.TryGetValue(typeof(ConnectionLimits), out var obj) && obj is ConnectionLimits limits)
        {
            var name = MethodBucket.GetValueOrDefault(invocation.HubMethodName, "geral");
            var ok = Acquire(limits.Buckets[name]);
            // toda chamada também conta no limite geral, menos a sincronização automática do host
            if (ok && name is not ("geral" or "sync")) ok = Acquire(limits.Buckets["geral"]);

            if (!ok)
            {
                var rejections = Interlocked.Increment(ref limits.Rejections);
                if (rejections >= MaxRejectionsBeforeAbort)
                {
                    logger.LogWarning("Conexão {Id} ({Ip}) desconectada por excesso de chamadas",
                        hub.ConnectionId, limits.Ip);
                    hub.Abort();
                }
                throw new HubException(name switch
                {
                    "adicionar" => "Calma! Você está adicionando músicas rápido demais. Espere alguns segundos.",
                    "buscar" => "Calma! Muitas buscas seguidas. Espere alguns segundos.",
                    "importar" => "Calma! Espere um pouco antes de importar outra playlist.",
                    _ => "Calma! Muitas ações seguidas. Espere um pouco."
                });
            }
            Interlocked.Exchange(ref limits.Rejections, 0);
        }
        return await next(invocation);
    }

    private static bool Acquire(RateLimiter limiter)
    {
        using var lease = limiter.AttemptAcquire();
        return lease.IsAcquired;
    }
}
