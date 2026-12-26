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
    private readonly PreferencesGroup packages = new() { Title = "Package updates", Visible = false };
    private readonly ExpanderRow lastUpdate = new() { UseMarkup = false, EnableExpansion = false };
    private readonly List<Widget> lastUpdateDetails = [];
    private readonly List<ExpanderRow> rows = [];
    private readonly Dictionary<string, Task<string>> notes = new(StringComparer.Ordinal);
    private int historyRequest;
    private readonly Label status = new() { Xalign = 0, Wrap = true, Hexpand = true, Selectable = true };
    private readonly Gtk.Spinner spinner = new() { Visible = false };
    private readonly Button check = new() { IconName = "view-refresh-symbolic", TooltipText = "Check for System Updates" };
    private readonly SplitButton updateActions = new()
    {
        Label = "Update", Direction = ArrowType.Up, DropdownTooltip = "More update options", Visible = false,
    };
    private readonly Gio.SimpleAction updateAction = Gio.SimpleAction.New("update", null);
    private SystemUpdateState? state;
    private bool loaded;
    private uint _activityTimer;
    private string _workingText = "";
    private int _activityDots;
    private bool restartRequested;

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
        var history = new PreferencesGroup { Title = "Last update" };
        history.Add(lastUpdate);
        content.Append(history);
        content.Append(packages);
        var scroll = new ScrolledWindow { HscrollbarPolicy = PolicyType.Never, Vexpand = true,
            Child = new Clamp { MaximumSize = 640, TighteningThreshold = 520, Child = content } };
        var footer = Box.New(Orientation.Horizontal, 12);
        footer.MarginTop = footer.MarginBottom = 14;
        footer.MarginStart = footer.MarginEnd = 20;
        updateAction.OnActivate += (_, _) => Update();
        var restartAction = Gio.SimpleAction.New("update-restart", null);
        restartAction.OnActivate += (_, _) => UpdateAndRestart();
        var actions = Gio.SimpleActionGroup.New();
        actions.AddAction(updateAction);
        actions.AddAction(restartAction);
        updateActions.InsertActionGroup("updater", actions);
        updateActions.ActionName = "updater.update";
        var restartMenu = Gio.Menu.New();
        restartMenu.Append("Update & Restart…", "updater.update-restart");
        updateActions.MenuModel = restartMenu;
        updateActions.AddCssClass("suggested-action");
        foreach (var widget in new Widget[] { spinner, status, updateActions }) footer.Append(widget);
        var root = Box.New(Orientation.Vertical, 0);
        foreach (var widget in new Widget[] { scroll, Separator.New(Orientation.Horizontal), footer }) root.Append(widget);
        Page = root;
        check.OnClicked += (_, _) => Check(refresh: true);
    }

    public Widget Page { get; }
    public Button CheckButton => check;
    public bool Busy { get; private set; }
    public bool IsChanging { get; private set; }
    public event Action? BusyChanged;

    public void EnsureLoaded()
    {
        // Opening the Updater always forces a recheck: cached PackageKit
        // metadata can miss newly published repositories for days.
        if (!loaded) Check(refresh: true);
    }

    public void UpdateActions()
    {
        check.Sensitive = !Busy && !restartRequested;
        updateActions.Visible = !restartRequested && state is { OtherOfflineUpdate: false } &&
            (state.Prepared || state.Packages.Any(p => !p.Blocked));
        updateActions.Sensitive = !Busy && canChange();
        updateAction.SetEnabled(state is not { Scheduled: true });
    }

    private void Check(bool refresh)
    {
        if (Busy || restartRequested) return;
        loaded = true;
        state = null;
        notes.Clear();
        Render();
        LoadLastUpdate();
        Run("Checking for Fedora updates…", "Couldn’t check for updates", () => backend.Check(refresh));
    }

    private void Update()
    {
        if (Busy || restartRequested || !canChange() || !updateActions.Visible) return;
        if (state is { Scheduled: true }) return;
        if (state is { Prepared: true })
        {
            Run("Scheduling updates for the next restart…", "Couldn’t schedule updates", () => backend.Schedule(), changing: true);
            return;
        }
        var ids = state?.Packages.Where(p => !p.Blocked).Select(p => p.Id).ToArray();
        if (ids is not { Length: > 0 }) return;
        Run("Downloading updates…", "Couldn’t download updates", async () =>
        {
            var downloaded = await backend.Download(ids);
            return downloaded.Prepared ? await backend.Schedule() : downloaded;
        }, changing: true);
    }

    private void UpdateAndRestart()
    {
        if (Busy || restartRequested || !canChange() || !updateActions.Visible) return;
        if (state is { Prepared: true }) { RequestRestart(); return; }
        var ids = state?.Packages.Where(p => !p.Blocked).Select(p => p.Id).ToArray();
        if (ids is not { Length: > 0 }) return;
        Run("Downloading updates…", "Couldn’t download updates", () => backend.Download(ids), changing: true,
            completed: result =>
            {
                if (result.Prepared) RequestRestart();
            });
    }

    private async void Run(string working, string failed, Func<Task<SystemUpdateState>> operation, bool changing = false,
        Action<SystemUpdateState>? completed = null)
    {
        if (Busy) return;
        SetBusy(true, changing);
        _workingText = working;
        overview.Title = working;
        overview.Description = "";
        status.Label_ = working;
        var succeeded = false;
        try
        {
            state = await operation();
            status.Label_ = "";
            Render();
            succeeded = true;
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            if (state is null) overview.Title = failed;
            status.Label_ = $"{failed}. {error.Message}";
        }
        finally { SetBusy(false); }
        if (succeeded) completed?.Invoke(state!);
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
                "The downloaded updates will install the next time you restart. Choose Update &amp; Restart from the drop-up to restart now."),
            { Prepared: true } => ("Updates ready to install",
                "The packages have been downloaded. Update will schedule them for the next restart, or choose Update &amp; Restart to restart now."),
            { Packages.Length: 0 } => ("Fedora is up to date", "No RPM package updates are available."),
            _ => ($"{state.Packages.Length} package {(state.Packages.Length == 1 ? "update" : "updates")} available",
                "Review the packages below. Update downloads them and schedules them for the next restart; Update &amp; Restart downloads them and restarts to install before sign-in — save your work first."),
        };
        foreach (var package in state?.Packages ?? [])
        {
            var isAtomic = package.Name == "atomic-desktop";
            var row = new ExpanderRow
            {
                Title = package.Name, Subtitle = PackageSubtitle(package), UseMarkup = false,
            };
            var label = DetailLabel("Loading update notes…");
            var details = Box.New(Orientation.Vertical, 0);
            row.AddRow(details);
            if (isAtomic)
            {
                var heading = DetailLabel("What’s new");
                heading.AddCssClass("heading");
                heading.MarginBottom = 0;
                details.Append(heading);
                label.MarginTop = 6;
            }
            details.Append(label);
            row.OnNotify += async (_, args) =>
            {
                if (args.Pspec.GetName() != "expanded" || !row.Expanded) return;
                if (!notes.TryGetValue(package.Id, out var task))
                    notes[package.Id] = task = LoadNotes(package.Id);
                label.Label_ = await task;
            };
            packages.Add(row);
            rows.Add(row);
        }
    }

    private async Task<string> LoadNotes(string packageId)
    {
        try
        {
            var detail = await backend.GetNotes(packageId);
            return detail?.Text is { Length: > 0 } text ? text : "No update notes were provided for this package.";
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            return $"Couldn’t load update notes. {error.Message}";
        }
    }

    private async void LoadLastUpdate()
    {
        var request = ++historyRequest;
        lastUpdate.Title = "Checking the last offline update…";
        lastUpdate.Subtitle = "";
        lastUpdate.Expanded = lastUpdate.EnableExpansion = false;
        foreach (var child in lastUpdateDetails) lastUpdate.Remove(child);
        lastUpdateDetails.Clear();
        try
        {
            var result = await backend.GetLastUpdate();
            if (request != historyRequest) return;
            if (result is null)
            {
                lastUpdate.Title = "No recorded offline update";
                return;
            }
            lastUpdate.Title = result.Succeeded ? "Offline update installed" : "Offline update failed";
            var summary = result.Succeeded ? result.Packages.Length switch
            {
                0 => "No installed packages were reported",
                1 => "1 package installed",
                var count => $"{count} packages installed",
            } : "See failure details";
            lastUpdate.Subtitle = result.CompletedAt is { } completed
                ? $"{completed.ToLocalTime():d MMM yyyy, HH:mm} · {summary}" : summary;
            if (result.Succeeded)
            {
                foreach (var package in result.Packages)
                    AddLastUpdateDetail(new ActionRow
                    {
                        Title = package.Name, Subtitle = PackageSubtitle(package), UseMarkup = false,
                    });
                lastUpdate.EnableExpansion = result.Packages.Length > 0;
            }
            else
            {
                AddLastUpdateDetail(DetailLabel(string.IsNullOrWhiteSpace(result.Error)
                    ? "PackageKit did not provide a reason." : result.Error));
                lastUpdate.EnableExpansion = true;
            }
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            if (request != historyRequest) return;
            lastUpdate.Title = "Couldn’t read the last offline update";
            AddLastUpdateDetail(DetailLabel(error.Message));
            lastUpdate.EnableExpansion = true;
        }
    }

    private void AddLastUpdateDetail(Widget widget)
    {
        widget = widget is ListBoxRow ? widget : new ListBoxRow { Child = widget, Activatable = false, Selectable = false };
        lastUpdate.AddRow(widget);
        lastUpdateDetails.Add(widget);
    }

    private static string PackageSubtitle(SystemPackage package) =>
        $"{package.Version} · {package.Architecture}" + (package.Blocked ? " · Blocked" : "");

    private static Label DetailLabel(string text) => new()
    {
        Label_ = text, Xalign = 0, Wrap = true, WrapMode = Pango.WrapMode.WordChar, Selectable = true,
        MarginStart = 14, MarginEnd = 14, MarginTop = 12, MarginBottom = 12,
    };

    internal void RefreshSpinner()
    {
        if (Busy) spinner.Start();
    }

    private void SetBusy(bool busy, bool changing = false)
    {
        Busy = busy;
        IsChanging = changing;
        spinner.Visible = busy;
        if (busy)
        {
            spinner.Start();
            _activityDots = 0;
            if (_activityTimer == 0)
            {
                _activityTimer = GLib.Functions.TimeoutAdd(0, 600, () =>
                {
                    _activityDots = (_activityDots + 1) % 4;
                    status.Label_ = _workingText.TrimEnd('.', '…') + new string('.', _activityDots);
                    return true;
                });
            }
        }
        else
        {
            spinner.Stop();
            if (_activityTimer != 0)
            {
                GLib.Source.Remove(_activityTimer);
                _activityTimer = 0;
            }
        }
        UpdateActions();
        BusyChanged?.Invoke();
    }

    private async void RequestRestart()
    {
        if (Busy || state is not { Prepared: true } || !canChange()) return;
        SetBusy(true, changing: true);
        _workingText = "Requesting restart…";
        status.Label_ = _workingText;
        try
        {
            await backend.RestartToInstall();
            restartRequested = true;
            status.Label_ = "Restart requested.";
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            status.Label_ = $"Couldn’t restart to install updates. {error.Message}";
        }
        finally { SetBusy(false, changing: restartRequested); }
    }

    private static bool IsUpdateError(Exception error) => error is DBusExceptionBase or IOException or TimeoutException
        or InvalidOperationException or System.Net.Sockets.SocketException or OperationCanceledException;
}
