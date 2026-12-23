using System.Runtime.Versioning;
using Xunit;

[assembly: SupportedOSPlatform("linux")]

namespace Atomic.Terminal.Tests;

public sealed class TerminalTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("atomic-terminal-test-");

    [Fact]
    public void ParsesRelativeDirectoriesAndPreservesCommandArguments()
    {
        var workingDirectory = folder.CreateSubdirectory("folder with spaces");
        var request = LaunchRequest.Parse(["--tab", "-d", workingDirectory.Name, "-T=Build log", "--",
            "printf", "%s", "--fullscreen", "one argument with spaces", ""], folder.FullName);
        Assert.True(request.Tab);
        Assert.Equal(workingDirectory.FullName, request.Directory);
        Assert.Equal("Build log", request.Title);
        Assert.False(request.Fullscreen);
        Assert.Equal(["printf", "%s", "--fullscreen", "one argument with spaces", ""], request.Command);
        Assert.False(request.CanRestore);
    }

    [Theory]
    [InlineData("--tab", "--new-window")]
    [InlineData("--maximize", "--fullscreen")]
    [InlineData("--working-directory")]
    [InlineData("--working-directory=")]
    [InlineData("--")]
    [InlineData("--tab=true")]
    public void RejectsInvalidLaunchArguments(params string[] args) =>
        Assert.Throws<ArgumentException>(() => LaunchRequest.Parse(args, folder.FullName));

    [Fact]
    public void ExplicitFolderDoesNotRestoreAnOldSession()
    {
        Assert.True(LaunchRequest.Parse([], folder.FullName).CanRestore);
        Assert.False(LaunchRequest.Parse(["--working-directory=" + folder.FullName], folder.FullName).CanRestore);
    }

    [Fact]
    public void RemembersOnlyShellTabStateAndFallsBackForDeletedDirectories()
    {
        var path = Path.Combine(folder.FullName, "state", "session.json");
        var store = new SessionStore(path);
        Assert.Null(store.Load());
        var existing = folder.CreateSubdirectory("existing");
        store.Save(new(820, 610, [new(existing.FullName, "Build"), new(Path.Combine(folder.FullName, "gone"), null)], 99));
        var state = Assert.IsType<SessionState>(store.Load());
        Assert.Equal(820, state.Width);
        Assert.Equal(610, state.Height);
        Assert.Equal(1, state.Selected);
        Assert.Equal(new TabState(existing.FullName, "Build"), state.Tabs[0]);
        Assert.Equal(SessionStore.Home, state.Tabs[1].Directory);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void IgnoresInvalidSessionState()
    {
        var path = Path.Combine(folder.FullName, "session.json");
        File.WriteAllText(path, "{this is not a session");
        Assert.Null(new SessionStore(path).Load());
    }

    public void Dispose() => folder.Delete(true);
}
