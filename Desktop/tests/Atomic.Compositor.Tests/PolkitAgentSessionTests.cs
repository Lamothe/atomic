using System.Diagnostics;
using System.Globalization;

namespace Atomic.Desktop.Compositor.Tests;

public sealed class PolkitAgentSessionTests
{
    [Fact]
    public void MissingAgent_DoesNotPreventLogin()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.Null(PolkitAgentSession.Start("/run/user/1000/wayland-atomic", missing));
    }

    [Fact]
    public void AgentUsesTheSessionSocketAndStopsOnLogout()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("atomic-polkit-test-");
        try
        {
            var executable = Path.Combine(directory.FullName, "agent");
            var launched = Path.Combine(directory.FullName, "launched");
            var socket = Path.Combine(directory.FullName, "wayland-atomic");
            File.WriteAllText(executable, """
                #!/bin/sh
                printf '%s\n' "$$" "$WAYLAND_DISPLAY" "$QT_QPA_PLATFORM" "${WAYLAND_SOCKET-unset}" > "${0%/*}/ready"
                mv "${0%/*}/ready" "${0%/*}/launched"
                exec /usr/bin/sleep 30
                """);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            using var session = PolkitAgentSession.Start(socket, executable);
            Assert.NotNull(session);
            Assert.True(SpinWait.SpinUntil(() => File.Exists(launched), TimeSpan.FromSeconds(5)));
            var lines = File.ReadAllLines(launched);
            Assert.Equal(new[] { socket, "wayland", "unset" }, lines[1..]);
            using var agent = Process.GetProcessById(int.Parse(lines[0], CultureInfo.InvariantCulture));
            Assert.False(agent.HasExited);

            session.Dispose();

            Assert.True(agent.WaitForExit(5000));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
