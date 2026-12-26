namespace Atomic.Desktop.Compositor.Tests;

public class FreeHandIconTests
{
    private static readonly string BundledIcon = Path.Combine(AppContext.BaseDirectory, "icons", "freehand.png");

    [Theory]
    [InlineData("freehand-desktop.desktop", "")]
    [InlineData("freehand-launcher.desktop", "")]
    [InlineData("com.microsoft.FreeHand.desktop", "")]
    [InlineData("appimagekit_abc-Freehand.desktop", "Freehand")]
    public void InstalledFreeHand_UsesTheBundledIconForTheAppGridAndPinnedLauncher(string id, string windowClass)
    {
        var apps = Directory.CreateTempSubdirectory("atomic-freehand-icons-");
        try
        {
            var desktop = Path.Combine(apps.FullName, id);
            var original = Path.Combine(AppContext.BaseDirectory, "Fixtures", "icon.png");
            File.WriteAllText(desktop, $"[Desktop Entry]\nName=Freehand\nExec=Freehand %U\nIcon={original}\nStartupWMClass={windowClass}\n");

            var app = Assert.Single(DashboardApp.Installed([apps.FullName]), app => !app.IsKeyboard);
            Assert.Equal(BundledIcon, app.Icon);
            Assert.Equal(desktop, app.LauncherPath);
            var pin = Assert.Single(PinnedApps.Resolve(30, [apps.FullName], [], [[id]]));
            Assert.Equal(BundledIcon, pin.IconPath);
            Assert.NotNull(pin.Icon);
        }
        finally
        {
            apps.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("Freehand")]
    [InlineData("freehand-desktop.desktop")]
    [InlineData("com.microsoft.freehand")]
    public void RunningFreeHand_UsesTheBundledIconEvenWithoutADesktopEntry(string appId)
    {
        Assert.Equal(BundledIcon, IconResolver.AppIcon(null, appId));
        var scene = new Scene();
        var taskbar = new TaskbarIcons([]);
        var actual = CompositorSessionTests.WaitFor(() => taskbar.Get(appId, 30, scene), icon => icon is not null);
        var expected = IconLoader.Load(BundledIcon, 30);
        Assert.NotNull(expected);
        Assert.Equal(expected.Pixels, actual!.Pixels);
    }

    [Fact]
    public void IconDoesNotCreateALauncherOrMatchAnotherAppByNameOrIcon()
    {
        Assert.All(DashboardApp.Installed([]), app => Assert.True(app.IsKeyboard));
        Assert.Empty(PinnedApps.Resolve(30, [], [], [["freehand-desktop.desktop"]]));
        var entry = new DesktopEntry("org.example.Freehand.desktop", "Freehand", "drawing-app", "freehand-desktop",
            "FreehandOther", false, false, "");
        Assert.Equal(entry.Icon, IconResolver.AppIcon(entry, "org.example.Freehand"));
    }
}
