namespace Atomic.Desktop.Compositor.Vault;

/// <summary>Answers questions about a peer process for trust checks.
/// Injectable so broker logic can be tested without real processes.</summary>
internal interface IProcessInfo
{
    string? GetExePath(int pid);
    string[] GetCmdLine(int pid);
    bool IsAlive(int pid);
}

internal sealed class LinuxProcessInfo : IProcessInfo
{
    public string? GetExePath(int pid)
    {
        try
        {
            var target = File.ResolveLinkTarget($"/proc/{pid}/exe", returnFinalTarget: true)?.FullName;
            // A process launched before a live RPM upgrade keeps running from
            // the deleted previous release; /proc reports the path with a
            // " (deleted)" suffix, which must not fail identity checks.
            return target?.EndsWith(" (deleted)", StringComparison.Ordinal) == true
                ? target[..^" (deleted)".Length]
                : target;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public string[] GetCmdLine(int pid)
    {
        try
        {
            var bytes = File.ReadAllBytes($"/proc/{pid}/cmdline");
            return System.Text.Encoding.UTF8.GetString(bytes)
                .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public bool IsAlive(int pid) => Directory.Exists($"/proc/{pid}");
}
