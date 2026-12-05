using System.Net.Sockets;
using System.Text;

namespace Atomic.Desktop.Compositor;

/// <summary>Writes handover diagnostics to the system journal, including from the greeter's VT.</summary>
internal static class InputHandoverLog
{
    internal static void Write(string role, string message)
    {
        var line = $"{DateTimeOffset.Now:O} {role} pid={Environment.ProcessId}: {message}";
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            socket.SendTimeout = 200;
            socket.Connect(new UnixDomainSocketEndPoint("/run/systemd/journal/socket"));
            // Keep each event on one line, including device names from the kernel.
            var safe = line.Replace('\n', ' ').Replace('\r', ' ');
            socket.Send(Encoding.UTF8.GetBytes($"SYSLOG_IDENTIFIER=atomic-input-handover\nPRIORITY=6\nMESSAGE={safe}\n"));
        }
        catch (Exception error) when (error is SocketException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Console.Error.WriteLine($"atomic-input-handover: {line}");
        }
    }
}
