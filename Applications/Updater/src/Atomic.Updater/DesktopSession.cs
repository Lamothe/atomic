using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Atomic.Updater;

internal static class DesktopSession
{
    private static string? SocketPath
    {
        get
        {
            if (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Split(':').Contains("ATOMIC") != true ||
                Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is not { Length: > 0 } display)
                return null;
            return Path.IsPathRooted(display) ? display :
                Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime
                    ? Path.Combine(runtime, display) : null;
        }
    }

    public static bool CanLogOut => SocketPath is not null;

    public static async Task LogOut()
    {
        var path = SocketPath ?? throw new InvalidOperationException("There is no active ATOMIC Wayland session.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token).ConfigureAwait(false);

        // Ask the kernel which compositor owns this window's Wayland socket. Target that
        // process, not all sessions for this user. SIGTERM uses ATOMIC's normal shutdown path.
        using var process = GetCompositor(socket);
        if (SignalProcess(process, SigTerm, 0, 0) != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    private const int SocketLevel = 1;
    private const int PeerCredentials = 17;
    private const int PeerPidFd = 77;
    private const int SigTerm = 15;

    private static SafeFileHandle GetCompositor(Socket socket)
    {
        uint size = sizeof(int);
        if (GetPeerPidFd(socket.SafeHandle, SocketLevel, PeerPidFd, out var fd, ref size) != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var process = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            size = 3 * sizeof(int);
            if (GetPeerCredentials(socket.SafeHandle, SocketLevel, PeerCredentials, out var peer, ref size) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (peer.Pid <= 0 || peer.Uid != GetEffectiveUserId() ||
                new FileInfo($"/proc/{peer.Pid}/exe").LinkTarget is not { } executable ||
                Path.GetFileName(executable) is not ("Atomic.Compositor" or "Atomic.Compositor (deleted)"))
                throw new InvalidOperationException("This Wayland display is not owned by your ATOMIC compositor.");
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credentials { public int Pid; public uint Uid; public uint Gid; }

    [DllImport("libc.so.6", EntryPoint = "getsockopt", SetLastError = true)]
    private static extern int GetPeerCredentials(SafeSocketHandle socket, int level, int option, out Credentials value, ref uint length);

    [DllImport("libc.so.6", EntryPoint = "getsockopt", SetLastError = true)]
    private static extern int GetPeerPidFd(SafeSocketHandle socket, int level, int option, out int value, ref uint length);

    [DllImport("libc.so.6", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc.so.6", EntryPoint = "pidfd_send_signal", SetLastError = true)]
    private static extern int SignalProcess(SafeFileHandle process, int signal, nint info, uint flags);
}
