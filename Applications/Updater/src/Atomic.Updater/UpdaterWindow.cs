using Adw;
using Gtk;
using Application = Adw.Application;
using ApplicationWindow = Adw.ApplicationWindow;
using HeaderBar = Adw.HeaderBar;

namespace Atomic.Updater;

internal sealed class UpdaterWindow
{
    private readonly SystemUpdatePage system;
    private readonly Stack pages;

    public UpdaterWindow(Application app)
        : this(app, new SystemUpdates(), new DesktopModules(),
            new FedoraFleet(FleetProcess.Run, SystemUpdates.RestartComputer), FleetInventory.Default()) { }

    internal UpdaterWindow(Application app, ISystemUpdates systemUpdates, IDesktopModules desktopModules,
        IFleetBackend fleetBackend, FleetInventory inventory)
    {
        Window = ApplicationWindow.New(app);
        Window.Title = "ATOMIC Updater";
        Window.SetDefaultSize(680, 690);
        Window.SetSizeRequest(440, 420);
        FleetPage? fleet = null;
        system = new SystemUpdatePage(Window, systemUpdates, desktopModules,
            () => fleet is not { HoldsLocal: true } and not { LocalRestartRequested: true });
        fleet = new FleetPage(Window, fleetBackend, inventory, () => !system.Busy && !system.IsChanging);
        Window.OnCloseRequest += (_, _) =>
        {
            if (system.Busy || fleet.Busy) return true;
            fleet.StopProbes();
            return false;
        };

        pages = new Stack();
        pages.AddTitled(system.Page, "system", "This Computer");
        pages.AddTitled(fleet.Page, "fleet", "Fleet");
        if (fleet.HasRemotes)
        {
            Window.SetDefaultSize(1280, 600);
            ShowFleet();
        }
        var header = new HeaderBar { TitleWidget = new StackSwitcher { Stack = pages, Halign = Align.Center } };
        header.PackEnd(system.CheckButton);
        var toolbar = new ToolbarView { Content = pages };
        toolbar.AddTopBar(header);
        Window.Content = toolbar;
        void RefreshSystemPage()
        {
            system.CheckButton.Visible = pages.VisibleChildName == "system";
            if (system.CheckButton.Visible && Window.GetMapped()) system.EnsureLoaded();
        }
        pages.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "visible-child-name") RefreshSystemPage();
        };
        Window.OnMap += (_, _) =>
        {
            RefreshSystemPage();
            system.RefreshSpinner();
            fleet.StartProbes();
        };
        fleet.LocalUpdatesAttempted += system.Invalidate;
        fleet.StateChanged += () => { system.UpdateActions(); RefreshSystemPage(); };
        system.BusyChanged += fleet.UpdateActions;
        RefreshSystemPage();
    }

    public ApplicationWindow Window { get; }

    public void ShowSystem() => pages.VisibleChildName = "system";
    public void ShowFleet() => pages.VisibleChildName = "fleet";
}
