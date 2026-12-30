using System.ComponentModel;
using System.Diagnostics;

namespace Atomic.Desktop.Compositor;

// Only the Drive worker is replaced. The compositor retains the lifetime pipe,
// and a development or staged session still uses its own bundled worker.
internal sealed class DriveSessionProcess : IDisposable
{
    private const string PackageRoot = "/usr/lib/atomic-suite";
    private readonly CancellationTokenSource stopping = new();
    private readonly Task supervision;

    internal DriveSessionProcess(Func<string?> installedWorker, TimeSpan interval) =>
        supervision = Task.Run(() => SuperviseAsync(installedWorker, interval, stopping.Token));

    internal static DriveSessionProcess? Start()
    {
        var session = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var bundled = Path.Combine(session, "drive", "Atomic.Drive.Service");
        var packageSession = IsPackageSession();
        if (!packageSession && !File.Exists(bundled))
            return null;

        // The only live source for an RPM session is the root-owned release
        // marker, written at the end of a successful package transaction.
        return new DriveSessionProcess(packageSession ? () => InstalledWorker(PackageRoot) : () => File.Exists(bundled) ? bundled : null,
            TimeSpan.FromSeconds(2));
    }

    private static bool IsPackageSession()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var executable = File.ResolveLinkTarget("/proc/self/exe", returnFinalTarget: true)?.FullName;
            var session = Path.GetDirectoryName(executable);
            var release = Path.GetDirectoryName(session);
            return Path.GetFileName(session) == "session" &&
                Path.GetFileName(release)?.StartsWith("atomic-desktop-", StringComparison.Ordinal) == true &&
                Path.GetDirectoryName(release) == Path.Combine(PackageRoot, "releases");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static string? InstalledWorker(string root)
    {
        try
        {
            var release = File.ReadAllText(Path.Combine(root, "drive-release")).Trim();
            if (!release.StartsWith("atomic-desktop-", StringComparison.Ordinal) ||
                !release.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_') ||
                new DirectoryInfo(Path.Combine(root, "current")).LinkTarget != $"releases/{release}")
                return null;
            var worker = Path.Combine(root, "releases", release, "session", "drive", "Atomic.Drive.Service");
            return File.Exists(worker) ? worker : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static async Task SuperviseAsync(Func<string?> installedWorker, TimeSpan interval, CancellationToken cancellation)
    {
        Process? worker = null;
        string? running = null;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var desired = installedWorker();
                if (worker?.HasExited == true)
                {
                    worker.Dispose();
                    worker = null;
                }
                if (desired is not null && worker is not null && desired != running)
                {
                    // Drain already accepted requests but keep the lifetime pipe
                    // open so logout still stops the worker promptly.
                    try
                    {
                        await worker.StandardInput.WriteLineAsync("reload".AsMemory(), cancellation);
                        await worker.StandardInput.FlushAsync(cancellation);
                    }
                    catch (IOException) when (worker.HasExited) { }
                    catch (IOException)
                    {
                        // An unavailable pipe isn't a reason to kill active work.
                        await Task.Delay(interval, cancellation);
                        continue;
                    }
                    await worker.WaitForExitAsync(cancellation);
                    worker.Dispose();
                    worker = null;
                    continue; // The target may have changed again while draining.
                }
                if (desired is not null && worker is null)
                {
                    var start = new ProcessStartInfo(desired) { UseShellExecute = false, RedirectStandardInput = true };
                    start.Environment.Remove("ATOMIC_VAULT_PASSPHRASE");
                    try
                    {
                        worker = Process.Start(start);
                        running = desired;
                    }
                    catch (Win32Exception)
                    {
                        Console.Error.WriteLine("atomic: could not start the Desktop Drive service");
                    }
                }
                await Task.Delay(interval, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (worker is not null)
            {
                using (worker)
                {
                    try { worker.StandardInput.Close(); }
                    catch (IOException) { }
                    if (!worker.WaitForExit(2000))
                    {
                        try { worker.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException) { }
                    }
                }
            }
        }
    }

    public void Dispose()
    {
        stopping.Cancel();
        supervision.GetAwaiter().GetResult();
        stopping.Dispose();
    }
}
