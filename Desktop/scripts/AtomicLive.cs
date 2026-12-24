#:property AllowUnsafeBlocks=true
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

if (args is not [var root, .. var compositorArgs]) return 2;
var session = Directory.CreateTempSubdirectory("atomic-live-");
var processFile = Path.Combine(session.FullName, "process");
var stop = 0;
using var interrupt = Watch(PosixSignal.SIGINT, 2);
using var hangup = Watch(PosixSignal.SIGHUP, 1);
using var terminate = Watch(PosixSignal.SIGTERM, 15);
try
{
    using var tty = Pty.Open();
    var start = Start("bash", "-c", "exec dotnet \"$@\" < \"$ATOMIC_LIVE_PTY\"", "atomic-live", "watch", "run",
        "--project", Path.Combine(root, "src/Atomic.Compositor/Atomic.Compositor.csproj"),
        "--configuration", "Debug", "--no-launch-profile");
    if (compositorArgs.Length > 0)
    {
        start.ArgumentList.Add("--");
        foreach (var arg in compositorArgs) start.ArgumentList.Add(arg);
    }
    start.WorkingDirectory = root;
    start.Environment["ATOMIC_LIVE_PTY"] = tty.Name;
    start.Environment["ATOMIC_LIVE_PROCESS_FILE"] = processFile;
    start.Environment["DOTNET_WATCH_RESTART_ON_RUDE_EDIT"] = "0";
    start.Environment["DOTNET_WATCH_SUPPRESS_EMOJIS"] = "1";
    start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
    // Keep the controlling VT unchanged; only the watcher's stdin uses the PTY.
    start.RedirectStandardOutput = start.RedirectStandardError = true;
    using var watcher = Process.Start(start) ?? throw new IOException("Could not start dotnet watch.");
    SafeFileHandle? compositor = null;
    var stdout = Drain(watcher.StandardOutput, Console.Out, tty.Master);
    var stderr = Drain(watcher.StandardError, Console.Error, tty.Master);
    try
    {
        while (!watcher.HasExited)
        {
            if (compositor is null && File.Exists(processFile) && int.TryParse(File.ReadAllText(processFile), out var pid))
            {
                if (pid <= 0) throw new IOException("Invalid compositor PID.");
                var fd = Native.pidfd_open(pid, 0);
                if (fd < 0)
                {
                    if (Marshal.GetLastPInvokeError() == 3) break; // ESRCH
                    throw new Win32Exception();
                }
                compositor = new SafeFileHandle(fd, ownsHandle: true);
            }
            var signal = Interlocked.Exchange(ref stop, 0);
            if (compositor is null && signal != 0) break;
            if (compositor is not null)
            {
                var fd = (int)compositor.DangerousGetHandle();
                var poll = new Native.PollFd { FileDescriptor = fd, Events = 1 }; // POLLIN
                if (Native.poll(ref poll, 1, 0) > 0) break;
                if (signal != 0 && Native.pidfd_send_signal(fd, signal, 0, 0) < 0)
                {
                    if (Marshal.GetLastPInvokeError() == 3) break;
                    throw new Win32Exception();
                }
            }
            await Task.Delay(200);
        }
        return watcher.HasExited ? watcher.ExitCode : 0;
    }
    finally
    {
        compositor?.Dispose();
        if (!watcher.HasExited)
        {
            // The watcher owns the app; let it clean up before escalating.
            Native.kill(watcher.Id, 15);
            if (!watcher.WaitForExit(5000) && !watcher.HasExited)
                watcher.Kill(entireProcessTree: true);
        }
        await watcher.WaitForExitAsync();
        await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5));
    }
}
finally { session.Delete(recursive: true); }

PosixSignalRegistration Watch(PosixSignal kind, int number) => PosixSignalRegistration.Create(kind, context =>
{
    context.Cancel = true;
    Interlocked.Exchange(ref stop, number);
});

static ProcessStartInfo Start(string program, params string[] arguments)
{
    var start = new ProcessStartInfo(program) { UseShellExecute = false };
    foreach (var arg in arguments) start.ArgumentList.Add(arg);
    return start;
}

static async Task Drain(StreamReader input, TextWriter log, FileStream terminal)
{
    const string prompt = "/ Never (v)";
    var buffer = new char[4096];
    var matched = 0;
    while (await input.ReadAsync(buffer) is > 0 and var count)
    {
        await log.WriteAsync(buffer.AsMemory(0, count));
        await log.FlushAsync();
        for (var i = 0; i < count; i++)
        {
            matched = buffer[i] == prompt[matched] ? matched + 1 : buffer[i] == prompt[0] ? 1 : 0;
            if (matched != prompt.Length) continue;
            lock (terminal)
            {
                terminal.WriteByte((byte)'n');
                terminal.Flush();
            }
            matched = 0;
        }
    }
}

sealed record Pty(FileStream Master, SafeFileHandle Slave, string Name) : IDisposable
{
    internal static Pty Open()
    {
        if (Native.openpty(out var master, out var slave, 0, 0, 0) < 0) throw new Win32Exception();
        var slaveHandle = new SafeFileHandle(slave, ownsHandle: true);
        var masterHandle = new SafeFileHandle(master, ownsHandle: true);
        try
        {
            var name = Marshal.PtrToStringUTF8(Native.ttyname(slave)) ?? throw new Win32Exception();
            using var raw = Process.Start("stty", ["-F", name, "raw", "-echo"]) ?? throw new IOException("Could not configure the watcher's PTY.");
            raw.WaitForExit();
            if (raw.ExitCode != 0) throw new IOException("Could not set the watcher's PTY to raw mode.");
            // openpty does not set close-on-exec. The watch process only needs its stdin.
            if (Native.fcntl(master, 2, 1) < 0 || Native.fcntl(slave, 2, 1) < 0) throw new Win32Exception();
            return new(new FileStream(masterHandle, FileAccess.Write), slaveHandle, name);
        }
        catch
        {
            masterHandle.Dispose();
            slaveHandle.Dispose();
            throw;
        }
    }
    public void Dispose()
    {
        Master.Dispose();
        Slave.Dispose();
    }
}

static partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct PollFd { internal int FileDescriptor; internal short Events, Returned; }
    [LibraryImport("libc", SetLastError = true)] internal static partial int openpty(out int master, out int slave, nint name, nint termios, nint winsize);
    [LibraryImport("libc", SetLastError = true)] internal static partial nint ttyname(int fd);
    [LibraryImport("libc", SetLastError = true)] internal static partial int fcntl(int fd, int command, int value);
    [LibraryImport("libc", SetLastError = true)] internal static partial int pidfd_open(int pid, uint flags);
    [LibraryImport("libc", SetLastError = true)] internal static partial int pidfd_send_signal(int fd, int signal, nint info, uint flags);
    [LibraryImport("libc")] internal static partial int poll(ref PollFd fds, nuint count, int timeout);
    [LibraryImport("libc")] internal static partial int kill(int pid, int signal);
}
