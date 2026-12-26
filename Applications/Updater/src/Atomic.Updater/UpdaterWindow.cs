using Adw;
using Gtk;
using Application = Adw.Application;
using ApplicationWindow = Adw.ApplicationWindow;
using HeaderBar = Adw.HeaderBar;

namespace Atomic.Updater;

/// <summary>
/// ATOMIC Updater is now a system updater only: it reviews and installs
/// Fedora/RPM updates (including the ATOMIC repositories) through
/// PackageKit. Building and installing the ATOMIC suite itself moved to
/// the signed atomic-desktop RPM (see packaging/vault-design.md).
/// </summary>
internal sealed class UpdaterWindow
{
    private readonly SystemUpdatePage system;

    public UpdaterWindow(Application app)
        : this(app, new SystemUpdates()) { }

    internal UpdaterWindow(Application app, ISystemUpdates systemUpdates)
    {
        Window = ApplicationWindow.New(app);
        Window.Title = "ATOMIC Updater";
        Window.SetDefaultSize(640, 640);
        Window.SetSizeRequest(440, 420);
        system = new SystemUpdatePage(Window, systemUpdates, static () => true);
        Window.OnMap += (_, _) => system.RefreshSpinner();
        Window.OnCloseRequest += (_, _) => system.Busy;

        var header = new HeaderBar();
        header.PackEnd(system.CheckButton);
        var toolbar = new ToolbarView { Content = system.Page };
        toolbar.AddTopBar(header);
        Window.Content = toolbar;
        system.EnsureLoaded();
    }

    public ApplicationWindow Window { get; }

    /// <summary>Compatibility for launchers that pass the legacy
    /// "system" argument: the system page is now the only page.</summary>
    public void ShowSystem() => system.EnsureLoaded();
}
