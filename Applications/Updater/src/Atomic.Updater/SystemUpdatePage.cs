using Adw;
using Gtk;
using Tmds.DBus.Protocol;

namespace Atomic.Updater;

internal sealed class SystemUpdatePage
{
    private readonly ISystemUpdates backend;
    private readonly Adw.ApplicationWindow window;
    private readonly Func<bool> canChange;
    private readonly StatusPage overview = new() { IconName = "software-update-available-symbolic" };
    private readonly PreferencesGroup packages = new() { Title = "Fedora packages", Visible = false };
    private readonly List<ActionRow> rows = [];
    private readonly Label status = new() { Xalign = 0, Wrap = true, Hexpand = true, Selectable = true };
    private readonly Gtk.Spinner spinner = new() { Visible = false };
    private readonly Button check = new() { IconName = "view-refresh-symbolic", TooltipText = "Check for System Updates" };
    private readonly Button download = new() { Label = "Download Updates", Visible = false };
    private readonly Button restart = new() { Label = "Restart to Install…", Visible = false };
    private SystemUpdateState? state;
    private bool loaded;
    private bool rebootRequested;

    public SystemUpdatePage(Adw.ApplicationWindow window, ISystemUpdates backend, Func<bool> canChange)
    {
        this.window = window;
        this.backend = backend;
        this.canChange = canChange;
        overview.AddCssClass("compact");
        var content = Box.New(Orientation.Vertical, 18);
        content.MarginTop = content.MarginBottom = 20;
        content.MarginStart = content.MarginEnd = 26;
        content.Append(overview);
        content.Append(packages);
        var scroll = new ScrolledWindow { HscrollbarPolicy = PolicyType.Never, Vexpand = true,
            Child = new Clamp { MaximumSize = 640, TighteningThreshold = 520, Child = content } };
        var footer = Box.New(Orientation.Horizontal, 12);
        footer.MarginTop = footer.MarginBottom = 14;
        footer.MarginStart = footer.MarginEnd = 20;
        foreach (var widget in new Widget[] { spinner, status, download, restart }) footer.Append(widget);
        var root = Box.New(Orientation.Vertical, 0);
        foreach (var widget in new Widget[] { scroll, Separator.New(Orientation.Horizontal), footer }) root.Append(widget);
        Page = root;
        download.AddCssClass("suggested-action");
        restart.AddCssClass("suggested-action");
        check.OnClicked += (_, _) => Check(refresh: true);
        download.OnClicked += (_, _) =>
        {
            var ids = state?.Packages.Where(p => !p.Blocked).Select(p => p.Id).ToArray();
            if (!canChange() || !download.Visible || ids is not { Length: > 0 }) return;
            Run("Downloading updates…", "Couldn’t download updates", () => backend.Download(ids), changing: true);
        };
        restart.OnClicked += (_, _) => ConfirmRestart();
    }

    public Widget Page { get; }
    public Button CheckButton => check;
    public bool Busy { get; private set; }
    public bool IsChanging { get; private set; }
    public event Action? BusyChanged;

    public void EnsureLoaded()
    {
        if (!loaded) Check(refresh: false);
    }

    public void UpdateActions()
    {
        check.Sensitive = !Busy && !rebootRequested;
        download.Visible = state is { Prepared: false, OtherOfflineUpdate: false } && state.Packages.Any(p => !p.Blocked);
        restart.Visible = state is { Prepared: true, OtherOfflineUpdate: false } && !rebootRequested;
        download.Sensitive = restart.Sensitive = !Busy && canChange();
    }

    private void Check(bool refresh)
    {
        if (Busy || rebootRequested) return;
        loaded = true;
        state = null;
        Render();
        Run("Checking for Fedora updates…", "Couldn’t check for updates", () => backend.Check(refresh));
    }

    private async void Run(string working, string failed, Func<Task<SystemUpdateState>> operation, bool changing = false)
    {
        if (Busy) return;
        SetBusy(true, changing);
        status.Label_ = working;
        try
        {
            state = await operation();
            status.Label_ = "";
            Render();
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            if (state is null) overview.Title = failed;
            status.Label_ = $"{failed}. {error.Message}";
        }
        finally { SetBusy(false); }
    }

    private void Render()
    {
        foreach (var row in rows) packages.Remove(row);
        rows.Clear();
        packages.Visible = state?.Packages.Length > 0;
        overview.IconName = state is { Packages.Length: 0, OtherOfflineUpdate: false } ? "object-select-symbolic"
            : "software-update-available-symbolic";
        (overview.Title, overview.Description) = state switch
        {
            null => ("Fedora system updates", "Check for updates to installed RPM packages."),
            { OtherOfflineUpdate: true } => ("Another offline update is scheduled",
                "Finish that update before preparing more Fedora updates."),
            { Scheduled: true } => ("Updates are scheduled",
                "The downloaded updates will install the next time you restart."),
            { Prepared: true } => ("Updates ready to install",
                "The packages have been downloaded. Choose Restart to Install when you’re ready."),
            { Packages.Length: 0 } => ("Fedora is up to date", "No RPM package updates are available."),
            _ => ($"{state.Packages.Length} package {(state.Packages.Length == 1 ? "update" : "updates")} available",
                "Review the packages below. Downloading them won’t install them or restart your computer."),
        };
        foreach (var package in state?.Packages ?? [])
        {
            var subtitle = $"{package.Version} · {package.Architecture}" + (package.Blocked ? " · Blocked" : "");
            var row = new ActionRow { Title = package.Name, Subtitle = subtitle, UseMarkup = false };
            packages.Add(row);
            rows.Add(row);
        }
    }

    private void SetBusy(bool busy, bool changing = false)
    {
        Busy = busy;
        IsChanging = changing;
        spinner.Visible = busy;
        if (busy) spinner.Start(); else spinner.Stop();
        UpdateActions();
        BusyChanged?.Invoke();
    }

    private void ConfirmRestart()
    {
        if (Busy || !restart.Visible || !canChange()) return;
        var dialog = Adw.AlertDialog.New("Restart to Install Updates?",
            "Save your work before restarting. Fedora will install the downloaded updates before you sign in again.");
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("restart", "Restart and Install");
        dialog.CloseResponse = dialog.DefaultResponse = "cancel";
        dialog.SetResponseAppearance("restart", ResponseAppearance.Destructive);
        dialog.OnResponse += (_, args) => { if (args.Response == "restart") RequestRestart(); };
        dialog.Present(window);
    }

    private async void RequestRestart()
    {
        if (Busy || !restart.Visible || !canChange()) return;
        SetBusy(true, changing: true);
        status.Label_ = "Requesting restart…";
        try
        {
            await backend.RestartToInstall();
            rebootRequested = true;
            status.Label_ = "Restart requested.";
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            status.Label_ = $"Couldn’t restart to install updates. {error.Message}";
        }
        finally { SetBusy(false, changing: rebootRequested); }
    }

    private static bool IsUpdateError(Exception error) => error is DBusExceptionBase or IOException or TimeoutException
        or InvalidOperationException or System.Net.Sockets.SocketException or OperationCanceledException;
}
