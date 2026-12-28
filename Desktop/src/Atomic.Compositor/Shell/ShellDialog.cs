using System.Diagnostics;

namespace Atomic.Desktop.Compositor;

internal static class ShellDialog
{
    internal const string AppId = "org.atomic.ShellDialog";
    internal static string[] Command(string[] arguments) =>
        [ExecutablePath(), "--shell-dialog", .. arguments];

    /// <summary>
    /// The helper binary to spawn. The running session's own directory is
    /// preferred, but an RPM update removes the previous release's
    /// directory under a still-running session, leaving AppContext's
    /// directory pointing at nothing — every spawn then failed silently
    /// (this is what ate the power-action confirmations). Fall back to the
    /// installed suite's "current" symlink, then a developer build, so a
    /// superseded session can still show the dialogs that remain external
    /// (section rename, uninstall). The dialog protocol is plain arguments
    /// plus an exit code, so a newer helper serves an older host fine.
    /// </summary>
    internal static string ExecutablePath()
    {
        var own = Path.Combine(AppContext.BaseDirectory, "Atomic.Compositor");
        if (File.Exists(own))
        {
            return own;
        }

        string? home = Environment.GetEnvironmentVariable("HOME");
        foreach (var candidate in new[]
        {
            "/usr/lib/atomic-suite/current/session/Atomic.Compositor",
            "/usr/local/lib/atomic-suite/current/session/Atomic.Compositor",
            home is null ? null : Path.Combine(home, "Projects/atomic/Desktop/build/atomic/Atomic.Compositor"),
        })
        {
            if (candidate is not null && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return own;
    }

    internal static async Task<(int ExitCode, string Text)> Run(string display, string[] arguments,
        Dashboard? dashboard, bool readText = false)
    {
        var modal = dashboard?.IsOpen == true ? dashboard : null;
        if (modal is not null && !modal.TryBeginDialog())
        {
            return (2, "");
        }

        try
        {
            var start = AppLaunch.CreateStartInfo(Command(arguments), display);
            start.Environment["GDK_BACKEND"] = "wayland";
            start.RedirectStandardOutput = readText;
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the shell dialog.");
            modal?.SetDialogProcess(process.Id);

            var text = readText ? await process.StandardOutput.ReadToEndAsync() : "";
            await process.WaitForExitAsync();
            return (process.ExitCode, text);
        }
        finally
        {
            modal?.SetDialogProcess(0);
        }
    }
}
