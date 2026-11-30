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
        var power = DashboardPower.Hit(layout, height, (x, y));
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

        var panel = dashboard.SettingsPanel(layout, shell.Settings);
        if ((!layout.Compact || dashboard.Page == DashboardPage.Settings) &&
            ((Dashboard.SettingsViewport(layout).Contains(x, y) && panel.Contains(x, y)) || shell.Settings.IsDraggingSlider))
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
            input.Close();
            shell.RunDashboardPowerAction(power);
        }
        else if (left && (dashboard.TrySelectTab(layout, x, y) || dashboard.PressCalendar(layout, x, y)))
        {
            return DashboardPressRoute.Dashboard;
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
        else if (left && dashboard.WeatherLinkAt(layout, x, y) is { } weatherLink)
        {
            input.Close();
            shell.Windows?.Launch(["xdg-open", weatherLink]);
        }
        else if (left && dashboard.UpdateAt(layout, x, y))
        {
            if (shell.Windows?.Launch(["gnome-software", "--refresh-updates"]) is null)
            {
                shell.Notifications.Show(default, "ATOMIC", "Could not open updates", "GNOME Software is unavailable.", 6000);
            }
            else
            {
                input.Close();
            }
        }
        else if (outsideWidgets)
        {
            input.Close();
        }

        return DashboardPressRoute.Dashboard;
    }

    public void Key(DashboardInputContext input, ushort key, bool shiftDown)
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
                else if (layout.Compact && dashboard.Page != DashboardPage.Settings
                    || !shell.Settings.HandleKey(key) || !shell.Settings.IsOpen)
                {
                    input.Close();
                }
                break;
            case InputConstants.KeyUp:
                dashboard.MoveSelection(layout, -layout.Columns);
                break;
            case InputConstants.KeyDown:
                dashboard.MoveSelection(layout, layout.Columns);
                break;
            case InputConstants.KeyLeft:
                dashboard.MoveSelection(layout, -1);
                break;
            case InputConstants.KeyRight:
                dashboard.MoveSelection(layout, 1);
                break;
            case InputConstants.KeyEnter when (!layout.Compact || dashboard.Page == DashboardPage.Applications) &&
                dashboard.SelectedApp is { } app:
                input.LaunchApp(app);
                break;
            case InputConstants.KeyTab when layout.Compact:
                var step = shiftDown ? DashboardLayout.TabCount - 1 : 1;
                dashboard.SelectPage((DashboardPage)(((int)dashboard.Page + step) % DashboardLayout.TabCount));
                break;
        }
    }

    private static bool ContainsWidget(DashboardLayout layout, int x, int y) =>
        layout.Applications.Contains(x, y) || layout.Tabs.Contains(x, y) ||
        (!layout.Compact && (layout.Weather.Contains(x, y) || layout.Calendar.Contains(x, y) ||
            layout.Notifications.Contains(x, y) || layout.Settings.Contains(x, y)));

    private static DashboardAppMenu AppMenu(DashboardInputContext input, int x, int y, DashboardApp app)
    {
        var column = input.Layout.Applications;
        var pinned = input.Shell.Pinned.Any(pin => pin.DesktopId == app.Id);
        var items = new List<DashboardMenuItem>
        {
            pinned ? new("On taskbar", null) : new("Add to taskbar", () => input.AddPin(app.Id)),
        };
        if (app.LauncherPath is { } path && SupportsUninstall(path))
        {
            items.Add(new("Uninstall…", () => Uninstall(input, app, path)));
        }
        var width = Math.Min(194, column.W - 12);
        var height = 43 * items.Count;
        var left = Math.Clamp(x, column.X + 6, column.X + column.W - width - 6);
        var top = Math.Clamp(y, column.Y + 6, column.Y + column.H - height - 6);
        return new(new(left, top, width, height), items);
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
