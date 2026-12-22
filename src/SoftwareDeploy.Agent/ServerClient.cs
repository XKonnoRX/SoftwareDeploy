using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Agent;

/// <summary>
/// HTTP-клиент к серверу. Аутентификация — Kerberos/NTLM текущей учётной записи
/// (служба под LocalSystem входит как DOMAIN\COMPUTER$).
/// </summary>
public sealed class ServerClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly ILogger<ServerClient> _log;

    public static string AgentVersion { get; } =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    public ServerClient(IOptions<AgentOptions> options, ILogger<ServerClient> log)
    {
        _log = log;
        var url = options.Value.ServerUrl;
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("Не задан Agent:ServerUrl в appsettings.json агента");

        var handler = new SocketsHttpHandler
        {
            Credentials = CredentialCache.DefaultCredentials,
            PreAuthenticate = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.All,
            // Сервер обычно во внутренней сети: прокси только мешает Kerberos и SSE.
            UseProxy = options.Value.UseSystemProxy,
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri(url.TrimEnd('/') + "/"),
            Timeout = System.Threading.Timeout.InfiniteTimeSpan, // таймауты задаются на каждый запрос
        };
        _http.DefaultRequestHeaders.Add("X-Device-Name", Environment.MachineName);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"SoftwareDeployAgent/{AgentVersion}");
    }

    /// <summary>JSON с Content-Length (без chunked): так дружелюбнее к прокси и Negotiate-повторам.</summary>
    private Task<HttpResponseMessage> PostJsonAsync<T>(string url, T body, CancellationToken ct)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, JsonDefaults.Options));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return _http.PostAsync(url, content, ct);
    }

    private static CancellationTokenSource WithTimeout(CancellationToken ct, int seconds = 60)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return cts;
    }

    public async Task<AgentHelloResponse> HelloAsync(CancellationToken ct)
    {
        using var cts = WithTimeout(ct, 90);
        var hello = new AgentHello(Environment.MachineName, Environment.UserDomainName,
            Environment.OSVersion.VersionString + (Environment.Is64BitOperatingSystem ? " x64" : " x86"), AgentVersion);
        using var resp = await PostJsonAsync("api/agent/hello", hello, cts.Token);
        await EnsureSuccess(resp);
        return (await resp.Content.ReadFromJsonAsync<AgentHelloResponse>(JsonDefaults.Options, cts.Token))!;
    }

    public async Task SendInventoryAsync(IReadOnlyList<InstalledApp> apps, CancellationToken ct)
    {
        using var cts = WithTimeout(ct, 120);
        using var resp = await PostJsonAsync("api/agent/inventory", new InventoryReport(apps), cts.Token);
        await EnsureSuccess(resp);
    }

    public async Task SendStatusAsync(IReadOnlyList<StatusReport> reports, CancellationToken ct)
    {
        using var cts = WithTimeout(ct);
        using var resp = await PostJsonAsync("api/agent/status", reports, cts.Token);
        await EnsureSuccess(resp);
    }

    public async Task SendUpdateStatusAsync(AgentUpdateReport report, CancellationToken ct)
    {
        using var cts = WithTimeout(ct);
        using var resp = await PostJsonAsync("api/agent/update-status", report, cts.Token);
        await EnsureSuccess(resp);
    }

    public Task DownloadAsync(int versionId, string destination, CancellationToken ct) =>
        DownloadFileAsync($"api/agent/files/{versionId}", destination, ct);

    public Task DownloadAgentAsync(int releaseId, string destination, CancellationToken ct) =>
        DownloadFileAsync($"api/agent/agent-files/{releaseId}", destination, ct);

    private async Task DownloadFileAsync(string url, string destination, CancellationToken ct)
    {
        // Докачка: если .part уже есть — запрашиваем остаток через Range.
        var existing = File.Exists(destination) ? new FileInfo(destination).Length : 0;
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromHours(4));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            File.Delete(destination);
            await DownloadFileAsync(url, destination, ct);
            return;
        }
        await EnsureSuccess(resp);
        var append = existing > 0 && resp.StatusCode == HttpStatusCode.PartialContent;

        await using var src = await resp.Content.ReadAsStreamAsync(cts.Token);
        await using var dst = new FileStream(destination, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true);
        var buffer = new byte[1 << 20];
        while (true)
        {
            // Если данные перестали идти на 2 минуты — обрываем, следующая попытка докачает.
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            idle.CancelAfter(TimeSpan.FromMinutes(2));
            var n = await src.ReadAsync(buffer, idle.Token);
            if (n == 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, n), cts.Token);
        }
    }

    /// <summary>Поток SSE с сервера. Завершается при обрыве или если 75 с не было даже ping.</summary>
    public async IAsyncEnumerable<(string Event, string Data)> StreamAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "api/agent/stream");
        req.Headers.Accept.ParseAdd("text/event-stream");
        using var connectCts = WithTimeout(ct, 60);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);
        await EnsureSuccess(resp);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? evt = null;
        var data = new StringBuilder();
        while (true)
        {
            string? line;
            using (var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                watchdog.CancelAfter(TimeSpan.FromSeconds(75));
                line = await reader.ReadLineAsync(watchdog.Token);
            }
            if (line == null) yield break;

            if (line.Length == 0)
            {
                if (evt != null) yield return (evt, data.ToString());
                evt = null;
                data.Clear();
            }
            else if (line.StartsWith(':')) { /* комментарий/ping */ }
            else if (line.StartsWith("event:")) evt = line[6..].Trim();
            else if (line.StartsWith("data:"))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..]);
            }
        }
    }

    private static async Task EnsureSuccess(HttpResponseMessage resp)
    {
        if (resp.IsSuccessStatusCode) return;
        var body = "";
        try { body = await resp.Content.ReadAsStringAsync(); } catch { }
        if (body.Length > 300) body = body[..300];
        throw new HttpRequestException($"Сервер вернул {(int)resp.StatusCode} {resp.ReasonPhrase}. {body}", null, resp.StatusCode);
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// Отправка статусов на сервер. Если сервер недоступен, статусы копятся
/// (по последнему на пакет) и отправляются при восстановлении связи.
/// </summary>
public sealed class StatusReporter(ServerClient client, ILogger<StatusReporter> log)
{
    private readonly ConcurrentDictionary<int, StatusReport> _pending = new();
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Report(StatusReport report)
    {
        _pending[report.PackageId] = report;
        _signal.Writer.TryWrite(true);
    }

    public void Kick() => _signal.Writer.TryWrite(true);

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                wait.CancelAfter(TimeSpan.FromSeconds(30));
                try { await _signal.Reader.ReadAsync(wait.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            if (_pending.IsEmpty) continue;

            var batch = _pending.ToArray();
            try
            {
                await client.SendStatusAsync(batch.Select(x => x.Value).ToList(), ct);
                foreach (var (k, v) in batch) _pending.TryRemove(KeyValuePair.Create(k, v));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogDebug(ex, "Статусы не отправлены, повторю позже");
            }
        }
    }
}
