using Atomic.Desktop.Drm;

namespace Atomic.Desktop.Compositor.Tests;

public class DashboardTests
{
    [Fact]
    public void GlassPanel_LiftsTheWallpaperWithAThinHighlight()
    {
        const int width = 120, height = 100;
        const uint backdrop = 0xFF404040;
        var pixels = Enumerable.Repeat(backdrop, width * height).ToArray();
        var panel = new Rect(20, 15, 80, 70);
        DashboardWidgetChrome.DrawGlass(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan()),
            width * 4, 1, panel, DamageRect.For(width, height));

        Assert.Equal(backdrop, pixels[15 * width + 20]);
        Assert.Equal(backdrop, pixels[50 * width + 19]);
        Assert.Equal(0xFF545454u, pixels[50 * width + 20]);
        Assert.Equal(0xFF4C4C4Cu, pixels[50 * width + 21]);
        Assert.Equal(0xFF4C4C4Cu, pixels[50 * width + 70]);
    }

    [Theory]
    [InlineData(1280, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void Layout_AppRowsFillTheHeightOfTheSidebar(int width, int height)
    {
        var layout = DashboardLayout.Create(width, height);
        Assert.False(layout.Compact);
        Assert.Equal(layout.Weather.Y, layout.Applications.Y);
        var power = DashboardPower.Button(layout, height, 2);
        var bottom = power.Y + power.H;
        Assert.Equal(bottom, layout.Applications.Y + layout.Applications.H);
        Assert.True(layout.Settings.Y + layout.Settings.H < power.Y);

        var last = layout.Tile(layout.PageSize - 1);
        Assert.InRange(bottom - (last.Y + last.H), 1, 24);
        Assert.Equal(layout.PageSize - 1, layout.TileAt(last.X + 1, last.Y + last.H - 1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Backdrop_BlursEvenlyToTheScreenEdges(int scale)
    {
        const int width = 320, height = 240;
        const uint dark = 0xFF404040, light = 0xFFC0C0C0;
        var wallpaper = Enumerable.Range(0, width * height).Select(index => index % 2 == 0 ? dark : light).ToArray();
        var pixels = new uint[wallpaper.Length];
        Background.SetWallpaper(wallpaper, width, height);
        try
        {
            var dashboard = new Dashboard();
            dashboard.DrawBackdrop(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan()),
                width, height, width * 4, scale, DamageRect.For(width, height));

            // Vertical stripes produce the same blurred row at every height,
            // including where a border or brighter inset used to be painted.
            for (var y = 1; y < height; y++)
            {
                Assert.True(pixels.AsSpan(0, width).SequenceEqual(pixels.AsSpan(y * width, width)));
            }
            Assert.InRange(pixels[0], 0xFF272727u, 0xFF727272u);
            Assert.InRange(pixels[width - 1], 0xFF272727u, 0xFF727272u);
            // The centre averages about 128 before dimming to 60% brightness.
            Assert.InRange(pixels[width / 2] & 0xFFu, 73u, 78u);
        }
        finally
        {
            Background.ClearWallpaper();
        }
    }

    [Fact]
    public void Reload_ReplacesOnlyTheSelectedWidgetAndKeepsTheDashboardOpen()
    {
        using var directory = new TempDirectories();
        var path = Path.Combine(directory.User, DashboardWidgetModules.AssemblyFile);
        File.Copy(Path.Combine(AppContext.BaseDirectory, DashboardWidgetModules.AssemblyFile), path);
        var shell = new Shell();
        var widgets = shell.Dashboard.Widgets;
        shell.ConfigureDashboardWidgets(path);
        var original = widgets.Active;
        var originalSettings = shell.Settings;
        var taskbar = shell.Taskbar;
        var layout = DashboardLayout.Create(1920, 1080);
        Assert.Equal(layout.Calendar.W, originalSettings.PanelRect(default, layout.Settings.W, layout.Settings.H).W);
        var card = shell.Dashboard.SettingsPanel(layout, originalSettings);
        Assert.Equal((layout.Calendar.X, layout.Calendar.W), (card.X, card.W));
        Assert.Equal(layout.Settings.Y, card.Y);
        Assert.All(DashboardWidgetModules.Entries, entry => Assert.True(original.Generation(entry.Page).Context?.IsCollectible));
        Assert.Equal(5, DashboardWidgetModules.Entries.Select(entry => original.Generation(entry.Page).Context).Distinct().Count());
        shell.Dashboard.Open(DashboardPage.Settings);
        shell.Settings.OpenModules();
        var controls = shell.Settings.Modules!;
        const int calendarRow = 2;
        Assert.Equal("Calendar", controls.Choices[calendarRow].Label);

        var panel = shell.Settings.PanelRect(new Rect(700, 540, 100, 40), 800, 600);
        var reload = ModulePicker.ReloadButton(panel, calendarRow);
        Assert.True(shell.Settings.HandlePointer(reload.X + 5, reload.Y + 5, panel, pressed: true));

        Assert.NotSame(original[DashboardPage.Calendar], widgets.Active[DashboardPage.Calendar]);
        Assert.Same(original[DashboardPage.Weather], widgets.Active[DashboardPage.Weather]);
        Assert.Same(originalSettings, shell.Settings);
        Assert.Same(taskbar, shell.Taskbar);
        Assert.True(shell.Dashboard.IsOpen);
        Assert.Equal(DashboardPage.Settings, shell.Dashboard.Page);
        Assert.True(shell.Settings.ModulesOpen);
        Assert.Equal("Same build reloaded", controls.Choices[calendarRow].ReadStatus().Result);

        shell.ReloadDashboardWidgets(DashboardPage.Settings);
        Assert.NotSame(originalSettings, shell.Settings);
        Assert.Same(controls, shell.Settings.Modules);
        Assert.True(shell.Settings.ModulesOpen);

        var active = widgets.Active;
        File.WriteAllText(path, "invalid dashboard assembly");
        Assert.Throws<InvalidOperationException>(() => shell.ReloadDashboardWidgets(null));
        Assert.Same(active, widgets.Active);
        Assert.Contains("Reload failed", shell.DescribeModules());
        widgets.Unload();
    }

    [Fact]
    public void UntintedGlass_SoftensEdgesWithoutDarkeningSolidColours()
    {
        const int width = 22, height = 14;
        var source = Enumerable.Range(0, width * height)
            .Select(index => index % width < width / 2 ? 0xFFFF8040u : 0xFF0040FFu).ToArray();
        var output = new uint[source.Length];
        var glass = new FrostedGlass(tinted: false);
        var area = new Rect(0, 0, width, height);
        glass.Prepare(System.Runtime.InteropServices.MemoryMarshal.AsBytes(source.AsSpan()),
            width, height, width * 4, 2, area.ToDamage(1));
        glass.Draw(System.Runtime.InteropServices.MemoryMarshal.AsBytes(output.AsSpan()), width * 4, area, 0, 1);

        Assert.Equal(source[width * 7 + 4], output[width * 7 + 4]);
        Assert.Equal(source[width * 7 + 17], output[width * 7 + 17]);
        Assert.NotEqual(source[width * 7 + 10], output[width * 7 + 10]);
        Assert.NotEqual(source[width * 7 + 11], output[width * 7 + 10]);
    }

    [Fact]
    public void Calendar_NavigatesAcrossYearsAndReturnsToThisMonth()
    {
        var calendar = new DashboardCalendar();
        var panel = new Rect(10, 30, 350, 232);
        var today = new DateOnly(2026, 1, 2);
        Assert.True(calendar.Click(panel, panel.X + 20, panel.Y + 20));
        Assert.Equal(new DateOnly(2025, 12, 1), calendar.Month(today));
        Assert.True(calendar.Click(panel, panel.X + 160, panel.Y + 20));
        Assert.Equal(new DateOnly(2026, 1, 1), calendar.Month(today));
    }

    [Fact]
    public void PendingUpdates_ParseCachedFedoraAndFlatpakResults()
    {
        var rpm = DashboardUpdates.ParseDnf("""
            {"Upgrades": [
              {"name":"pipewire-libs","arch":"x86_64","evr":"1.4.9"},
              {"name":"pipewire-libs","arch":"i686","evr":"1.4.9"}
            ]}
            """);
        Assert.Equal(["pipewire-libs"], rpm);
        Assert.Empty(DashboardUpdates.ParseDnf("{}"));
        Assert.Equal(["org.gimp.GIMP"], DashboardUpdates.ParseFlatpak("Application ID\norg.gimp.GIMP\n"));
    }

    [Fact]
    public void DisplayModes_PickTheRequestedRateAndKeepLegacySizePreferences()
    {
        var mode60 = default(DrmMode) with { HDisplay = 1920, VDisplay = 1080, VRefresh = 60 };
        var mode120 = mode60 with { VRefresh = 120 };
        var connector = new DrmConnector(1, 11, 2, 1, 600, 340, 0, [], [mode60, mode120]);
        var output = new DrmOutput(connector, 1, mode60);

        Assert.Equal([mode120, mode60], ResolutionPicker.Choices(output));
        Assert.Equal("1920 × 1080 · 120 Hz", ResolutionPicker.Label(mode120));
        Assert.Equal(mode120, ResolutionPicker.Select(output, ResolutionPicker.Preference(mode120)).Mode);
        Assert.Equal(mode60, ResolutionPicker.Select(output, "1920x1080").Mode);
    }

    [Fact]
    public void NotificationHistory_KeepsRecentMessagesAfterTheToastCloses()
    {
        var notifications = new NotificationStack();
        var key = notifications.Show(default, "Files", "Copy complete", "Two files", 5000);

        Assert.True(notifications.Close(key));
        Assert.Equal("Copy complete", Assert.Single(notifications.Recent()).Title);
    }

    [Fact]
    public void AppList_UsesTheFirstDesktopEntryAndHidesNonLaunchableApps()
    {
        using var directory = new TempDirectories();
        File.WriteAllText(Path.Combine(directory.User, "hidden.desktop"),
            "[Desktop Entry]\nName=Hidden\nHidden=true\n");
        File.WriteAllText(Path.Combine(directory.System, "hidden.desktop"),
            "[Desktop Entry]\nName=Hidden in user directory\nExec=hidden\n");
        File.WriteAllText(Path.Combine(directory.System, "broken.desktop"),
            "[Desktop Entry]\nName=Broken\n");
        File.WriteAllText(Path.Combine(directory.System, "reader.desktop"),
            "[Desktop Entry]\nName=Reader\nExec=reader %u\n");
        File.WriteAllText(Path.Combine(directory.User, "notes.desktop"),
            "[Desktop Entry]\nName=Notes\nExec=notes\nIcon=notes\n");

        var apps = DashboardApp.Installed([directory.User, directory.System]);

        Assert.Equal(["Notes", "Reader"], apps.Select(app => app.Name));
        Assert.Equal("notes", apps[0].Icon);
    }

    [Fact]
    public void Weather_ReadsLocalConditionsAndTodaysRange()
    {
        var location = DashboardWeather.ReadLocation("""{"name":"Test City","latitude":-35.17,"longitude":149.13}""");
        Assert.Equal(new WeatherLocation("Test City", -35.17, 149.13, "https://www.bom.gov.au/places/act/amaroo/forecast/"), location);
        Assert.Null(DashboardWeather.ReadLocation("""{"name":"Invalid","latitude":91,"longitude":149}"""));

        var forecast = DashboardWeather.ReadForecast("""
            {
              "current":{"temperature_2m":19.4,"apparent_temperature":17.8,"weather_code":80,"is_day":1},
              "daily":{"temperature_2m_max":[24.2],"temperature_2m_min":[13.1]}
            }
            """);
        Assert.Equal("Showers", forecast.Conditions);
        Assert.Equal("19°", WeatherForecast.Degrees(forecast.Temperature));
        Assert.Equal(24.2, forecast.High);
        Assert.Equal(13.1, forecast.Low);
    }

    private sealed class TempDirectories : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("atomic-dashboard-");
        internal string User => Directory.CreateDirectory(Path.Combine(_root.FullName, "user")).FullName;
        internal string System => Directory.CreateDirectory(Path.Combine(_root.FullName, "system")).FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }
}
