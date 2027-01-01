using Adw;

namespace Atomic.Manager;

internal sealed class ManagerWindow
{
    private readonly FleetPage fleet;
    public ManagerWindow(Application app)
        : this(app, new FedoraFleet(FleetProcess.Run, SystemUpdates.RestartComputer, SystemUpdates.RestartComputerUnattended),
            new DesktopModules(), FleetInventory.Default(), keepRunning: true) { }

    internal ManagerWindow(Application app, IFleetBackend backend, IDesktopModules desktopModules, FleetInventory inventory, bool keepRunning = false)
    {
        Window = ApplicationWindow.New(app);
        Window.Title = "ATOMIC Manager";
        Window.Deletable = true;
        Window.SetDefaultSize(1070, 700);
        Window.SetSizeRequest(460, 420);
        fleet = new FleetPage(Window, backend, desktopModules, inventory);
        Window.OnCloseRequest += (_, _) =>
        {
            if (keepRunning)
            {
                Window.SetVisible(false);
                return true;
            }
            if (fleet.Busy) return true;
            fleet.StopProbes();
            return false;
        };
        Window.OnMap += (_, _) => fleet.RefreshOnShow();
        Window.Content = fleet.Page;
    }

    public ApplicationWindow Window { get; }
    public bool Busy => fleet.Busy;
    public Task RunNightly(Action<string> log) => fleet.RunNightly(log);
    public void Stop() => fleet.StopProbes();
}
