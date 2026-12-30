using Adw;
using Application = Adw.Application;
using ApplicationWindow = Adw.ApplicationWindow;
using HeaderBar = Adw.HeaderBar;

namespace Atomic.Updater;

internal sealed class UpdaterWindow
{
    public UpdaterWindow(Application app)
        : this(app, new FedoraFleet(FleetProcess.Run, SystemUpdates.RestartComputer), new DesktopModules(), FleetInventory.Default()) { }

    internal UpdaterWindow(Application app, IFleetBackend backend, IDesktopModules desktopModules, FleetInventory inventory)
    {
        Window = ApplicationWindow.New(app);
        Window.Title = "ATOMIC Updater";
        Window.SetDefaultSize(1280, 600);
        Window.SetSizeRequest(440, 420);
        var fleet = new FleetPage(Window, backend, desktopModules, inventory);
        Window.OnCloseRequest += (_, _) =>
        {
            if (fleet.Busy) return true;
            fleet.StopProbes();
            return false;
        };
        Window.OnMap += (_, _) => fleet.StartProbes();
        var toolbar = new ToolbarView { Content = fleet.Page };
        toolbar.AddTopBar(new HeaderBar());
        Window.Content = toolbar;
    }

    public ApplicationWindow Window { get; }
}
