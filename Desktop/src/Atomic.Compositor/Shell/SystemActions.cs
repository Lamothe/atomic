using System.Diagnostics;

namespace Atomic.Desktop.Compositor;

/// <summary>What the shell's three session actions do. Tests fake it.</summary>
internal interface ISystemActions
{
    /// <summary>Ends the session the graceful way (the Super+Esc quit path).</summary>
    void LogOut();

    bool ReloadsDesktop => false;
    string SessionExitLabel => ReloadsDesktop ? "Reload Desktop" : "Log Out";
    PowerGlyph SessionExitGlyph => ReloadsDesktop ? PowerGlyph.Restart : PowerGlyph.LogOut;

    /// <summary>Reboots the machine.</summary>
    void Restart();

    /// <summary>Powers the machine off.</summary>
    void ShutDown();
}

/// <summary>
/// Runs session actions only after confirmation. The shell wires in its
/// in-compositor confirmation dialog (<see cref="SetPresenter"/>), so the
/// dialog appears on the next frame with no helper process to start — and
/// none to lose when an RPM update removes the running session's install
/// directory. The external shell-dialog process remains only as a fallback
/// for an instance used without a shell presenter (see ConnectFallback).
/// </summary>
internal sealed class SystemActions : ISystemActions
{
    private readonly Action _logOut;
    private readonly string? _display;
    private readonly Func<string, string, string, Task<bool>>? _explicitConfirm;
    private readonly Action<string>? _powerCommand;
    private readonly Dashboard? _dashboard;
    private Func<string, string, string, Task<bool>>? _presenter;
    private int _confirmationOpen;

    internal SystemActions(
        Action logOut, string? display = null,
        Func<string, string, string, Task<bool>>? confirm = null, Action<string>? powerCommand = null,
        Dashboard? dashboard = null, bool supervised = false)
    {
        _logOut = logOut;
        _display = display;
        _explicitConfirm = confirm;
        _powerCommand = powerCommand;
        _dashboard = dashboard;
        ReloadsDesktop = supervised;
    }

    /// <summary>
    /// Connects the shell's in-compositor confirmation dialog. An explicit
    /// confirm delegate passed to the constructor (the tests' fake) still
    /// wins; the shell calls this for every production instance it owns.
    /// </summary>
    internal void SetPresenter(Func<string, string, string, Task<bool>> presenter)
    {
        if (_explicitConfirm is null)
        {
            _presenter = presenter;
        }
    }

    public bool ReloadsDesktop { get; }

    public void LogOut() => _ = ReloadsDesktop
        ? Request("Reload Desktop?", "ATOMIC Desktop will restart. Save your work first: open windows may close.", "_Reload Desktop", _logOut)
        : Request("Log Out?", "Your ATOMIC session will end.", "_Log Out", _logOut);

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
            if (await (_explicitConfirm ?? _presenter ?? ConfirmExternal)(heading, body, label))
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

    /// <summary>
    /// The pre-compositor-dialog path: spawn the GTK helper process. Kept
    /// only for an instance that never got a shell presenter and was given
    /// a display; production sessions always have the presenter.
    /// </summary>
    private async Task<bool> ConfirmExternal(string heading, string body, string label)
    {
        if (_display is null)
        {
            return false;
        }

        InputDiagnostics.Record($"Shell requested a confirmation dialog for {label.TrimStart('_')}.");
        var result = await ShellDialog.Run(_display, [heading, body, label], _dashboard);
        return result.ExitCode == 0;
    }

    private void RunPowerCommand(string verb)
    {
        if (_powerCommand is not null)
        {
            _powerCommand(verb);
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
