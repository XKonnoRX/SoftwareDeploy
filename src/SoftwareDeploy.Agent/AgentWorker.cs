using System.Text.Json;
using Microsoft.Extensions.Options;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Agent;

public sealed class AgentWorker(
    ServerClient client,
    DeploymentEngine engine,
    InventoryMonitor inventory,
    StatusReporter reporter,
    AgentUpdater updater,
    IOptions<AgentOptions> options,
    ILogger<AgentWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield(); // не задерживаем запуск хоста
        var o = options.Value;
        Directory.CreateDirectory(o.CacheDirectory);
        Directory.CreateDirectory(o.LogDirectory);
        Directory.CreateDirectory(o.WorkDirectory);
        log.LogInformation("Агент {Version} запущен, сервер {Url}", ServerClient.AgentVersion, o.ServerUrl);

        var background = Task.WhenAll(
            Task.Run(() => engine.RunAsync(ct), ct),
            Task.Run(() => inventory.RunAsync(ct), ct),
            Task.Run(() => reporter.RunAsync(ct), ct),
            Task.Run(() => updater.RunAsync(ct), ct),
            Task.Run(() => PeriodicEvaluationAsync(ct), ct));

        var delay = 5;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                log.LogInformation("Подключение к серверу…");
                var hello = await client.HelloAsync(ct);
                log.LogInformation("Подключено к серверу как {Name} (#{Id})", hello.Name, hello.DeviceId);
                await updater.OnConnectedAsync(ct);
                engine.ResetReported();
                inventory.ForceSend();
                reporter.Kick();
                delay = 5;

                await foreach (var (evt, data) in client.StreamAsync(ct))
                {
                    switch (evt)
                    {
                        case SseEvents.DesiredState:
                            if (JsonSerializer.Deserialize<DesiredState>(data, JsonDefaults.Options) is { } state)
                                engine.SetState(state);
                            break;
                        case SseEvents.Reevaluate:
                            var cmd = JsonSerializer.Deserialize<ReevaluateCommand>(data, JsonDefaults.Options);
                            log.LogInformation("Команда сервера: переоценка (сброс ошибок: {Reset})", cmd?.ResetFailures);
                            engine.ResetReported();
                            engine.Trigger(cmd?.ResetFailures ?? false);
                            if (cmd?.ResetFailures == true) updater.RetryNow();
                            break;
                        case SseEvents.AgentUpdate:
                            updater.SetOffer(JsonSerializer.Deserialize<AgentUpdateMessage>(data, JsonDefaults.Options)?.Offer);
                            break;
                        case SseEvents.InventoryRequest:
                            inventory.ForceSend();
                            break;
                    }
                }
                log.LogWarning("Сервер закрыл поток событий");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var msg = ex.Message;
                for (var inner = ex.InnerException; inner != null; inner = inner.InnerException) msg += " → " + inner.Message;
                log.LogWarning("Нет связи с сервером: {Message}", msg);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delay + Random.Shared.Next(0, delay + 1)), ct);
            }
            catch (OperationCanceledException) { break; }
            delay = Math.Min(delay * 2, 120);
        }

        try { await background; } catch (OperationCanceledException) { }
        log.LogInformation("Агент остановлен");
    }

    private async Task PeriodicEvaluationAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(5, options.Value.EvaluationIntervalMinutes)));
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) engine.Trigger();
        }
        catch (OperationCanceledException) { }
    }
}
