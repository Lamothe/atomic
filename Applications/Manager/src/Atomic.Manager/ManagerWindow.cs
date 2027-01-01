using Adw;

namespace Atomic.Manager;

internal sealed class ManagerWindow
{
    public ManagerWindow(Application app)
        : this(app, new FedoraFleet(FleetProcess.Run, SystemUpdates.RestartComputer), new DesktopModules(), FleetInventory.Default()) { }

    internal ManagerWindow(Application app, IFleetBackend backend, IDesktopModules desktopModules, FleetInventory inventory)
    {
        Window = ApplicationWindow.New(app);
        Window.Title = "ATOMIC Manager";
        Window.Deletable = true;
        Window.SetDefaultSize(1070, 700);
        Window.SetSizeRequest(460, 420);
        var fleet = new FleetPage(Window, backend, desktopModules, inventory);
        Window.OnCloseRequest += (_, _) =>
        {
            if (fleet.Busy) return true;
            fleet.StopProbes();
            return false;
        };
        Window.OnMap += (_, _) => fleet.StartProbes();
        Window.Content = fleet.Page;
    }

    public ApplicationWindow Window { get; }
}
