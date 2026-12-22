using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Features;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Server.Services;

public sealed class DeployOptions
{
    public const string Section = "Deploy";

    /// <summary>
    /// Режим разработки: консоль доступна без входа, агент может назваться через заголовок X-Device-Name.
    /// НИКОГДА не включайте в боевой среде.
    /// </summary>
    public bool DevMode { get; set; }

    /// <summary>Группы с доступом к консоли: "DOMAIN\Group" или SID. Пусто — любой вошедший пользователь домена.</summary>
    public string[] AdminGroups { get; set; } = [];

    /// <summary>Папка для БД и файлов пакетов (относительно папки сервера).</summary>
    public string DataPath { get; set; } = "data";

    public ActiveDirectoryOptions ActiveDirectory { get; set; } = new();

    /// <summary>Агенты начинают скачивать свою новую версию в случайный момент этого окна, чтобы не забить сеть.</summary>
    public int AgentUpdateJitterSeconds { get; set; } = 300;
}

public sealed class ActiveDirectoryOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Корень поиска, например "LDAP://dc01.corp.local/DC=corp,DC=local". Пусто — домен сервера.</summary>
    public string? LdapRoot { get; set; }

    /// <summary>Как часто перечитывать группы/OU онлайн-устройств (секунды).</summary>
    public int RefreshIntervalSeconds { get; set; } = 60;
}

public sealed record SseMessage(string Event, string Data)
{
    public static SseMessage Json<T>(string evt, T payload) => new(evt, JsonSerializer.Serialize(payload, JsonDefaults.Options));
}

public static class Sse
{
    /// <summary>Отдаёт поток Server-Sent Events, пока клиент подключён или канал не закрыт.</summary>
    public static async Task RunAsync(HttpContext ctx, ChannelReader<SseMessage> reader, TimeSpan pingInterval, CancellationToken ct)
    {
        ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-cache, no-store";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        var body = ctx.Response.Body;
        await WriteAsync(body, ": connected\n\n", ct);

        while (!ct.IsCancellationRequested)
        {
            bool hasData;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(pingInterval);
                try
                {
                    hasData = await reader.WaitToReadAsync(timeout.Token);
                    if (!hasData) return; // канал закрыт (например, агент переподключился)
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await WriteAsync(body, ": ping\n\n", ct);
                    continue;
                }
            }

            while (reader.TryRead(out var msg))
            {
                var sb = new StringBuilder();
                sb.Append("event: ").Append(msg.Event).Append('\n');
                foreach (var line in msg.Data.Split('\n'))
                    sb.Append("data: ").Append(line.TrimEnd('\r')).Append('\n');
                sb.Append('\n');
                await WriteAsync(body, sb.ToString(), ct);
            }
        }
    }

    private static async Task WriteAsync(Stream body, string text, CancellationToken ct)
    {
        await body.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
        await body.FlushAsync(ct);
    }
}

/// <summary>Онлайн-агенты: у каждого открыт SSE-поток, через который сервер мгновенно толкает команды.</summary>
public sealed class AgentConnections
{
    private readonly ConcurrentDictionary<int, AgentSession> _sessions = new();

    public AgentSession Connect(int deviceId, string? ip)
    {
        var session = new AgentSession(deviceId, ip);
        _sessions.AddOrUpdate(deviceId, session, (_, old) =>
        {
            old.Close();
            return session;
        });
        return session;
    }

    /// <returns>true, если сессия была актуальной (устройство действительно ушло в офлайн).</returns>
    public bool Disconnect(AgentSession session)
    {
        session.Close();
        return _sessions.TryRemove(KeyValuePair.Create(session.DeviceId, session));
    }

    public bool IsOnline(int deviceId) => _sessions.ContainsKey(deviceId);

    public IReadOnlyCollection<int> OnlineDeviceIds => _sessions.Keys.ToArray();

    public int OnlineCount => _sessions.Count;

    public bool Send(int deviceId, SseMessage message) =>
        _sessions.TryGetValue(deviceId, out var s) && s.Channel.Writer.TryWrite(message);
}

public sealed class AgentSession(int deviceId, string? ip)
{
    public int DeviceId { get; } = deviceId;
    public string? Ip { get; } = ip;
    public DateTime ConnectedUtc { get; } = DateTime.UtcNow;
    public Channel<SseMessage> Channel { get; } = System.Threading.Channels.Channel.CreateUnbounded<SseMessage>();
    public void Close() => Channel.Writer.TryComplete();
}

/// <summary>Шина событий для веб-консоли (тоже SSE).</summary>
public sealed class AdminEvents
{
    private readonly ConcurrentDictionary<Guid, Channel<SseMessage>> _subs = new();

    public (Guid id, ChannelReader<SseMessage> reader) Subscribe()
    {
        var ch = Channel.CreateBounded<SseMessage>(new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest });
        var id = Guid.NewGuid();
        _subs[id] = ch;
        return (id, ch.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subs.TryRemove(id, out var ch)) ch.Writer.TryComplete();
    }

    public void Publish(string type, object payload)
    {
        if (_subs.IsEmpty) return;
        var msg = SseMessage.Json(type, payload);
        foreach (var ch in _subs.Values) ch.Writer.TryWrite(msg);
    }
}

public static class HttpContextExtensions
{
    public static string UserName(this HttpContext ctx) =>
        ctx.User.Identity is { IsAuthenticated: true, Name: { } n } ? n : "anonymous";

    public static string? ClientIp(this HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString();
}
