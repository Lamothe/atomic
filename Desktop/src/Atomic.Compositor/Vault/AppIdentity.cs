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
    private const string RpmRoot = "/usr/lib/atomic-suite/";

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
        ["Manager"] = "atomic-manager",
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

    internal static bool IsTrustedExe(string exePath, string appId, string[] cmdLine)
    {
        if (exePath.StartsWith(RpmRoot, StringComparison.Ordinal))
            return IsTrustedRpm(exePath, appId, cmdLine, PackageOwner);
        // Do not treat unrecognised suite paths as a development build.
        if (exePath.Contains("/atomic-suite/", StringComparison.Ordinal))
            return false;
        if (exePath.Contains("/atomic/updater/", StringComparison.Ordinal))
            return true;
        return Environment.GetEnvironmentVariable("ATOMIC_VAULT_ALLOW_DEV") == "1" &&
            exePath.Contains("/Projects/atomic/", StringComparison.Ordinal);
    }

    internal static bool IsTrustedRpm(string exePath, string appId, string[] cmdLine, Func<string, string?> packageOwner)
    {
        if (exePath.StartsWith(RpmRoot + "releases/atomic-desktop-", StringComparison.Ordinal))
            return packageOwner(exePath) == "atomic-desktop";

        var appRoot = RpmRoot + $"apps/{appId}/Applications/";
        if (exePath.StartsWith(appRoot, StringComparison.Ordinal))
            return packageOwner(exePath) == appId;

        // The runtime is shared, but the app it actually loads must be owned
        // by its own RPM. Do not infer identity from an arbitrary later arg.
        if (exePath != RpmRoot + "electron/electron" || packageOwner(exePath) != "atomic-electron")
            return false;
        var project = cmdLine.Skip(1).FirstOrDefault(arg => !arg.StartsWith('-'));
        return project is not null && project.StartsWith(appRoot, StringComparison.Ordinal) &&
            FromPath(project) == appId && packageOwner(Path.Combine(project, "package.json")) == appId;
    }

    private static string? PackageOwner(string exePath)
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
                return null;
            }
            return process.ExitCode == 0 ? process.StandardOutput.ReadToEnd().Trim() : null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    internal static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
