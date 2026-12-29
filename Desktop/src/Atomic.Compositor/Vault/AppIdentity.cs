using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Atomic.Desktop.Compositor.Vault;

/// <summary>
/// Derives an ATOMIC app ID from a process's executable path and command
/// line, and decides whether an executable is a trusted ATOMIC build.
/// Electron apps share one binary, so the app directory in the command
/// line is part of the identity; .NET apphosts carry it in their path.
/// </summary>
internal static class AppIdentity
{
    private static readonly ConcurrentDictionary<string, bool> PackageOwnership = new(StringComparer.Ordinal);

    private static readonly Dictionary<string, string> PayloadDirs = new(StringComparer.Ordinal)
    {
        ["Browser"] = "atomic-browser",
        ["Terminal"] = "atomic-terminal",
        ["Files"] = "atomic-files",
        ["Piano"] = "atomic-piano",
        ["Images"] = "atomic-images",
        ["Downloader"] = "atomic-downloader",
        ["Videos"] = "atomic-videos",
        ["Studio"] = "atomic-studio",
        ["Slicer"] = "atomic-slicer",
        ["Home"] = "atomic-home",
        ["Katana"] = "atomic-katana",
        ["Atomic3dViewer"] = "atomic-3d-viewer",
        ["ComfyUILauncher"] = "atomic-comfyui-launcher",
        ["Updater"] = "atomic-updater",
    };

    internal static string? DeriveAppId(string exePath, string[] cmdLine)
    {
        return FromPath(exePath) ?? cmdLine.Select(FromPath).FirstOrDefault(id => id is not null);
    }

    private static string? FromPath(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < segments.Length; i++)
        {
            if (segments[i] == "Applications" && PayloadDirs.TryGetValue(segments[i + 1], out var appId))
                return appId;
        }
        return null;
    }

    /// <summary>
    /// An executable is trusted when it is owned by the signed
    /// atomic-desktop RPM, comes from a per-user Updater release tree,
    /// or (only with ATOMIC_VAULT_ALLOW_DEV=1) from a dev build.
    /// </summary>
    internal static bool IsTrustedExe(string exePath)
    {
        if (exePath.Contains("/atomic-suite/", StringComparison.Ordinal))
            return PackageOwnership.GetOrAdd(exePath, static path => OwnsPackageIsAtomicDesktop(path));
        if (exePath.Contains("/atomic/updater/", StringComparison.Ordinal))
            return true;
        return Environment.GetEnvironmentVariable("ATOMIC_VAULT_ALLOW_DEV") == "1" &&
            exePath.Contains("/Projects/atomic/", StringComparison.Ordinal);
    }

    private static bool OwnsPackageIsAtomicDesktop(string exePath)
    {
        try
        {
            var startInfo = new ProcessStartInfo("/usr/bin/rpm")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("-qf");
            startInfo.ArgumentList.Add("--queryformat");
            startInfo.ArgumentList.Add("%{NAME}");
            startInfo.ArgumentList.Add(exePath);
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("rpm did not start");
            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
            return process.ExitCode == 0 &&
                process.StandardOutput.ReadToEnd().Trim() == "atomic-desktop";
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    internal static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
