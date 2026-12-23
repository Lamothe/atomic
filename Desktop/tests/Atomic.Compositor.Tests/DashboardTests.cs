using Atomic.Desktop.Drm;
using Atomic.Desktop.Input;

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
    [InlineData(1536, 864)] // 1920 × 1080 at 125%.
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
        Assert.True(layout.Calendar.Y + layout.Calendar.H < layout.Display.Y);
        Assert.True(layout.Display.Y + layout.Display.H < layout.Audio.Y);
        Assert.True(layout.Audio.Y + layout.Audio.H < power.Y);

        var last = layout.Tile(layout.PageSize - 1);
        Assert.InRange(bottom - (last.Y + last.H), 1, 24);
        Assert.Equal(layout.PageSize - 1, layout.TileAt(last.X + 1, last.Y + last.H - 1));
    }

    [Theory]
    [InlineData(1, "Test")]
    [InlineData(2, "typing")]
    public void SearchTextInkIsVerticallyCentred(int scale, string query)
    {
        const int width = 960, height = 540;
        var rasterWidth = width * scale;
        var rasterHeight = height * scale;
        var stride = rasterWidth * 4;
        var frame = new byte[stride * rasterHeight];
        var shell = new Shell { Dashboard = new Dashboard(() => []) };
        var dashboard = shell.Dashboard;
        dashboard.Open();
        foreach (var letter in query) dashboard.AppendSearch(letter);
        dashboard.CaptureBackdrop(frame, rasterWidth, rasterHeight, stride, scale);
        dashboard.Draw(frame, rasterWidth, rasterHeight, stride, scale, DamageRect.For(rasterWidth, rasterHeight), shell.Settings, null);
        var box = dashboard.Layout(width, height).SearchBox.Scaled(scale);
        var inkRows = Enumerable.Range(box.Y, box.H).Where(row =>
            Enumerable.Range(box.X + 12 * scale, 100 * scale).Any(x => frame[row * stride + x * 4] >= 100)).ToArray();
        Assert.NotEmpty(inkRows);
        Assert.InRange(Math.Abs(inkRows[0] - box.Y - (box.Y + box.H - 1 - inkRows[^1])), 0, 2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Backdrop_BlursEvenlyToTheScreenEdges(int scale)
    {
        const int width = 320, height = 240;
        const uint dark = 0xFF404040, light = 0xFFC0C0C0;
        var source = Enumerable.Range(0, width * height).Select(index => index % 2 == 0 ? dark : light).ToArray();
        var pixels = new uint[source.Length];
        var dashboard = new Dashboard();
        dashboard.CaptureBackdrop(System.Runtime.InteropServices.MemoryMarshal.AsBytes(source.AsSpan()),
            width, height, width * 4, scale);
        dashboard.DrawBackdrop(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan()),
            width, height, width * 4, DamageRect.For(width, height));

        // Each row should have the same blur, even along the screen edges.
        for (var y = 1; y < height; y++)
        {
            Assert.True(pixels.AsSpan(0, width).SequenceEqual(pixels.AsSpan(y * width, width)));
        }
        Assert.InRange(pixels[0], 0xFF272727u, 0xFF727272u);
        Assert.InRange(pixels[width - 1], 0xFF272727u, 0xFF727272u);
        Assert.InRange(pixels[width / 2] & 0xFFu, 73u, 78u);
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
        Assert.Equal(layout.Calendar.W, originalSettings.PanelRect(default, layout.Audio.W, layout.Audio.H).W);
        var card = shell.Dashboard.AudioPanel(layout, originalSettings);
        Assert.Equal((layout.Calendar.X, layout.Calendar.W), (card.X, card.W));
        Assert.Equal(layout.Audio.Y, card.Y);
        Assert.All(DashboardWidgetModules.Entries, entry => Assert.True(original.Generation(entry.Page).Context?.IsCollectible));
        Assert.Equal(5, DashboardWidgetModules.Entries.Select(entry => original.Generation(entry.Page).Context).Distinct().Count());
        shell.Dashboard.Open(DashboardPage.Audio);
        shell.Settings.InDashboard = true;
        shell.Settings.Toggle();
        Assert.Equal(SettingsPanel.DashboardHeight, shell.Dashboard.AudioPanel(layout, shell.Settings).H);

        var result = shell.ReloadDashboardWidgets(DashboardPage.Calendar);

        Assert.StartsWith("Calendar reloaded", result);

        Assert.NotSame(original[DashboardPage.Calendar], widgets.Active[DashboardPage.Calendar]);
        Assert.Same(original[DashboardPage.Weather], widgets.Active[DashboardPage.Weather]);
        Assert.Same(originalSettings, shell.Settings);
        Assert.Same(taskbar, shell.Taskbar);
        Assert.True(shell.Dashboard.IsOpen);
        Assert.Equal(DashboardPage.Audio, shell.Dashboard.Page);
        Assert.True(shell.Settings.IsOpen);
        Assert.Contains("Same build reloaded", shell.DescribeModules());

        shell.ReloadDashboardWidgets(DashboardPage.Audio);
        Assert.NotSame(originalSettings, shell.Settings);
        Assert.True(shell.Settings.IsOpen);
        Assert.Equal(SettingsPanel.DashboardHeight, shell.Dashboard.AudioPanel(layout, shell.Settings).H);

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

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(640, 480)]
    public void DesktopScale_AlwaysOffersTheRequestedValuesAndSavesTheAppliedChoice(ushort width, ushort height)
    {
        using var directory = new TempDirectories();
        var path = Path.Combine(directory.User, "scale");
        var mode = default(DrmMode) with { HDisplay = width, VDisplay = height };
        var connector = new DrmConnector(1, 11, 2, 1, 500, 280, 0, [], [mode]);
        var output = new DrmOutput(connector, 1, mode);
        var picker = new DesktopScalePicker(output, path);
        Assert.Equal([100, 125, 150, 200, 300], DesktopScalePicker.Choices);
        Assert.Equal(100, picker.ActiveScale.Percent);

        OutputScale? requested = null;
        picker.RequestScale = scale => requested = scale;
        Choose(4);
        Assert.Equal(300, requested?.Percent); // Available even on a low-resolution display.
        Assert.Equal(100, picker.ActiveScale.Percent);
        Assert.False(File.Exists(path));      // Don't persist it until the render loop applies it.
        picker.Applied(requested!.Value);
        Assert.Equal("300%", picker.Summary);
        Assert.Equal("300", File.ReadAllText(path).Trim());
        Assert.Equal(300, new DesktopScalePicker(output, path).ActiveScale.Percent);
        var shortLayout = DashboardLayout.Create(width / 3, height / 3);
        Assert.True(shortLayout.TightDisplay);
        Assert.True(picker.Height <= shortLayout.Display.H);
        Choose(0);
        Assert.Equal(100, requested?.Percent);
        picker.Applied(requested!.Value);
        Assert.Equal(new OutputScale(100), new DesktopScalePicker(output, path).ActiveScale);

        File.WriteAllText(path, "3");
        Assert.Equal(300, new DesktopScalePicker(output, path).ActiveScale.Percent);
        File.WriteAllText(path, "invalid preference");
        Assert.Equal(100, new DesktopScalePicker(output, path).ActiveScale.Percent);

        void Choose(int index)
        {
            picker.IsOpen = true;
            var panel = new Rect(0, 0, 350, picker.Height);
            var item = picker.ChoiceBounds(panel, index);
            picker.Press(panel, item.X + item.W / 2, item.Y + item.H / 2);
            Assert.False(picker.IsOpen);
        }
    }

    [Theory]
    [InlineData(640, 360)]
    [InlineData(1280, 900)]
    [InlineData(1536, 864)] // 1920 × 1080 at 125%.
    [InlineData(1920, 1080)]
    public void DisplayAndAudioAreIndependentAndFitTheDashboard(int width, int height)
    {
        using var directory = new TempDirectories();
        var mode = default(DrmMode) with { HDisplay = (ushort)width, VDisplay = (ushort)height };
        var modes = Enumerable.Range(60, 9).Select(rate => mode with { VRefresh = (uint)rate }).ToArray();
        var connector = new DrmConnector(1, 11, 2, 1, 0, 0, 0, [], modes);
        var output = new DrmOutput(connector, 1, mode);
        var shell = new Shell();
        var dashboard = shell.Dashboard;
        var audio = Assert.IsType<SettingsPanel>(shell.Settings);
        var display = dashboard.Display;
        var scale = new DesktopScalePicker(output, Path.Combine(directory.User, "scale"));
        var resolution = new ResolutionPicker(output, DashboardLayout.Create(width, height).DisplayHeightLimit);
        display.Scale = scale;
        display.Resolution = resolution;
        audio.InDashboard = true;
        audio.Toggle();
        dashboard.Open();
        try
        {
            var layout = dashboard.Layout(width, height);
            var home = dashboard.DisplayPanel(layout);
            Assert.True(home.H <= layout.Display.H);
            var scaleRow = display.ChoiceRow(home, scale: true);
            if (layout.Compact)
            {
                Assert.True(layout.Tab(DashboardPage.Display).X < layout.Tab(DashboardPage.Audio).X);
                Assert.Equal(DashboardPressRoute.Dashboard, Click(scaleRow));
                Assert.False(scale.IsOpen); // An inactive tab can't open its own picker.
                Click(layout.Tab(DashboardPage.Display));
                Assert.Equal(DashboardPage.Display, dashboard.Page);
            }
            else
            {
                Assert.True(layout.Display.Y + layout.Display.H < layout.Audio.Y);
            }
            Assert.Equal(DashboardPressRoute.Dashboard, Click(scaleRow));
            Assert.True(scale.IsOpen);
            Assert.False(audio.IsDraggingSlider);
            var detailLayout = dashboard.Layout(width, height);
            var detail = dashboard.DisplayPanel(detailLayout);
            Assert.True(detail.H <= detailLayout.Display.H);
            if (!detailLayout.Compact)
            {
                Assert.True(detail.Y + detail.H < detailLayout.Audio.Y);
                var track = audio.MicrophoneTrackRect(dashboard.AudioPanel(detailLayout, audio));
                Assert.Equal(DashboardPressRoute.Settings, Click(track));
                Assert.True(audio.IsDraggingSlider);
                Assert.True(scale.IsOpen);
                audio.PointerReleased();
            }
            var input = dashboard.Widgets.Active.Input;
            input.Key(Context(), InputConstants.KeyEsc, shiftDown: false);
            Assert.False(scale.IsOpen);
            Assert.True(dashboard.IsOpen);
            Assert.True(audio.IsOpen);
            Assert.Equal(DashboardPressRoute.Dashboard, Click(display.ChoiceRow(home, scale: false)));
            Assert.True(resolution.IsOpen);

            if (layout.Compact)
            {
                Click(layout.Tab(DashboardPage.Audio));
                Assert.Equal(DashboardPage.Audio, dashboard.Page);
                Assert.False(resolution.IsOpen);
                var track = audio.MicrophoneTrackRect(dashboard.AudioPanel(layout, audio));
                Assert.Equal(DashboardPressRoute.Settings, Click(track));
                Assert.True(audio.IsDraggingSlider);
            }
        }
        finally
        {
            audio.Close();
            dashboard.Close();
        }

        DashboardInputContext Context() => new(shell, dashboard.Layout(width, height), dashboard.Close, _ => { }, _ => { });
        DashboardPressRoute Click(Rect rect) => dashboard.Widgets.Active.Input.Press(Context(), rect.X + rect.W / 2,
            rect.Y + rect.H / 2, height, InputConstants.ButtonLeft, () => false);
    }

    [Fact]
    public void AppSearch_RanksDisplayNamesBeforeLauncherIds()
    {
        DashboardApp[] apps =
        [
            new("local.cafe.desktop", "Barista", ""),
            new("app.manager.desktop", "Café Manager", ""),
            new("app.kiosk.desktop", "Kiosk for Café", ""),
            new("app.cafe.desktop", "Café", ""),
            new("app.reader.desktop", "Reader", ""),
        ];
        Assert.Equal([apps[3], apps[1], apps[2], apps[0]], DashboardApp.Search(apps, "CAFE"));
        Assert.Equal([apps[1]], DashboardApp.Search(apps, "manager cafe"));
        Assert.Empty(DashboardApp.Search(apps, "nonexistent"));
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

        Assert.Equal(["ATOMIC Keyboard", "Notes", "Reader"], apps.Select(app => app.Name));
        Assert.Equal("notes", apps[1].Icon);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(640, 340)]
    public void AppSections_AlignRowsAndKeepAppsReachableAcrossEmptySections(int width, int height)
    {
        var layout = DashboardLayout.Create(width, height);
        var editor = new DashboardApp("editor.desktop", "Editor", "");
        var player = new DashboardApp("player.desktop", "Player", "");
        var other = new DashboardApp("other.desktop", "Other", "");
        var grid = new DashboardAppGrid(layout, new([editor, other, player],
            [new("Work", [editor.Id]), new("Empty", []), new("Media", [player.Id])]));

        var heading = grid.Heading(0, 0)!.Value;
        var firstTile = grid.Tile(0, 0, 0);
        Assert.True(firstTile.Y >= heading.Bounds.Y + heading.Bounds.H);
        Assert.Equal(("Work", heading.Bounds), grid.HitSection(0, heading.Bounds.X + 1, heading.Bounds.Y + 1));
        Assert.Null(grid.HitApp(0, heading.Bounds.X + 1, heading.Bounds.Y + 1));
        Assert.Null(grid.HitApp(0, grid.Tile(0, 1, 0).X + 1, firstTile.Y + 1));

        var selection = grid.MoveSelection(0, 0, 0, 1);
        Assert.Equal(player, grid.AppAt(selection));
        Assert.Equal(selection, grid.MoveSelection(0, 0, 1, 0));
        var first = grid.Reveal(0, selection);
        Assert.Contains(2, grid.VisibleRows(first));
        var playerTile = grid.Tile(2, 0, first);
        Assert.Equal(firstTile.X, playerTile.X);
        Assert.Equal(player, grid.HitApp(first, playerTile.X + 1, playerTile.Y + 1)?.App);

        var last = grid.MaximumFirstRow;
        Assert.Contains(3, grid.VisibleRows(last));
        Assert.Equal("Other apps", grid.Heading(3, last)?.Title);
    }

    [Fact]
    public void AppSectionMenus_MoveAppsAndReturnThemToTheGridWhenTheSectionIsRemoved()
    {
        using var directory = new TempDirectories();
        var path = Path.Combine(directory.User, "app-sections.json");
        var editor = new DashboardApp("editor.desktop", "Editor", "");
        var photos = new DashboardApp("photos.desktop", "Photos", "");
        DashboardApp[] apps = [editor, photos];
        var dashboard = new Dashboard(() => apps, appSectionsPath: path);
        var shell = new Shell { Dashboard = dashboard };
        var layout = DashboardLayout.Create(1920, 1080);
        var input = new DashboardInputContext(shell, layout, dashboard.Close,
            _ => throw new InvalidOperationException("Unexpected taskbar pin"),
            _ => throw new InvalidOperationException("Unexpected app launch"));
        dashboard.MoveAppToSection(editor.Id, "Tools", create: true);
        dashboard.Open();
        var widget = dashboard.Widgets.Active.Input;

        Rect Tile(int row, int column) => new DashboardAppGrid(layout, new(apps, [.. dashboard.AppSections])).Tile(row, column, 0);
        void Click(Rect rect, int button = InputConstants.ButtonLeft) =>
            widget.Press(input, rect.X + 1, rect.Y + 1, 1080, button, () => false);
        void ClickMenuItem(string label)
        {
            var menu = Assert.IsType<DashboardAppMenu>(dashboard.Menu);
            var index = menu.Items.ToList().FindIndex(item => item.Label == label);
            Assert.True(index >= 0, $"Menu does not have '{label}'.");
            Click(menu.Row(index));
        }

        var otherTile = Tile(1, 0);
        CompositorSessionTests.WaitFor(() => dashboard.AppAt(layout, otherTile.X + 1, otherTile.Y + 1), app => app == photos);
        Click(otherTile, InputConstants.ButtonRight);
        ClickMenuItem("Add to section");
        Assert.Contains(dashboard.Menu!.Items, item => item.Label == "New section…");
        ClickMenuItem("Tools");
        Assert.Equal([editor.Id, photos.Id], Assert.Single(DashboardAppSections.Read(path)).AppIds);

        Click(Tile(0, 1), InputConstants.ButtonRight);
        Assert.Contains(dashboard.Menu!.Items, item => item.Label == "Move to section");
        ClickMenuItem("Remove from section");
        Assert.Equal([editor.Id], Assert.Single(DashboardAppSections.Read(path)).AppIds);

        var grid = new DashboardAppGrid(layout, new(apps, [.. dashboard.AppSections]));
        Click(DashboardAppGrid.HeadingMenuButton(grid.Heading(0, 0)!.Value.Bounds));
        Assert.Equal(["Move up", "Move down", "Rename section", "Remove section"], dashboard.Menu!.Items.Select(item => item.Label));
        Assert.All(dashboard.Menu.Items.Take(2), item => Assert.Null(item.Activate));
        ClickMenuItem("Remove section");
        Assert.True(dashboard.IsOpen);
        Assert.Empty(DashboardAppSections.Read(path));
        var firstTile = layout.Tile(0);
        Assert.Equal(editor, dashboard.AppAt(layout, firstTile.X + 1, firstTile.Y + 1));
    }

    [Fact]
    public void AppSections_RenamePersistsInPlaceAndRejectsOtherSectionNames()
    {
        using var directory = new TempDirectories();
        var path = Path.Combine(directory.User, "app-sections.json");
        var dashboard = new Dashboard(appSectionsPath: path);
        dashboard.MoveAppToSection("editor.desktop", "Tools", create: true);
        dashboard.MoveAppToSection("camera.desktop", "Media", create: true);

        Assert.Throws<InvalidDataException>(() => dashboard.RenameAppSection("Tools", " media "));
        Assert.Throws<InvalidDataException>(() => dashboard.RenameAppSection("Tools", "   "));
        Assert.Equal(["Tools", "Media"], DashboardAppSections.Read(path).Select(section => section.Name));

        dashboard.RenameAppSection("Tools", "  Work  ");
        dashboard.RenameAppSection("Work", "WORK");

        var sections = DashboardAppSections.Read(path);
        Assert.Equal(["WORK", "Media"], sections.Select(section => section.Name));
        Assert.Equal(["editor.desktop"], sections[0].AppIds);
        Assert.Equal(["camera.desktop"], sections[1].AppIds);
        Assert.Equal(["WORK", "Media"], dashboard.AppSections.Select(section => section.Name));
        dashboard.MoveAppSection("WORK", -1);
        Assert.Equal(["WORK", "Media"], DashboardAppSections.Read(path).Select(section => section.Name));
        dashboard.MoveAppSection("WORK", 1);
        Assert.Equal(["Media", "WORK"], DashboardAppSections.Read(path).Select(section => section.Name));
        Assert.Equal(["editor.desktop"], dashboard.AppSections[1].AppIds);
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

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{")]
    public async Task Weather_UsesAmarooWithoutAUsableSavedLocation(string? contents)
    {
        using var directory = new TempDirectories();
        var path = Path.Combine(directory.User, "dashboard-weather.json");
        if (contents is not null) File.WriteAllText(path, contents);
        var forecast = new WeatherForecast(20, 19, 25, 12, 0, true);
        var weather = new DashboardWeather(path, location =>
        {
            Assert.Equal(DashboardWeather.DefaultLocation, location);
            return Task.FromResult(forecast);
        });

        await weather.RefreshAsync();

        Assert.Equal(new WeatherView("Amaroo, Canberra, Australia", forecast, "", DashboardWeather.DefaultLocation.BomUrl), weather.View);
        Assert.Equal(contents, File.Exists(path) ? File.ReadAllText(path) : null);
    }

    [Fact]
    public async Task Weather_SavedLocationRefreshesImmediatelyAndSupersedesAnOlderRequest()
    {
        using var directory = new TempDirectories();
        var path = Path.Combine(directory.User, "dashboard-weather.json");
        File.WriteAllText(path, """{"name":"Sydney","latitude":-33.87,"longitude":151.21}""");
        var oldLocation = new WeatherLocation("Sydney", -33.87, 151.21);
        var newLocation = new WeatherLocation("Melbourne", -37.81, 144.96);
        var oldStarted = new TaskCompletionSource<WeatherLocation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldForecast = new TaskCompletionSource<WeatherForecast>(TaskCreationOptions.RunContinuationsAsynchronously);
        var forecast = new WeatherForecast(20, 19, 25, 12, 0, true);
        var weather = new DashboardWeather(path, location =>
        {
            if (location == newLocation) return Task.FromResult(forecast);
            oldStarted.SetResult(location);
            return oldForecast.Task;
        });
        var pending = weather.RefreshAsync();
        Assert.Equal(oldLocation, await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        await weather.SaveLocationAsync(newLocation);
        oldForecast.SetResult(forecast with { Temperature = 99 });
        await pending;

        Assert.Equal(newLocation, DashboardWeather.ReadLocation(File.ReadAllText(path)));
        Assert.Equal(new WeatherView(newLocation.Name, forecast, ""), weather.View);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(960, 540)]
    [InlineData(341, 256)]
    public void Weather_LocationButtonIsOnlyClickableWhenTheCardIsVisible(int width, int height)
    {
        var dashboard = new Dashboard(() => []);
        var layout = dashboard.Layout(width, height);
        var button = Dashboard.WeatherLocationButton(layout.Weather);
        var card = Dashboard.WeatherCard(layout.Weather);
        Assert.True(card.Contains(button.X, button.Y));
        Assert.True(card.Contains(button.X + button.W - 1, button.Y + button.H - 1));
        Assert.Equal(!layout.Compact, dashboard.WeatherLocationButtonAt(layout, button.X, button.Y));
        dashboard.SelectPage(DashboardPage.Weather);
        Assert.True(dashboard.WeatherLocationButtonAt(layout, button.X, button.Y));
        Assert.False(button.ToDamage(1).Intersects(Dashboard.WeatherLink(card, right: true).ToDamage(1)));
        Assert.Null(dashboard.WeatherLinkAt(layout, button.X, button.Y));
    }

    [Fact]
    public void Weather_PlaceSearchDistinguishesSameNamedSuburbsAndIgnoresInvalidCoordinates()
    {
        var places = WeatherLocationPicker.ReadPlaces("""
            {"results":[
                {"name":"Amaroo","latitude":-33.16,"longitude":148.93,"admin2":"Cabonne","admin1":"New South Wales","country":"Australia"},
                {"name":"Amaroo","latitude":-35.1696,"longitude":149.128,"admin1":"Australian Capital Territory","country":"Australia"},
                {"name":"Invalid","latitude":91,"longitude":150},
                {"name":"Invalid","latitude":"91","longitude":150}
            ]}
            """);
        Assert.Collection(places,
            place => Assert.Equal(new WeatherLocation("Amaroo, Cabonne, New South Wales, Australia", -33.16, 148.93), place),
            place => Assert.Equal(DashboardWeather.DefaultLocation with { Name = "Amaroo, Australian Capital Territory, Australia" }, place));
        Assert.Empty(WeatherLocationPicker.ReadPlaces("""{"generationtime_ms":0.1}"""));
    }

    private sealed class TempDirectories : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("atomic-dashboard-");
        internal string User => Directory.CreateDirectory(Path.Combine(_root.FullName, "user")).FullName;
        internal string System => Directory.CreateDirectory(Path.Combine(_root.FullName, "system")).FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }
}
