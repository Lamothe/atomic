using System.Diagnostics;
using Xunit;

namespace Atomic.Files.Tests;

[Collection("Gio native library")]
public sealed class FileAppsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("atomic-files-apps-").FullName;

    static FileAppsTests() => Gio.Module.Initialize();

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* temp cleanup is best effort */ }
    }

    private static Gio.FileInfo Info(string? contentType, bool canExecute, Gio.FileType type = Gio.FileType.Regular)
    {
        var info = Gio.FileInfo.New();
        if (contentType is not null)
            info.SetContentType(contentType);
        info.SetFileType(type);
        info.SetAttributeBoolean("access::can-execute", canExecute);
        return info;
    }

    [Theory]
    [InlineData("application/vnd.appimage")]
    [InlineData("application/x-executable")]
    [InlineData("application/x-iso9660-appimage")]
    public void ExecutableBinariesAreRunnable(string contentType)
    {
        using var info = Info(contentType, canExecute: true);
        Assert.True(FileApps.IsExecutableBinary(info));
    }

    [Theory]
    [InlineData("application/vnd.appimage", false)]
    [InlineData("text/x-shellscript", true)]
    [InlineData("text/plain", true)]
    [InlineData("application/pdf", true)]
    [InlineData(null, true)]
    public void NonBinariesAndNonExecutablesAreNotRunnable(string? contentType, bool canExecute)
    {
        using var info = Info(contentType, canExecute);
        Assert.False(FileApps.IsExecutableBinary(info));
    }

    [Fact]
    public void DirectoriesAreNotRunnable()
    {
        using var info = Info("application/x-executable", canExecute: true, Gio.FileType.Directory);
        Assert.False(FileApps.IsExecutableBinary(info));
    }

    [Fact]
    public void ProgramCommandLineQuotesThePathAndPassesTheTarget()
    {
        Assert.Equal("'/my apps/my launcher' %f",
            FileApps.ProgramCommandLine("/my apps/my launcher", "%f"));
        Assert.Equal("'/usr/bin/foo' %u",
            FileApps.ProgramCommandLine("/usr/bin/foo", "%u"));
    }

    [Theory]
    [InlineData("/usr/bin/foo %U", "%f", "/usr/bin/foo %f")]
    [InlineData("/usr/bin/foo %F", "%f", "/usr/bin/foo %f")]
    [InlineData("/usr/bin/foo", "%f", "/usr/bin/foo %f")]
    [InlineData("/usr/bin/foo", "%u", "/usr/bin/foo %u")]
    [InlineData("env A=1 /usr/bin/foo %i %c", "%f", "env A=1 /usr/bin/foo %f")]
    [InlineData("/usr/bin/foo --file=%f", "%u", "/usr/bin/foo --file=%u")]
    [InlineData("/usr/bin/foo %%", "%f", "/usr/bin/foo % %f")]
    public void DesktopExecCommandLineTranslatesFieldCodes(string exec, string placeholder, string expected) =>
        Assert.Equal(expected, FileApps.DesktopExecCommandLine(exec, placeholder));

    [Fact]
    public void ParseDesktopEntryReadsNameAndExecFromTheFirstGroup()
    {
        var (name, exec) = FileApps.ParseDesktopEntry(
            "[Desktop Entry]\nName=My Launcher\nExec=/usr/bin/foo %U\n\n[Desktop Action Extra]\nExec=/usr/bin/other\n");
        Assert.Equal("My Launcher", name);
        Assert.Equal("/usr/bin/foo %U", exec);
    }

    [Fact]
    public void CustomLauncherAcceptsAnExecutableProgram()
    {
        var program = Path.Combine(root, "my launcher");
        File.WriteAllText(program, "#!/bin/sh\n");
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var target = Path.Combine(root, "notes.txt");
        File.WriteAllText(target, "hello");

        using var app = FileApps.CreateCustomLauncher(
            Gio.FileHelper.NewForPath(program), Gio.FileHelper.NewForPath(target));
        Assert.Contains("%f", app.GetCommandline(), StringComparison.Ordinal);
        Assert.Contains("my launcher", app.GetCommandline(), StringComparison.Ordinal);
    }

    [Fact]
    public void CustomLauncherUsesUriPlaceholderForRemoteTargets()
    {
        var program = Path.Combine(root, "launcher");
        File.WriteAllText(program, "#!/bin/sh\n");
        File.SetUnixFileMode(program, UnixFileMode.UserExecute);

        using var app = FileApps.CreateCustomLauncher(
            Gio.FileHelper.NewForPath(program), Gio.FileHelper.NewForUri("smb://server/share/notes.txt"));
        Assert.Contains("%u", app.GetCommandline(), StringComparison.Ordinal);
    }

    [Fact]
    public void CustomLauncherReadsDesktopFiles()
    {
        var program = Path.Combine(root, "mine.desktop");
        File.WriteAllText(program, "[Desktop Entry]\nName=Mine\nExec=/usr/bin/foo %U\n");
        var target = Path.Combine(root, "notes.txt");
        File.WriteAllText(target, "hello");

        using var app = FileApps.CreateCustomLauncher(
            Gio.FileHelper.NewForPath(program), Gio.FileHelper.NewForPath(target));
        Assert.Equal("Mine", app.GetDisplayName());
        // GLib lists a trailing %f of its own in GetCommandline(); the launch itself passes the file once.
        Assert.Contains("/usr/bin/foo %f", app.GetCommandline(), StringComparison.Ordinal);
    }

    [Fact]
    public void RememberedLauncherAppearsWithoutBecomingDefault()
    {
        const string type = "application/x-atomic-files-test-remembered-launcher";
        var desktop = Path.Combine(root, "test.desktop");
        File.WriteAllText(desktop, "[Desktop Entry]\nName=Test Application\nExec=/usr/bin/true\n");
        var preferences = new Preferences();
        Assert.True(preferences.RememberLauncher(type, desktop));
        Assert.False(preferences.RememberLauncher(type, desktop));
        using var target = Gio.FileHelper.NewForPath(Path.Combine(root, "test.file"));

        var (apps, defaultApp) = FileApps.ForType(type, target,
            [Path.Combine(root, "missing.desktop"), ..preferences.OpenWithLaunchers[type]]);
        try
        {
            Assert.Null(defaultApp);
            Assert.Equal("Test Application", Assert.Single(apps).GetDisplayName());
            Assert.Null(Gio.AppInfoHelper.GetDefaultForType(type, mustSupportUris: false));
        }
        finally
        {
            foreach (var app in apps)
                app.Dispose();
        }
    }

    [Fact]
    public void CustomLauncherRejectsProgramsWithoutTheExecutableBit()
    {
        var program = Path.Combine(root, "plain");
        File.WriteAllText(program, "not a program");
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var target = Path.Combine(root, "notes.txt");
        File.WriteAllText(target, "hello");

        Assert.Throws<IOException>(() => FileApps.CreateCustomLauncher(
            Gio.FileHelper.NewForPath(program), Gio.FileHelper.NewForPath(target)).Dispose());
    }

    [Fact]
    public void ExecutableAppImageRunsItselfWhenLaunched()
    {
        // A stand-in AppImage: a tiny ELF program with the AppImage magic
        // (AI\x02 at offset 8) patched in, writing a marker file when run.
        var marker = Path.Combine(root, "RAN");
        var source = Path.Combine(root, "marker.c");
        var program = Path.Combine(root, "Marker.AppImage");
        File.WriteAllText(source,
            "#include <stdio.h>\nint main(void){FILE*f=fopen(\"" + marker + "\",\"w\");" +
            "if(f){fputs(\"ran\\n\",f);fclose(f);}return 0;}\n");
        using (var gcc = Process.Start(new ProcessStartInfo("gcc") {
            ArgumentList = { "-o", program, source }, UseShellExecute = false })!)
            Assert.Equal(0, gcc.WaitForExit(60_000) ? gcc.ExitCode : -1);
        var bytes = File.ReadAllBytes(program);
        bytes[8] = 0x41; bytes[9] = 0x49; bytes[10] = 0x02;
        File.WriteAllBytes(program, bytes);
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var file = Gio.FileHelper.NewForPath(program);
        using var info = file.QueryInfo(
            "standard::content-type,standard::type,access::can-execute", Gio.FileQueryInfoFlags.None, null);
        Assert.Equal("application/vnd.appimage", info.GetContentType());
        Assert.True(FileApps.IsExecutableBinary(info));

        using var context = Gio.AppLaunchContext.New();
        FileApps.LaunchExecutable(file, context);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!File.Exists(marker) && DateTime.UtcNow < deadline)
            Thread.Sleep(50);
        Assert.True(File.Exists(marker), "The AppImage was not run.");
    }
}
