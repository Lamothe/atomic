using System.Diagnostics;

namespace Atomic.Desktop.Compositor;

/// <summary>What the shell's three session actions do. Tests fake it.</summary>
internal interface ISystemActions
{
    /// <summary>Ends the session the graceful way (the Super+Esc quit path).</summary>
    void LogOut();

    /// <summary>Reboots the machine.</summary>
    void Restart();

    /// <summary>Powers the machine off.</summary>
    void ShutDown();
}

/// <summary>Runs session actions only after the shell confirmation is accepted.</summary>
internal sealed class SystemActions(
    Action logOut, string? display = null,
    Func<string, string, string, Task<bool>>? confirm = null, Action<string>? powerCommand = null) : ISystemActions
{
    private static int _confirmationOpen;

    public void LogOut() => _ = Request("Log Out?", "Your ATOMIC session will end.", "_Log Out", logOut);

    public void Restart() => _ = Request("Restart?", "The computer will restart.", "_Restart", () => RunPowerCommand("reboot"));

    public void ShutDown() => _ = Request("Shut Down?", "The computer will turn off.", "_Shut Down", () => RunPowerCommand("poweroff"));

    private async Task Request(string heading, string body, string label, Action action)
    {
        if (Interlocked.CompareExchange(ref _confirmationOpen, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (await (confirm ?? Confirm)(heading, body, label))
            {
                action();
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"system: {heading} {error.GetBaseException().Message}");
        }
        finally
        {
            Volatile.Write(ref _confirmationOpen, 0);
        }
    }

    private async Task<bool> Confirm(string heading, string body, string label)
    {
        if (display is null)
        {
            return false;
        }

        InputDiagnostics.Record($"Shell requested a confirmation dialog for {label.TrimStart('_')}.");
        var helper = Path.Combine(AppContext.BaseDirectory, "atomic-dialog.py");
        var start = AppLaunch.CreateStartInfo(["/usr/bin/python3", "-I", helper, heading, body, label], display);
        using var process = Process.Start(start);
        if (process is null)
        {
            return false;
        }

        await process.WaitForExitAsync();
        return process.ExitCode == 0;
    }

    private void RunPowerCommand(string verb)
    {
        if (powerCommand is not null)
        {
            powerCommand(verb);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var start = new ProcessStartInfo { FileName = "systemctl", UseShellExecute = false };
                start.ArgumentList.Add(verb);
                using var process = Process.Start(start);
                Console.WriteLine($"system: systemctl {verb} pid {process?.Id.ToString() ?? "none"}");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"system: systemctl {verb} failed: {error.Message}");
            }
        });
    }
}
