namespace Atomic.SmartHome.Services.Implementation;

public class SmartHomeHostedService(
    IDirigeraHub hub,
    ILogger<SmartHomeHostedService> logger) : IHostedService
{
    private CancellationTokenSource? _cts;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = ListenLoopAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        return Task.CompletedTask;
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!hub.IsPaired)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            try
            {
                await foreach (var evt in hub.ListenAsync(ct))
                {
                    if (evt.Type == "deviceStateChanged" && evt.Data != null)
                    {
                        logger.LogDebug(
                            "Device {Id} state changed: {Attributes}",
                            evt.Data.Id,
                            evt.Data.Attributes != null
                                ? string.Join(", ", evt.Data.Attributes.Select(kv => $"{kv.Key}={kv.Value}"))
                                : "(no attributes)");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Dirigera listener disconnected, reconnecting in 5s...");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }
}
