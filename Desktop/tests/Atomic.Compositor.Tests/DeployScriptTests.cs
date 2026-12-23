using System.Diagnostics;
using System.Security.Cryptography;

namespace Atomic.Desktop.Compositor.Tests;

/// <summary>Tests deployment registration checks with an isolated fake publish.</summary>
public sealed class DeployScriptTests : IDisposable
{
    private readonly string _root = Path.Combine("/tmp", $"atomic-deploy-{Guid.NewGuid():N}");
    private readonly string _project;
    private readonly string _home;
    private readonly string _installedSession;
    private readonly string _installedDesktop;
    private readonly string _dotnet;

    public DeployScriptTests()
    {
        _home = Path.Combine(_root, "home");
        _project = Path.Combine(_home, "Projects", "atomic", "Desktop");
        var scripts = Path.Combine(_project, "scripts");
        Directory.CreateDirectory(scripts);
        Directory.CreateDirectory(_home);
        _installedSession = Path.Combine(_root, "installed-session");
        _installedDesktop = Path.Combine(_root, "installed-desktop");
        _dotnet = Path.Combine(_root, "dotnet");

        // Only the audited script may run on a development host. Any change
        // must be reviewed before redirecting its registration paths in tests.
        var deployBytes = File.ReadAllBytes(Path.Combine(RepoFiles.Root, "scripts", "deploy.sh"));
        var digest = Convert.ToHexString(SHA256.HashData(deployBytes));
        Assert.Equal("9B38DF24CC6841BC2DC72DDD82DB0723D0D71F4C0AA3CAC87D32C34CC2C3B97C", digest);
        var deploy = System.Text.Encoding.UTF8.GetString(deployBytes)
            .Replace("installed_session=/usr/local/bin/atomic-session", $"installed_session='{_installedSession}'", StringComparison.Ordinal)
            .Replace("installed_desktop=/usr/share/wayland-sessions/atomic.desktop", $"installed_desktop='{_installedDesktop}'", StringComparison.Ordinal);
        Assert.DoesNotContain("installed_session=/usr/local/bin/atomic-session", deploy);
        Assert.DoesNotContain("installed_desktop=/usr/share/wayland-sessions/atomic.desktop", deploy);
        File.WriteAllText(Path.Combine(scripts, "deploy.sh"), deploy);
        File.Copy(Path.Combine(RepoFiles.Root, "scripts", "atomic-session"), Path.Combine(scripts, "atomic-session"));
        File.Copy(Path.Combine(RepoFiles.Root, "scripts", "atomic.desktop"), Path.Combine(scripts, "atomic.desktop"));
        var taskbarBytes = File.ReadAllBytes(Path.Combine(RepoFiles.Root, "scripts", "publish-taskbar.sh"));
        Assert.Equal("C28EB4B555E9823112E9051D7CC5E930B64327F44D1C8A01C30D3C8634CED58E",
            Convert.ToHexString(SHA256.HashData(taskbarBytes)));
        WriteExecutable(Path.Combine(scripts, "publish-taskbar.sh"), System.Text.Encoding.UTF8.GetString(taskbarBytes));
        var dashboardBytes = File.ReadAllBytes(Path.Combine(RepoFiles.Root, "scripts", "publish-dashboard.sh"));
        Assert.Equal("FAAEE3E6704FBA49C8D5F7E19BCAC4309CF60D3B813DB62DDDF007D148D5B757",
            Convert.ToHexString(SHA256.HashData(dashboardBytes)));
        WriteExecutable(Path.Combine(scripts, "publish-dashboard.sh"), System.Text.Encoding.UTF8.GetString(dashboardBytes));
        var chromeBytes = File.ReadAllBytes(Path.Combine(RepoFiles.Root, "scripts", "publish-window-chrome.sh"));
        Assert.Equal("F1C66EB48DD262CF61FCE84AE6513E903555B4888727DECB171533478A85AC65",
            Convert.ToHexString(SHA256.HashData(chromeBytes)));
        WriteExecutable(Path.Combine(scripts, "publish-window-chrome.sh"), System.Text.Encoding.UTF8.GetString(chromeBytes));
        File.WriteAllText(Path.Combine(scripts, "atomic-dev.sh"), string.Empty);
        var compositor = Directory.CreateDirectory(Path.Combine(_project, "src", "Atomic.Compositor"));
        File.WriteAllText(Path.Combine(compositor.FullName, "atomic-dialog.py"), "dialog helper");
        File.WriteAllText(Path.Combine(compositor.FullName, "atomic-uninstall.py"), "uninstall helper");
        WriteExecutable(_dotnet, """
            #!/usr/bin/env bash
            if [ "$1" = build ]; then
                project=$(basename "$2" .csproj)
                while [ "$1" != -o ]; do shift; done
                printf 'module' > "$2/$project.dll"
                exit
            fi
            mkdir -p "$FAKE_PROJECT/build/atomic"
            printf '' > "$FAKE_PROJECT/build/atomic/libcoreclr.so"
            printf 'compositor' > "$FAKE_PROJECT/build/atomic/Atomic.Compositor.dll"
            printf '#!/usr/bin/env bash\nexit 0\n' > "$FAKE_PROJECT/build/atomic/Atomic.Compositor"
            chmod 755 "$FAKE_PROJECT/build/atomic/Atomic.Compositor"
            """);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void UnregisteredVtInstall_PublishesWithoutWarning()
    {
        var result = Run();

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("WARNING:", result.Error);
        Assert.True(File.Exists(Path.Combine(_project, "build", "atomic", "libcoreclr.so")));
        Assert.True(File.Exists(TaskbarGeneration.PublishedPath(Path.Combine(_project, "build", "atomic"))));
        Assert.True(File.Exists(DashboardWidgetModules.PublishedPath(Path.Combine(_project, "build", "atomic"))));
        Assert.True(File.Exists(WindowChromeModules.PublishedPath(Path.Combine(_project, "build", "atomic"))));
    }

    [Fact]
    public void WindowChromeOnly_PublishesWithoutWritingTheHost()
    {
        var publish = Directory.CreateDirectory(Path.Combine(_project, "build", "atomic")).FullName;
        var host = Path.Combine(publish, "Atomic.Compositor.dll");
        File.WriteAllText(host, "existing publish");

        var result = Run(option: "--window-chrome");

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.Exists(WindowChromeModules.PublishedPath(publish)));
        Assert.False(File.Exists(TaskbarGeneration.PublishedPath(publish)));
        Assert.False(File.Exists(DashboardWidgetModules.PublishedPath(publish)));
        Assert.Equal("existing publish", File.ReadAllText(host));
    }

    [Fact]
    public void DashboardOnly_ReplacesWidgetsInAnExistingPublish()
    {
        var publish = Directory.CreateDirectory(Path.Combine(_project, "build", "atomic")).FullName;
        var host = Path.Combine(publish, "Atomic.Compositor.dll");
        File.WriteAllText(host, "existing publish");

        var result = Run(option: "--dashboard");

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.Exists(DashboardWidgetModules.PublishedPath(publish)));
        Assert.False(File.Exists(TaskbarGeneration.PublishedPath(publish)));
        Assert.Equal("dialog helper", File.ReadAllText(Path.Combine(publish, "atomic-dialog.py")));
        Assert.Equal("uninstall helper", File.ReadAllText(Path.Combine(publish, "atomic-uninstall.py")));
        Assert.Equal("existing publish", File.ReadAllText(host));
    }

    [Fact]
    public void MatchingRegistration_PublishesWithoutWarning()
    {
        InstallRegistration();

        var result = Run();

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("WARNING:", result.Error);
    }

    [Fact]
    public void DifferentCheckout_IsRejectedBeforePublishing()
    {
        var otherHome = Path.Combine(_root, "other-home");
        Directory.CreateDirectory(Path.Combine(otherHome, "Projects", "atomic", "Desktop"));

        var result = Run(otherHome);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("both launchers use", result.Error);
        Assert.False(Directory.Exists(Path.Combine(_project, "build", "atomic")));
    }

    [Theory]
    [InlineData("launcher")]
    [InlineData("desktop")]
    [InlineData("missing-launcher")]
    [InlineData("missing-desktop")]
    public void StaleOrPartialRegistration_WarnsWithoutBlockingPublish(string mismatch)
    {
        InstallRegistration();
        switch (mismatch)
        {
            case "launcher":
                File.AppendAllText(_installedSession, "# obsolete\n");
                break;
            case "desktop":
                File.AppendAllText(_installedDesktop, "# obsolete\n");
                break;
            case "missing-launcher":
                File.Delete(_installedSession);
                break;
            case "missing-desktop":
                File.Delete(_installedDesktop);
                break;
        }

        var result = Run();

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("WARNING:", result.Error);
        Assert.Contains("login session may use an old build", result.Error);
        Assert.True(File.Exists(Path.Combine(_project, "build", "atomic", "libcoreclr.so")));
    }

    private void InstallRegistration()
    {
        File.Copy(Path.Combine(_project, "scripts", "atomic-session"), _installedSession);
        File.Copy(Path.Combine(_project, "scripts", "atomic.desktop"), _installedDesktop);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(_installedSession,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private (int ExitCode, string Error) Run(string? home = null, string? option = null)
    {
        var start = new ProcessStartInfo("bash")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.FileName = "timeout";
        start.ArgumentList.Add("--kill-after=1s");
        start.ArgumentList.Add("5s");
        start.ArgumentList.Add("bash");
        start.ArgumentList.Add(Path.Combine(_project, "scripts", "deploy.sh"));
        if (option is not null)
        {
            start.ArgumentList.Add(option);
        }
        start.Environment["HOME"] = home ?? _home;
        start.Environment["DOTNET"] = _dotnet;
        start.Environment["FAKE_PROJECT"] = _project;

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(8000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("deploy.sh did not finish");
        }
        Assert.True(Task.WaitAll([output, error], TimeSpan.FromSeconds(1)), "deploy.sh kept a stream open");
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
