using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using MiusicMaster.Hubs;
using MiusicMaster.Services;

var builder = WebApplication.CreateBuilder(args);

// ---------- Limites do servidor ----------
// Somente a rota de criação de figurinhas aceita arquivos acima do limite padrão.
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxConcurrentConnections = 1000;
    k.Limits.MaxConcurrentUpgradedConnections = 1000;
    k.Limits.MaxRequestBodySize = 64 * 1024;
    k.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
});

// Limite de requisições HTTP por IP (páginas, arquivos e a API de salas).
// O SignalR abre uma conexão só e é limitado por chamada, no HubRateLimitFilter.
// Os valores ficam em "Seguranca" no appsettings.json (no Docker, veja o docker-compose.yml).
var seguranca = builder.Configuration.GetSection("Seguranca");
var reqPorMinuto = seguranca.GetValue("RequisicoesPorMinutoPorIp", 600);
var salasPorMinuto = seguranca.GetValue("ConsultasDeSalaPorMinutoPorIp", 60);

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (ctx, ct) =>
    {
        if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
            ctx.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retry.TotalSeconds)).ToString();
        await ctx.HttpContext.Response.WriteAsJsonAsync(
            new { error = "Muitas requisições. Espere um pouco e tente de novo." }, ct);
    };

    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        RateLimitPartition.GetSlidingWindowLimiter(ClientIp(ctx), _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = reqPorMinuto,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
            QueueLimit = 0
        }));

    // Consulta de código de sala: limite menor para ninguém ficar chutando códigos.
    o.AddPolicy("rooms", ctx =>
        RateLimitPartition.GetFixedWindowLimiter(ClientIp(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = salasPorMinuto,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
});

builder.Services
    .AddSignalR(o =>
    {
        // As mensagens do cliente são pequenas (links, nomes, comandos).
        o.MaximumReceiveMessageSize = 8 * 1024;
        o.MaximumParallelInvocationsPerClient = 1;
        o.AddFilter<HubRateLimitFilter>();
    })
    .AddJsonProtocol(o =>
    {
        o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
    });

builder.Services.AddSingleton<RoomManager>();
builder.Services.AddSingleton<HubRateLimitFilter>();
builder.Services.AddSingleton<StickerStore>();
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient<YouTubeDataService>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(10);
    c.MaxResponseContentBufferSize = 1024 * 1024;
});
builder.Services.AddHttpClient<MetadataService>(c =>
{
    c.DefaultRequestHeaders.UserAgent.ParseAdd("MiusicMaster/1.0");
    c.Timeout = TimeSpan.FromSeconds(10);
    c.MaxResponseContentBufferSize = 256 * 1024;
});

var app = builder.Build();

// Cabeçalhos básicos: impedem que o navegador "adivinhe" tipos e que outro site embuta a jam.
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h.XContentTypeOptions = "nosniff";
    h.XFrameOptions = "DENY";
    h["Referrer-Policy"] = "strict-origin-when-cross-origin";
    await next();
});

app.UseRateLimiter();

// Navegador sempre confere com o servidor se há versão nova (responde 304 rápido se não mudou).
// Sem isso, depois de uma atualização, cada um continua com o app.js antigo do cache.
var staticFiles = new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache"
};

app.UseDefaultFiles();
app.UseStaticFiles(staticFiles);

app.MapHub<JamHub>("/hub");
app.MapStickers();
app.MapGet("/api/chat/config", () => new { giphyKey = builder.Configuration["Giphy:PublicKey"] });

// Endereço preferido da jam (ex.: http://nome-do-pc:8080). O YouTube bloqueia músicas
// de gravadora (erro 150) quando a página é aberta por um IP numérico; com o nome, toca.
app.MapGet("/api/config", (IConfiguration config, YouTubeDataService youtube) =>
    Results.Ok(new { urlPreferida = config["UrlPreferida"] ?? "", buscaYouTube = youtube.Enabled }));

// Usado pela tela inicial para validar o código antes de entrar.
app.MapGet("/api/rooms/{code}", (string code, RoomManager rooms) =>
{
    if (code.Length > 12) return Results.BadRequest(new { exists = false });
    var room = rooms.Get(code);
    return room is null
        ? Results.NotFound(new { exists = false })
        : Results.Ok(new { exists = true, code = room.Code, participants = room.Participants.Count });
}).RequireRateLimiting("rooms");

app.MapFallbackToFile("index.html", staticFiles);

app.Run();

static string ClientIp(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "desconhecido";
