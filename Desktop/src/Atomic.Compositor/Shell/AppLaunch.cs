using System.Diagnostics;

namespace Atomic.Desktop.Compositor;

/// <summary>
/// The exec/env launcher helper: argv straight to exec (no shell), with
/// the spawn environment every launched app inherits, including its Wayland socket.
/// </summary>
internal static class AppLaunch
{
    /// <summary>The spawn environment for a launched app.</summary>
    internal static ProcessStartInfo CreateStartInfo(IReadOnlyList<string> argv, string? socket = null, XWaylandSession? xWayland = null)
    {
        if (argv.Count == 0)
        {
            throw new ArgumentException("argv must not be empty", nameof(argv));
        }

        var startInfo = new ProcessStartInfo { FileName = argv[0], UseShellExecute = false };
        if (socket is not null)
        {
            startInfo.Environment["WAYLAND_DISPLAY"] = socket;
            startInfo.Environment["ATOMIC_SERVER_DECORATIONS"] = "1";
        }

        // Toolkits should prefer the native Wayland backend even when an X11
        // display is available for compatibility.
        startInfo.Environment["XDG_SESSION_TYPE"] = "wayland";
        xWayland?.ApplyTo(startInfo);
        for (var i = 1; i < argv.Count; i++)
        {
            startInfo.ArgumentList.Add(argv[i]);
        }

        // A theme override can replace an app's own libadwaita stylesheet.
        startInfo.Environment.Remove("GTK_THEME");
        startInfo.Environment.Remove("ADW_DEBUG_COLOR_SCHEME");
        return startInfo;
    }

    /// <summary>
    /// Spawns the argv and reports the new process's pid, or null when
    /// nothing started. <paramref name="failed"/> (title, body) is invoked
    /// when the process cannot start or exits nonzero almost immediately,
    /// so callers can surface the failure instead of silently doing nothing.
    /// </summary>
    internal static int? Spawn(IReadOnlyList<string> argv, string? socket = null, XWaylandSession? xWayland = null, Action? exited = null,
        Action<string, string>? failed = null)
    {
        try
        {
            var startInfo = CreateStartInfo(argv, socket, xWayland);
            var startedAt = DateTimeOffset.UtcNow;
            var process = Process.Start(startInfo);
            Console.WriteLine($"spawn: {startInfo.FileName} {string.Join(' ', startInfo.ArgumentList)} pid {process?.Id.ToString() ?? "none"}");
            var pid = process?.Id;
            if (process is not null && (exited is not null || failed is not null))
            {
                _ = NotifyOnExit(process, startedAt, argv[0], exited, failed);
            }
            else
            {
                process?.Dispose();
            }
            return pid;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"spawn: {string.Join(' ', argv)} failed: {exception.Message}");
            failed?.Invoke("could not be launched", exception.Message);
            return null;
        }
    }

    private static async Task NotifyOnExit(Process process, DateTimeOffset startedAt, string argv0,
        Action? exited, Action<string, string>? failed)
    {
        var exitCode = 0;
        try
        {
            using (process)
            {
                await process.WaitForExitAsync();
                exitCode = process.ExitCode;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            exitCode = -1;
        }
        exited?.Invoke();
        if (failed is not null && exitCode != 0 && DateTimeOffset.UtcNow - startedAt < TimeSpan.FromSeconds(15))
        {
            failed("closed unexpectedly",
                $"{argv0} exited with code {exitCode} soon after launching. Run it from a terminal for details.");
        }
    }
}
