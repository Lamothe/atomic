using System.Diagnostics;
using System.Security.Cryptography;

namespace Atomic.Desktop.Compositor.Tests;

/// <summary>Checks the login launcher against stub executables, never a compositor.</summary>
public sealed class SessionLauncherScriptTests : IDisposable
{
    private readonly string _root = Path.Combine("/tmp", $"atomic-session-{Guid.NewGuid():N}");
    private readonly string _home;
    private readonly string _bin;
    private readonly string _capture;
    private readonly string _fallback;
    private readonly string _launcher;

    public SessionLauncherScriptTests()
    {
        _home = Path.Combine(_root, "home");
        _bin = Path.Combine(_root, "bin");
        _capture = Path.Combine(_root, "capture");
        _fallback = Path.Combine(_root, "fallback-compositor");
        _launcher = Path.Combine(_root, "atomic-session");
        Directory.CreateDirectory(_home);
        Directory.CreateDirectory(_bin);

        // Even a regression that executes the fallback directly can only run
        // this stub, never the host's installed compositor.
        var scriptBytes = File.ReadAllBytes(Path.Combine(RepoFiles.Root, "scripts", "atomic-session"));
        var script = System.Text.Encoding.UTF8.GetString(scriptBytes);
        var digest = Convert.ToHexString(SHA256.HashData(scriptBytes));
        // Fail closed if launcher code changes: the test must be re-reviewed
        // before any modified shell script can execute on a development host.
        Assert.Equal("21FE6790DDC46F8554D5691CA94BEA93AAF45B3FDA7F93B7EDB245817076E78A", digest);
        const string fallbackPath = "/usr/local/lib/atomic/Atomic.Compositor";
        Assert.Contains(fallbackPath, script);
        script = script.Replace(fallbackPath, _fallback, StringComparison.Ordinal);
        Assert.DoesNotContain(fallbackPath, script);
        File.WriteAllText(_launcher, script);
        WriteExecutable(_fallback, """
            #!/usr/bin/env bash
            printf 'fallback\n%s\n%s\n%s\n' "$0" "$XDG_CURRENT_DESKTOP" "$XDG_SESSION_TYPE" > "$CAPTURE"
            """);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void ValidUserBuild_IsSelectedForBothInputGroupPaths(bool hasInputGroup, bool supervised)
    {
        var userBuild = Path.Combine(_home, "Projects", "atomic", "Desktop", "build", "atomic");
        Directory.CreateDirectory(userBuild);
        File.WriteAllText(Path.Combine(userBuild, "libcoreclr.so"), string.Empty);
        WriteExecutable(Path.Combine(userBuild, "Atomic.Compositor"), """
            #!/usr/bin/env bash
            printf 'user\n%s\n%s\n' "$XDG_CURRENT_DESKTOP" "$XDG_SESSION_TYPE" > "$CAPTURE"
            for arg in "$@"; do printf '%s\n' "$arg" >> "$CAPTURE"; done
            """);

        var output = Run(hasInputGroup, ["--start-locked", "--lock-pin"], supervised: supervised);

        Assert.Equal(0, output.ExitCode);
        Assert.Equal(new[] { "user", "ATOMIC:GNOME", "wayland", "--start-locked", "--lock-pin" }, File.ReadAllLines(_capture));
        Assert.Equal("ATOMIC", File.ReadAllText(_capture + ".portal"));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public void MissingOrIncompleteUserBuild_FallsBackWithoutRunningSystemCompositor(bool hasBinary, bool hasRuntime, bool hasInputGroup)
    {
        var userBuild = Path.Combine(_home, "Projects", "atomic", "Desktop", "build", "atomic");
        Directory.CreateDirectory(userBuild);
        if (hasBinary)
        {
            WriteExecutable(Path.Combine(userBuild, "Atomic.Compositor"), "#!/usr/bin/env bash\nexit 1\n");
        }
        if (hasRuntime)
        {
            File.WriteAllText(Path.Combine(userBuild, "libcoreclr.so"), string.Empty);
        }

        var output = Run(hasInputGroup);

        Assert.Equal(0, output.ExitCode);
        Assert.Equal(new[] { "fallback", _fallback, "ATOMIC:GNOME", "wayland" }, File.ReadAllLines(_capture));
    }

    [Fact]
    public void InstalledSibling_IsSelectedOverTheUserBuild()
    {
        var userBuild = Path.Combine(_home, "Projects", "atomic", "Desktop", "build", "atomic");
        Directory.CreateDirectory(userBuild);
        File.WriteAllText(Path.Combine(userBuild, "libcoreclr.so"), string.Empty);
        WriteExecutable(Path.Combine(userBuild, "Atomic.Compositor"), "#!/usr/bin/env bash\nexit 1");
        WriteExecutable(Path.Combine(_root, "Atomic.Compositor"), """
            #!/usr/bin/env bash
            printf 'sibling\n%s\n' "$0" > "$CAPTURE"
            """);

        var output = Run(hasInputGroup: true);

        Assert.Equal(0, output.ExitCode);
        Assert.Equal(new[] { "sibling", Path.Combine(_root, "Atomic.Compositor") }, File.ReadAllLines(_capture));
    }

    [Fact]
    public void StaleUpdaterLaunchersShadowingSystemOnes_AreRemoved()
    {
        var applications = Path.Combine(_home, ".local", "share", "applications");
        Directory.CreateDirectory(applications);
        var stale = Path.Combine(applications, "atomic-files.desktop");
        File.WriteAllText(stale,
            "[Desktop Entry]\nExec=" + Path.Combine(_home, ".local", "share", "atomic", "updater", "current", "files", "bin", "atomic-files") + " %U\n");
        var personal = Path.Combine(applications, "atomic-personal.desktop");
        File.WriteAllText(personal, "[Desktop Entry]\nExec=my-own-thing %U\n");
        var other = Path.Combine(applications, "other-tool.desktop");
        File.WriteAllText(other, "[Desktop Entry]\nExec=" + Path.Combine(_home, ".local", "share", "atomic", "updater", "current", "other") + "\n");

        var output = Run(hasInputGroup: true);

        Assert.Equal(0, output.ExitCode);
        Assert.False(File.Exists(stale), "a per-user Updater launcher shadowed the system one and survived login");
        Assert.True(File.Exists(personal), "an unrelated ATOMIC launcher was removed");
        Assert.True(File.Exists(other), "a non-ATOMIC launcher was removed");
    }

    [Fact]
    public void InstalledCompositorOverride_TakesPriorityOverTheUserBuild()
    {
        var userBuild = Path.Combine(_home, "Projects", "atomic", "Desktop", "build", "atomic");
        Directory.CreateDirectory(userBuild);
        File.WriteAllText(Path.Combine(userBuild, "libcoreclr.so"), string.Empty);
        WriteExecutable(Path.Combine(userBuild, "Atomic.Compositor"), "#!/usr/bin/env bash\nexit 1");
        var installed = Path.Combine(_root, "installed-compositor");
        WriteExecutable(installed, """
            #!/usr/bin/env bash
            printf 'installed\n%s\n' "$0" > "$CAPTURE"
            """);

        var output = Run(hasInputGroup: true, compositorPath: installed);

        Assert.Equal(0, output.ExitCode);
        Assert.Equal(new[] { "installed", installed }, File.ReadAllLines(_capture));
    }

    private (int ExitCode, string Error) Run(bool hasInputGroup, string[]? arguments = null, string? compositorPath = null, bool supervised = false)
    {
        WriteExecutable(Path.Combine(_bin, "systemctl"), """
            #!/usr/bin/env bash
            if [ "$2" = import-environment ]; then
                printf '%s' "$XDG_CURRENT_DESKTOP" > "$CAPTURE.portal"
            fi
            exit 0
            """);
        WriteExecutable(Path.Combine(_bin, "id"), hasInputGroup
            ? "#!/usr/bin/env bash\nprintf 'michael input\\n'\n"
            : "#!/usr/bin/env bash\nprintf 'michael\\n'\n");
        WriteExecutable(Path.Combine(_bin, "sg"), """
            #!/usr/bin/env bash
            if [ "$1" != input ] || [ "$2" != -c ]; then exit 2; fi
            exec /bin/sh -c "$3"
            """);

        var start = new ProcessStartInfo("bash")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
        };
        // GNU timeout bounds descendants that keep stderr open after the
        // launcher exits. The script digest above limits what may be run.
        start.FileName = "timeout";
        start.ArgumentList.Add("--kill-after=1s");
        start.ArgumentList.Add("5s");
        start.ArgumentList.Add("bash");
        start.ArgumentList.Add(_launcher);
        foreach (var argument in arguments ?? [])
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment["HOME"] = _home;
        start.Environment["ATOMIC_SUPERVISED"] = supervised ? "1" : "0";
        start.Environment.Remove("XDG_DATA_HOME");
        start.Environment["CAPTURE"] = _capture;
        start.Environment["PATH"] = $"{_bin}:{Environment.GetEnvironmentVariable("PATH")}";
        if (compositorPath is null)
        {
            start.Environment.Remove("ATOMIC_COMPOSITOR_PATH");
        }
        else
        {
            start.Environment["ATOMIC_COMPOSITOR_PATH"] = compositorPath;
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(8000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("atomic-session did not finish");
        }
        Assert.True(error.Wait(TimeSpan.FromSeconds(1)), "atomic-session kept stderr open");
        return (process.ExitCode, error.Result);
    }

    private static void WriteExecutable(string path, string content)
    {
        File.WriteAllText(path, content + "\n");
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }
}
