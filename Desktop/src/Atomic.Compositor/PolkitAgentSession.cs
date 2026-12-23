using System.ComponentModel;
using System.Diagnostics;

namespace Atomic.Desktop.Compositor;

/// <summary>Runs the password prompt agent in the compositor's logind session.</summary>
internal sealed class PolkitAgentSession(Process process) : IDisposable
{
    private const string AgentPath = "/usr/libexec/lxqt-policykit-agent";
    private Process? _agent = process;

    internal static PolkitAgentSession? Start(string socketPath, string executable = AgentPath)
    {
        if (!File.Exists(executable))
        {
            Console.Error.WriteLine("atomic: install lxqt-policykit to enable administrator password prompts");
            return null;
        }

        // The packaged autostart entry is LXQt-only. Start it here rather than
        // as a systemd user service so Polkit can identify the login session.
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        start.Environment["WAYLAND_DISPLAY"] = socketPath;
        start.Environment.Remove("WAYLAND_SOCKET");
        start.Environment["QT_QPA_PLATFORM"] = "wayland";
        try
        {
            return Process.Start(start) is { } agent ? new PolkitAgentSession(agent) : null;
        }
        catch (Win32Exception exception)
        {
            Console.Error.WriteLine($"atomic: could not start the Polkit agent: {exception.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        using var agent = Interlocked.Exchange(ref _agent, null);
        if (agent is null)
        {
            return;
        }
        try
        {
            if (!agent.HasExited)
            {
                agent.Kill();
                agent.WaitForExit(750);
            }
        }
        catch (InvalidOperationException) when (agent.HasExited)
        {
        }
        catch (Win32Exception exception)
        {
            Console.Error.WriteLine($"atomic: could not stop the Polkit agent: {exception.Message}");
        }
    }
}
