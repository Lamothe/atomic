using System.ComponentModel;
using Atomic.Desktop.Input;

#if ATOMIC_DASHBOARD_WIDGETS
using Atomic.Desktop.Compositor;
namespace Atomic.Desktop.DashboardWidgets;
#else
namespace Atomic.Desktop.Compositor;
#endif

internal sealed partial class AppsWidget
{
    private static readonly string UninstallHelper = Path.Combine(AppContext.BaseDirectory, "atomic-uninstall.py");

    public DashboardPressRoute Press(DashboardInputContext input, int x, int y, int height, int button, Func<bool> overTaskbar)
    {
        var shell = input.Shell;
        var dashboard = shell.Dashboard;
        var layout = input.Layout;
        var left = button == InputConstants.ButtonLeft;
        var power = dashboard.ShowsPower(layout) ? DashboardPower.Hit(layout, height, (x, y)) : -1;
        var outsideWidgets = power < 0 && !ContainsWidget(layout, x, y);
        if (dashboard.Menu is { } menu)
        {
            dashboard.Menu = null;
            var row = menu.Hit(x, y);
            if (row >= 0 && left)
            {
                menu.Items[row].Activate?.Invoke();
            }
            else if (row < 0 && outsideWidgets)
            {
                input.Close();
            }
            return DashboardPressRoute.Dashboard;
        }

        var display = dashboard.DisplayPanel(layout);
        if ((!layout.Compact || dashboard.Page == DashboardPage.Display) && layout.Display.Contains(x, y) && display.Contains(x, y))
        {
            if (left) dashboard.PressDisplay(layout, display, x, y);
            return DashboardPressRoute.Dashboard;
        }

        var panel = dashboard.AudioPanel(layout, shell.Settings);
        if ((!layout.Compact || dashboard.Page == DashboardPage.Audio) &&
            ((layout.Audio.Contains(x, y) && panel.Contains(x, y)) || shell.Settings.IsDraggingSlider))
        {
            if (left)
            {
                shell.Settings.HandlePointer(x, y, panel, pressed: true);
                if (!shell.Settings.IsOpen)
                {
                    input.Close();
                }
            }
            return DashboardPressRoute.Settings;
        }

        if (overTaskbar())
        {
            return DashboardPressRoute.Taskbar;
        }
        if (left && power >= 0)
        {
            shell.RunDashboardPowerAction(power);
        }
        else if (left && (dashboard.TrySelectTab(layout, x, y) || dashboard.PressCalendar(layout, x, y)))
        {
            return DashboardPressRoute.Dashboard;
        }
        else if (left && dashboard.Searching && (!layout.Compact || dashboard.Page == DashboardPage.Applications) &&
            layout.ClearSearchButton.Contains(x, y))
        {
            dashboard.ClearSearch();
        }
        else if (dashboard.AppSectionAt(layout, x, y) is { } section &&
            (button == InputConstants.ButtonRight || (left && DashboardAppGrid.HeadingMenuButton(section.Bounds).Contains(x, y))))
        {
            var name = section.Section;
            var sections = dashboard.AppSections;
            var index = Array.FindIndex(sections.ToArray(), item => item.Name == name);
            dashboard.Menu = MenuAt(layout, x, y,
            [
                new("Move up", index > 0 ? () => ChangeSections(input, () => dashboard.MoveAppSection(name, -1)) : null),
                new("Move down", index >= 0 && index < sections.Count - 1
                    ? () => ChangeSections(input, () => dashboard.MoveAppSection(name, 1)) : null),
                new("Rename section", () => _ = PromptSectionName(input, name, newName => dashboard.RenameAppSection(name, newName))),
                new("Remove section", () => ChangeSections(input, () => dashboard.RemoveAppSection(name))),
            ]);
        }
        else if (dashboard.AppAt(layout, x, y) is { } app)
        {
            if (button == InputConstants.ButtonRight)
            {
                dashboard.Menu = AppMenu(input, x, y, app);
            }
            else if (left)
            {
                input.LaunchApp(app);
            }
        }
        else if (left && dashboard.WeatherLocationButtonAt(layout, x, y))
        {
            _ = WeatherLocationPicker.EditAsync(input);
        }
        else if (left && dashboard.WeatherLinkAt(layout, x, y) is { } weatherLink)
        {
            input.Close();
            shell.Windows?.Launch(["xdg-open", weatherLink]);
        }
        else if (outsideWidgets)
        {
            input.Close();
        }

        return DashboardPressRoute.Dashboard;
    }

    public void Key(DashboardInputContext input, ushort key, bool shiftDown, bool textAllowed = true)
    {
        var shell = input.Shell;
        var dashboard = shell.Dashboard;
        var layout = input.Layout;
        switch (key)
        {
            case InputConstants.KeyEsc:
                if (dashboard.MenuOpen)
                {
                    dashboard.Menu = null;
                }
                else if (dashboard.Searching && (!layout.Compact || dashboard.Page == DashboardPage.Applications))
                {
                    dashboard.ClearSearch();
                }
                else if (dashboard.BackFromDisplay(layout))
                {
                    // Back up to the display controls instead of closing the dashboard.
                }
                else if (layout.Compact && dashboard.Page != DashboardPage.Audio
                    || !shell.Settings.HandleKey(key) || !shell.Settings.IsOpen)
                {
                    input.Close();
                }
                break;
            case InputConstants.KeyUp:
                dashboard.MoveSelection(layout, 0, -1);
                break;
            case InputConstants.KeyDown:
                dashboard.MoveSelection(layout, 0, 1);
                break;
            case InputConstants.KeyLeft:
                dashboard.MoveSelection(layout, -1, 0);
                break;
            case InputConstants.KeyRight:
                dashboard.MoveSelection(layout, 1, 0);
                break;
            case InputConstants.KeyBackspace when textAllowed && (!layout.Compact || dashboard.Page == DashboardPage.Applications):
                dashboard.BackspaceSearch();
                break;
            case InputConstants.KeyEnter or InputConstants.KeyPadEnter when textAllowed && (!layout.Compact || dashboard.Page == DashboardPage.Applications) &&
                !dashboard.MenuOpen && dashboard.SelectedApp(layout) is { } app:
                input.LaunchApp(app);
                break;
            case InputConstants.KeyEnter or InputConstants.KeyPadEnter when textAllowed && layout.Compact &&
                dashboard.Page == DashboardPage.Weather:
                _ = WeatherLocationPicker.EditAsync(input);
                break;
            case InputConstants.KeyTab when layout.Compact:
                var step = shiftDown ? DashboardLayout.TabCount - 1 : 1;
                dashboard.SelectPage((DashboardPage)(((int)dashboard.Page + step) % DashboardLayout.TabCount));
                break;
            default:
                if (textAllowed && UsKeyText.Map(key, shiftDown) is { } character)
                {
                    dashboard.AppendSearch(character);
                }
                break;
        }
    }

    private static bool ContainsWidget(DashboardLayout layout, int x, int y) =>
        layout.Applications.Contains(x, y) || layout.Tabs.Contains(x, y) ||
        (!layout.Compact && (layout.Weather.Contains(x, y) || layout.Calendar.Contains(x, y) ||
            layout.Audio.Contains(x, y) || layout.Display.Contains(x, y)));

    private static DashboardAppMenu AppMenu(DashboardInputContext input, int x, int y, DashboardApp app)
    {
        var dashboard = input.Shell.Dashboard;
        var pinned = input.Shell.Pinned.Any(pin => pin.DesktopId == app.Id);
        var current = dashboard.AppSections.FirstOrDefault(section => section.AppIds.Contains(app.Id));
        var items = new List<DashboardMenuItem>
        {
            app.IsKeyboard || pinned ? new("On taskbar", null) : new("Add to taskbar", () => input.AddPin(app.Id)),
            new(current is null ? "Add to section" : "Move to section",
                () => dashboard.Menu = SectionPicker(input, x, y, app, current?.Name)),
        };
        if (current is not null)
        {
            items.Add(new("Remove from section", () => ChangeSections(input, () => dashboard.MoveAppToSection(app.Id, null))));
        }
        if (app.LauncherPath is { } path && SupportsUninstall(path))
        {
            items.Add(new("Uninstall…", () => Uninstall(input, app, path)));
        }
        return MenuAt(input.Layout, x, y, items);
    }

    private static DashboardAppMenu SectionPicker(DashboardInputContext input, int x, int y, DashboardApp app,
        string? current, int page = 0)
    {
        var dashboard = input.Shell.Dashboard;
        var choices = dashboard.AppSections.Where(section => section.Name != current).ToArray();
        var pageSize = Math.Max(1, (input.Layout.Applications.H - 12) / 43 - 3);
        page = Math.Clamp(page, 0, Math.Max(0, (choices.Length - 1) / pageSize));
        var items = new List<DashboardMenuItem>
        {
            new("New section…", () => _ = PromptSectionName(input, null, name => dashboard.MoveAppToSection(app.Id, name, create: true))),
        };
        foreach (var section in choices.Skip(page * pageSize).Take(pageSize))
        {
            items.Add(new(section.Name, () => ChangeSections(input, () => dashboard.MoveAppToSection(app.Id, section.Name))));
        }
        if (page > 0)
        {
            items.Add(new("Previous sections", () => dashboard.Menu = SectionPicker(input, x, y, app, current, page - 1)));
        }
        if ((page + 1) * pageSize < choices.Length)
        {
            items.Add(new("More sections", () => dashboard.Menu = SectionPicker(input, x, y, app, current, page + 1)));
        }
        return MenuAt(input.Layout, x, y, items);
    }

    private static DashboardAppMenu MenuAt(DashboardLayout layout, int x, int y, IReadOnlyList<DashboardMenuItem> items)
    {
        var column = layout.Applications;
        var width = Math.Min(248, column.W - 12);
        var height = Math.Min(43, (column.H - 12) / items.Count) * items.Count;
        var left = Math.Clamp(x, column.X + 6, column.X + column.W - width - 6);
        var top = Math.Clamp(y, column.Y + 6, column.Y + column.H - height - 6);
        return new(new(left, top, width, height), items);
    }

    private static async Task PromptSectionName(DashboardInputContext input, string? currentName, Action<string> save)
    {
        var shell = input.Shell;
        try
        {
            var display = shell.SocketName ?? throw new InvalidOperationException("The ATOMIC display is unavailable.");
            var nameLength = DashboardAppSections.MaximumNameLength.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string[] arguments = ["--section-name", nameLength];
            if (currentName is not null)
            {
                arguments = [.. arguments, currentName];
            }
            var result = await ShellDialog.Run(display, arguments, shell.Dashboard, readText: true);
            if (result.ExitCode == 0)
            {
                ChangeSections(input, () => save(result.Text));
            }
            else if (result.ExitCode != 2)
            {
                throw new InvalidOperationException("Could not open the section name dialog.");
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            var title = currentName is null ? "Could not create section" : "Could not rename section";
            shell.Notifications.Show(default, "ATOMIC", title, error.Message, 6000, showInDashboard: true);
        }
    }

    private static void ChangeSections(DashboardInputContext input, Action change)
    {
        try
        {
            change();
        }
        catch (Exception error) when (Dashboard.IsAppSectionError(error))
        {
            input.Shell.Notifications.Show(default, "ATOMIC", "Could not update app sections", error.Message, 6000, showInDashboard: true);
        }
    }

    private static bool SupportsUninstall(string path)
    {
        if (!File.Exists(UninstallHelper) || !File.Exists("/usr/bin/python3"))
        {
            return false;
        }
        var directory = Path.GetDirectoryName(path);
        return directory == "/usr/share/applications"
            ? File.Exists("/usr/bin/rpm") && File.Exists("/usr/share/dbus-1/system-services/org.rpm.dnf.v0.service")
            : directory?.EndsWith("/exports/share/applications", StringComparison.Ordinal) == true &&
                File.Exists("/usr/bin/flatpak");
    }

    private static void Uninstall(DashboardInputContext input, DashboardApp app, string path)
    {
        input.Close();
        var shell = input.Shell;
        if (shell.Windows?.Launch(["/usr/bin/python3", "-I", UninstallHelper, path, app.Name],
            shell.Dashboard.RefreshApps) is null)
        {
            shell.Notifications.Show(default, "ATOMIC", "Could not open uninstall dialog", app.Name, 6000);
        }
    }
}
