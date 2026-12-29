using Adw;
using Gtk;
using Tmds.DBus.Protocol;

namespace Atomic.Updater;

internal sealed class SystemUpdatePage
{
    private readonly ISystemUpdates backend;
    private readonly IDesktopModules desktopModules;
    private readonly Adw.ApplicationWindow window;
    private readonly Func<bool> canChange;
    private readonly StatusPage overview = new() { IconName = "software-update-available-symbolic" };
    private readonly PreferencesGroup packages = new() { Title = "Package updates", Visible = false };
    private readonly ExpanderRow lastUpdate = new() { Title = "Checking the last update…", UseMarkup = false, EnableExpansion = false };
    private readonly List<Widget> lastUpdateDetails = [];
    private readonly List<ExpanderRow> rows = [];
    private readonly Dictionary<string, Task<string>> notes = new(StringComparer.Ordinal);
    private int historyRequest;
    private readonly Label status = new() { Xalign = 0, Wrap = true, Hexpand = true, Selectable = true };
    private readonly Label spinner = new() { Label_ = "", Visible = false };
    private static readonly string[] BrailleFrames = ["\u280B", "\u2819", "\u2839", "\u2838", "\u283C", "\u2834", "\u2826", "\u2827"];
    private int _spinnerFrame;
    private int _progressPercent = -1;
    private readonly Button check = new() { IconName = "view-refresh-symbolic", TooltipText = "Check for System Updates" };
    private readonly Button updateButton = new() { Label = "Update", Visible = false };
    private readonly Button restartButton = new() { Label = "Update & Restart", Visible = false };
    private readonly Button reloadButton = new() { Label = "Reload modules", Visible = false };
    private readonly Label moduleNotice = new() { Xalign = 0, Wrap = true, Visible = false };
    private SystemUpdateState? state;
    private DesktopModuleState? moduleState;
    private int operationId;
    private bool loaded;
    private uint _activityTimer;
    private string _workingText = "";
    private int _activityDots;
    private bool restartRequested;

    public SystemUpdatePage(Adw.ApplicationWindow window, ISystemUpdates backend, IDesktopModules desktopModules, Func<bool> canChange)
    {
        this.window = window;
        this.backend = backend;
        this.desktopModules = desktopModules;
        this.canChange = canChange;
        overview.AddCssClass("compact");
        var content = Box.New(Orientation.Vertical, 18);
        content.MarginTop = content.MarginBottom = 20;
        content.MarginStart = content.MarginEnd = 26;
        content.Append(overview);
        content.Append(moduleNotice);
        var history = new PreferencesGroup { Title = "Last update" };
        history.Add(lastUpdate);
        content.Append(history);
        content.Append(packages);
        var scroll = new ScrolledWindow { HscrollbarPolicy = PolicyType.Never, Vexpand = true,
            Child = new Clamp { MaximumSize = 640, TighteningThreshold = 520, Child = content } };
        var footer = Box.New(Orientation.Horizontal, 12);
        footer.MarginTop = footer.MarginBottom = 14;
        footer.MarginStart = footer.MarginEnd = 20;
        updateButton.AddCssClass("suggested-action");
        updateButton.OnClicked += (_, _) => UpdatePackages();
        restartButton.OnClicked += (_, _) => UpdateAndRestartPackages();
        reloadButton.AddCssClass("suggested-action");
        reloadButton.OnClicked += (_, _) => ReloadModules();
        foreach (var widget in new Widget[] { spinner, status, updateButton, restartButton, reloadButton }) footer.Append(widget);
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

    public void Invalidate()
    {
        loaded = false;
        state = null;
        moduleState = null;
        notes.Clear();
        historyRequest++;
        Render();
    }

    public void UpdateActions()
    {
        check.Sensitive = !Busy && !restartRequested && canChange();
        updateButton.Visible = !restartRequested && state is { OtherOfflineUpdate: false, RestartRequired: false, Prepared: false, Scheduled: false } &&
            state.Packages.Any(p => !p.Blocked);
        updateButton.Sensitive = !Busy && canChange();
        restartButton.Visible = !restartRequested && state is { OtherOfflineUpdate: false } &&
            (state.Prepared || state.Scheduled || state.Packages.Any(p => !p.Blocked));
        restartButton.Sensitive = !Busy && canChange();
        if (updateButton.Visible) restartButton.RemoveCssClass("suggested-action");
        else restartButton.AddCssClass("suggested-action");
        reloadButton.Visible = !restartRequested && !updateButton.Visible && !restartButton.Visible && moduleState?.Pending.Any() == true;
        reloadButton.Sensitive = !Busy && canChange();
    }

    private void Check(bool refresh, Action<SystemUpdateState>? completed = null)
    {
        if (Busy || restartRequested || !canChange()) return;
        loaded = true;
        state = null;
        notes.Clear();
        Render();
        Run("Checking for Fedora updates…", "Couldn’t check for updates", progress => backend.Check(refresh, progress),
            completed: completed);
    }

    private void UpdatePackages()
    {
        if (Busy || restartRequested || !canChange() || !updateButton.Visible) return;
        if (state is not { } available) return;
        var ids = available.Packages.Where(p => !p.Blocked).Select(p => p.Id).ToArray();
        if (ids.Length == 0) return;
        Run("Installing updates…", "Couldn’t install updates", progress => backend.InstallLive(ids, progress), changing: true,
            reloadAfterInstall: true, downloadOperation: true);
    }

    private void UpdateAndRestartPackages()
    {
        if (Busy || restartRequested || !canChange() || !restartButton.Visible) return;
        if (state is { Prepared: true } or { Scheduled: true }) { RequestRestart(); return; }
        if (state is not { } available) return;
        var ids = available.Packages.Where(p => !p.Blocked).Select(p => p.Id).ToArray();
        if (ids.Length == 0) return;
        Run("Downloading updates…", "Couldn’t download updates", progress => backend.Download(ids, progress), changing: true,
            completed: result =>
            {
                if (result.Prepared) RequestRestart();
            }, downloadOperation: true);
    }

    private async void Run(string working, string failed, Func<Action<int>?, Task<SystemUpdateState>> operation, bool changing = false,
        Action<SystemUpdateState>? completed = null, bool reloadAfterInstall = false, bool downloadOperation = false)
    {
        if (Busy) return;
        SetBusy(true, changing);
        _workingText = working;
        _progressPercent = -1;
        var request = ++operationId;
        Action<int> onProgress = percent =>
        {
            GLib.Functions.IdleAdd(0, () =>
            {
                if (!Busy || request != operationId) return false;
                _progressPercent = percent;
                status.Label_ = $"{working.TrimEnd('.', '…')} {percent}%";
                return false;
            });
        };
        overview.Title = working;
        overview.Description = "";
        status.Label_ = working;
        var inspection = reloadAfterInstall ? null : CheckModules();
        var succeeded = false;
        var superseded = false;
        var feedback = "";
        try
        {
            state = await operation(onProgress);
            operationId++;
            if (reloadAfterInstall && state is { Prepared: false, Scheduled: false, OtherOfflineUpdate: false })
                feedback = await ReloadPendingModules(afterInstall: true);
            succeeded = true;
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            feedback = $"{failed}. {error.Message}";
            // A listed version can vanish (superseded release) between check
            // and install; refresh instead of leaving a dead-end failure.
            superseded = downloadOperation &&
                error.Message.Contains("download", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (inspection is not null) moduleState = await inspection;
            Render();
            if (!succeeded && state is null) overview.Title = failed;
            SetBusy(false);
            status.Label_ = feedback;
        }
        if (succeeded) completed?.Invoke(state!);
        if (superseded)
        {
            Check(refresh: true, completed: _ =>
                status.Label_ = "That update is no longer available — refreshed to the latest version.");
            return;
        }
        // Refresh the last-update row only once the main operation has
        // settled, so it never presents a final-looking answer mid-check.
        LoadLastUpdate();
    }

    private async Task<DesktopModuleState?> CheckModules()
    {
        try { return await desktopModules.Check(); }
        catch (Exception error) when (IsUpdateError(error))
        {
            // A non-ATOMIC session or an old compositor without the control command
            // must not prevent Fedora updates from being checked or installed.
            return null;
        }
    }

    private async void ReloadModules()
    {
        if (Busy || restartRequested || !canChange() || !reloadButton.Visible) return;
        SetBusy(true, changing: true);
        try { status.Label_ = await ReloadPendingModules(afterInstall: false); }
        finally
        {
            Render();
            SetBusy(false);
        }
    }

    private async Task<string> ReloadPendingModules(bool afterInstall)
    {
        _workingText = "Reloading desktop modules…";
        _progressPercent = -1;
        status.Label_ = _workingText;
        moduleState = await CheckModules();
        var pending = moduleState?.Pending.ToArray() ?? [];
        var reloaded = 0;
        var failures = new List<string>();
        foreach (var module in pending)
        {
            try
            {
                await desktopModules.Reload(module.Id);
                reloaded++;
            }
            catch (Exception error) when (IsUpdateError(error))
            {
                failures.Add($"{module.Name}: {error.Message}");
            }
        }
        if (pending.Length > 0) moduleState = await CheckModules();
        var result = reloaded switch
        {
            0 => afterInstall ? "Updates installed." : "No desktop modules were reloaded.",
            1 => "Reloaded 1 desktop module.",
            _ => $"Reloaded {reloaded} desktop modules.",
        };
        return failures.Count == 0 ? result : result + " Couldn’t reload " + string.Join("; ", failures);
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
                "Downloaded updates will install at the next restart."),
            { Prepared: true } => ("Updates ready to install",
                "Downloaded updates are ready. Choose Update &amp; Restart to install them now."),
            { Packages.Length: 0 } => ("Fedora is up to date", "No RPM package updates are available."),
            { RestartRequired: true } => ($"{state.Packages.Length} package {(state.Packages.Length == 1 ? "update" : "updates")} available",
                "Review the packages below, then choose Update &amp; Restart — save your work first."),
            _ => ($"{state.Packages.Length} package {(state.Packages.Length == 1 ? "update" : "updates")} available",
                "Review the packages below, then choose Update to install now, or Update &amp; Restart to install at the next restart — save your work first."),
        };
        moduleNotice.Label_ = moduleState?.Pending.Any() == true
            ? "New desktop modules are ready to reload without signing out." : "";
        moduleNotice.Visible = moduleNotice.Label_.Length > 0;
        foreach (var package in state?.Packages ?? [])
        {
            var isAtomic = package.Name == "atomic-desktop";
            var row = new ExpanderRow
            {
                Title = package.Name, Subtitle = PackageSubtitle(package, state), UseMarkup = false,
            };
            var label = DetailLabel("Loading update notes…");
            var details = Box.New(Orientation.Vertical, 0);
            row.AddRow(details);
            if (isAtomic)
            {
                var heading = DetailLabel("Update notes");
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
        lastUpdate.Title = "Checking the last update…";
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
                lastUpdate.Title = "No recorded update";
                lastUpdate.Subtitle = "No package update has been recorded on this computer yet.";
                return;
            }
            lastUpdate.Title = result.Succeeded ? "Last update installed" : "Last update failed";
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
                        Title = package.Name, Subtitle = PackageSubtitle(package, state), UseMarkup = false,
                    });
                lastUpdate.EnableExpansion = result.Packages.Length > 0;
            }
            else
            {
                AddLastUpdateDetail(DetailLabel(string.IsNullOrWhiteSpace(result.Error)
                    ? "No failure details were provided." : result.Error));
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

    private static string PackageSubtitle(SystemPackage package, SystemUpdateState? state)
    {
        var suffix = package.Blocked ? " · Blocked" : "";
        if (package.Name == "atomic-desktop" && state?.InstalledAtomicVersion is { Length: > 0 } installed &&
            installed != package.Version)
            return $"Installed {installed} · Available {package.Version} · {package.Architecture}{suffix}";
        return $"{package.Version} · {package.Architecture}{suffix}";
    }

    private static Label DetailLabel(string text) => new()
    {
        Label_ = text, Xalign = 0, Wrap = true, WrapMode = Pango.WrapMode.WordChar, Selectable = true,
        MarginStart = 14, MarginEnd = 14, MarginTop = 12, MarginBottom = 12,
    };

    internal void RefreshSpinner()
    {
        if (Busy) spinner.Label_ = BrailleFrames[_spinnerFrame % BrailleFrames.Length];
    }

    private void SetBusy(bool busy, bool changing = false)
    {
        Busy = busy;
        IsChanging = changing;
        spinner.Visible = busy;
        if (busy)
        {
            _spinnerFrame = 0;
            spinner.Label_ = BrailleFrames[0];
            _activityDots = 0;
            if (_activityTimer == 0)
            {
                _activityTimer = GLib.Functions.TimeoutAdd(0, 120, () =>
                {
                    _spinnerFrame++;
                    spinner.Label_ = BrailleFrames[_spinnerFrame % BrailleFrames.Length];
                    if (_progressPercent < 0)
                    {
                        if (_spinnerFrame % 5 == 0)
                        {
                            _activityDots = (_activityDots + 1) % 4;
                            status.Label_ = _workingText.TrimEnd('.', '…') + new string('.', _activityDots);
                        }
                    }
                    return true;
                });
            }
        }
        else
        {
            spinner.Label_ = "";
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
