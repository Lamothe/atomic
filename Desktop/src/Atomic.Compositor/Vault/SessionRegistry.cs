using System.Collections.Concurrent;
using Atomic.Vault;

namespace Atomic.Desktop.Compositor.Vault;

internal sealed record RegisteredApp(int Pid, string AppId, string ExePath, string Sha256);

/// <summary>
/// Tracks which ATOMIC application each live process was verified as at
/// registration time (hash-at-launch). The broker consults it on every
/// request and re-checks that the process still runs the same executable
/// path, so a PID cannot be reused by a different binary.
/// </summary>
internal sealed class SessionRegistry(IProcessInfo processInfo, Func<string, bool>? trustedExe = null)
{
    private readonly ConcurrentDictionary<int, RegisteredApp> _byPid = new();
    private readonly Func<string, bool> _trustedExe = trustedExe ?? AppIdentity.IsTrustedExe;

    internal bool TryRegister(int pid, string claimedAppId, out RegisteredApp? registered, out string error)
    {
        registered = null;
        var exePath = processInfo.GetExePath(pid);
        if (exePath is null)
        {
            error = "process not found";
            return false;
        }
        var derived = AppIdentity.DeriveAppId(exePath, processInfo.GetCmdLine(pid));
        if (derived != claimedAppId)
        {
            error = $"executable does not belong to {claimedAppId}";
            return false;
        }
        if (!_trustedExe(exePath))
        {
            error = "executable is not a trusted ATOMIC build";
            return false;
        }
        try
        {
            registered = new RegisteredApp(pid, claimedAppId, exePath, AppIdentity.Sha256File(exePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "executable could not be read";
            return false;
        }
        _byPid[pid] = registered;
        error = "";
        return true;
    }

    internal bool TryAuthorize(int pid, out RegisteredApp? registered, out string error)
    {
        registered = null;
        if (!_byPid.TryGetValue(pid, out var found))
        {
            error = "process is not registered";
            return false;
        }
        var currentExe = processInfo.GetExePath(pid);
        if (currentExe is null || !string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(found.ExePath), StringComparison.Ordinal))
        {
            _byPid.TryRemove(pid, out _);
            error = "process executable changed";
            return false;
        }
        registered = found;
        error = "";
        return true;
    }

    internal void Unregister(int pid) => _byPid.TryRemove(pid, out _);
}

/// <summary>Per-application capabilities shipped in the atomic-desktop RPM
/// under /usr/share/atomic/capabilities/&lt;app-id&gt;.capabilities.</summary>
internal sealed class VaultCapabilities(IReadOnlyDictionary<string, string[]> byApp)
{
    internal static VaultCapabilities Load(string directory)
    {
        var byApp = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!Directory.Exists(directory))
            return new VaultCapabilities(byApp);
        foreach (var file in Directory.EnumerateFiles(directory, "*.capabilities"))
        {
            var appId = Path.GetFileNameWithoutExtension(file);
            byApp[appId] = File.ReadAllLines(file)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0 && !line.StartsWith('#'))
                .ToArray();
        }
        return new VaultCapabilities(byApp);
    }

    internal bool Has(string appId, string capability) =>
        byApp.TryGetValue(appId, out var caps) && caps.Contains(capability, StringComparer.Ordinal);

    internal static string RequiredFor(VaultEntry entry) =>
        entry.Kind == VaultEntry.LoginKind
            ? "vault.logins.read"
            : $"vault.secrets.{entry.Username}.read";
}
