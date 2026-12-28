using System.Diagnostics;

namespace Atomic.Desktop.Compositor;

internal sealed class DriveSessionProcess(Process process) : IDisposable
{
    internal static DriveSessionProcess? Start()
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "drive", "Atomic.Drive.Service");
        if (!File.Exists(executable))
            return null;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardInput = true };
        start.Environment.Remove("ATOMIC_VAULT_PASSPHRASE");
        // Cloud operations are in a separate process, not on the compositor's render path.
        try { return Process.Start(start) is { } worker ? new DriveSessionProcess(worker) : null; }
        catch (System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine("atomic: could not start the Desktop Drive service");
            return null;
        }
    }

    public void Dispose()
    {
        using (process)
        {
            // Close the lifetime pipe and allow a clean stop before forcing a stuck worker out.
            process.StandardInput.Close();
            if (!process.WaitForExit(2000))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
        }
    }
}
