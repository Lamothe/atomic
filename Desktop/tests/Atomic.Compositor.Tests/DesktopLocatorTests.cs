namespace Atomic.Desktop.Compositor.Tests;

/// <summary>
/// The XDG data-root search order: $XDG_DATA_HOME replaces ~/.local/share
/// as the user data root (the XDG spec says "if $XDG_DATA_HOME is either
/// not set or empty, a default equal to $HOME/.local/share should be used")
/// — it is never searched in addition to the default.
/// </summary>
public class DesktopLocatorTests
{
    [Fact]
    public void SavedDownloaderIdResolvesToItsCurrentLauncherWhenPresent()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Assert.Equal("swarm.desktop", DesktopLocator.PreferCurrentId("swarm.desktop", [directory.FullName]));
            File.WriteAllText(Path.Combine(directory.FullName, "atomic-downloader.desktop"),
                "[Desktop Entry]\nName=ATOMIC Downloader\nExec=atomic-downloader %U\n");
            Assert.Equal("atomic-downloader.desktop", DesktopLocator.PreferCurrentId("swarm.desktop", [directory.FullName]));
            File.WriteAllText(Path.Combine(directory.FullName, "atomic-videos.desktop"),
                "[Desktop Entry]\nName=ATOMIC Videos\nExec=atomic-videos %U\n");
            Assert.Equal("atomic-videos.desktop", DesktopLocator.PreferCurrentId("local.atomic.Netflix.desktop", [directory.FullName]));
            Assert.Equal("atomic-videos.desktop", DesktopLocator.PreferCurrentId("atomic-netflix.desktop", [directory.FullName]));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void SavedImageViewerIdResolvesToImagesWhenPresent()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            const string previous = "atomic-image-viewer.desktop";
            Assert.Equal(previous, DesktopLocator.PreferCurrentId(previous, [directory.FullName]));
            File.WriteAllText(Path.Combine(directory.FullName, "atomic-images.desktop"),
                "[Desktop Entry]\nName=Images\nExec=atomic-images %F\n");
            Assert.Equal("atomic-images.desktop", DesktopLocator.PreferCurrentId(previous, [directory.FullName]));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void XdgDataHome_ReplacesTheDefaultUserDataRoot()
    {
        var dataHome = Path.Combine(Path.GetTempPath(), $"atomic-data-home-{Guid.NewGuid():N}");
        var previous = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataHome);

            var roots = DesktopLocator.DefaultDataRoots();

            Assert.Equal(dataHome, roots[0]);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.DoesNotContain(Path.Combine(home, ".local", "share"), roots);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previous);
        }
    }

    [Fact]
    public void WithoutXdgDataHome_TheDefaultUserDataRootIsUsed()
    {
        var previous = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", null);

            var roots = DesktopLocator.DefaultDataRoots();
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            Assert.Contains(Path.Combine(home, ".local", "share"), roots);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previous);
        }
    }
}
