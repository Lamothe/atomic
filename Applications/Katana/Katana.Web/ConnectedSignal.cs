using System.Diagnostics;
using System.Threading.Channels;

namespace Atomic.Katana.Web;

internal sealed class ConnectedSignal(ILogger<ConnectedSignal> logger, IServiceProvider services, Func<bool, Task>? send = null) : BackgroundService
{
    private readonly Channel<bool> changes = Channel.CreateUnbounded<bool>();
    public void Publish(bool connected) => changes.Writer.TryWrite(connected);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var connected in changes.Reader.ReadAllAsync())
            await (send is null ? SendAsync(connected, logger) : send(connected));
    }
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Dispose the session while the publisher is still accepting events, then
        // drain the queue before the host exits. Disposal is idempotent.
        services.GetRequiredService<Atomic.Katana.Runtime.DeviceSession>().Dispose();
        changes.Writer.TryComplete();
        if (ExecuteTask is not null)
            await ExecuteTask.WaitAsync(cancellationToken);
    }
    private static async Task SendAsync(bool connected, ILogger logger)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo("dbus-send")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    ArgumentList = { "--session", "--type=signal", "/com/atomic/Katana", connected ? "com.atomic.Katana.Connected" : "com.atomic.Katana.Disconnected" }
                }
            };
            process.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var error = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                await process.WaitForExitAsync();
                throw new TimeoutException("Sending the D-Bus signal timed out.");
            }
            if (process.ExitCode != 0)
                logger.LogWarning("Could not emit Katana connection signal: {Error}", await error);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or TimeoutException)
        {
            logger.LogWarning(error, "Could not emit Katana connection signal");
        }
    }
}
