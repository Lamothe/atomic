using Atomic.Updater;
using Gtk;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

if (args.Contains("--check-fedora"))
{
    var backend = new SystemUpdates();
    var result = await backend.Check(refresh: args.Contains("--refresh"));
    Console.WriteLine($"PackageKit check: {result.Packages.Length} RPM updates; prepared: {result.Prepared}; scheduled: {result.Scheduled}.");
    var last = await backend.GetLastUpdate();
    Console.WriteLine(last is null ? "No offline update result recorded."
        : $"Last offline update: success={last.Succeeded}, packages={last.Packages.Length}, completed={last.CompletedAt}.");
    if (result.Packages.FirstOrDefault(p => p.Name == "atomic-desktop") is { } atomic)
    {
        var notes = await backend.GetNotes(atomic.Id);
        Assert(notes?.Text.Contains("Recent ATOMIC changes", StringComparison.Ordinal) == true,
            "ATOMIC has its published change list in PackageKit.");
        Console.WriteLine(notes!.Text);
    }
    return 0;
}

if (args.Contains("--check-modules"))
{
    var state = await new DesktopModules().Check();
    Console.WriteLine($"ATOMIC reported {state.Modules.Length} modules; pending reload: {state.Pending.Count()}; session superseded: {state.SessionSuperseded}.");
    return 0;
}

if (args.Length > 0 && args[0] == "--check-fleet")
    return await FleetTests.CheckReal(args[1..]);

await FleetTests.CheckBackend();
CheckModuleStatus();
CheckDnfHistory();
Adw.Module.Initialize();
var app = Adw.Application.New("atomic.updater.test", Gio.ApplicationFlags.NonUnique);
int exitCode = 1;
app.OnActivate += async (_, _) =>
{
    try
    {
        FleetTests.Inventory.Save("");
        var system = new FakeSystemUpdates();
        var updater = new UpdaterWindow(app, system, new FakeDesktopModules(), new FakeFleetBackend(), FleetTests.Inventory);
        var window = updater.Window;
        window.Present();

        // Opening the window forces a recheck so newly published packages show up.
        for (var tries = 0; system.Checks.Count == 0 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Checks.SequenceEqual([true]), "Opening forces a refresh check.");
        var package = Find<Adw.ExpanderRow>(window, r => r.Title == "example-app");
        Assert(package.Subtitle == "1.0-1.fc45 · x86_64", "Package name, version and architecture are visible.");
        Assert(system.NotesRequests.Count == 0, "Notes are requested only on expansion.");
        package.Expanded = true;
        Assert(Find<Label>(package, l => l.Label_ == "Fix <saving> & printing.\n\nFull changelog").UseMarkup == false,
            "Advisory and changelog display as plain text.");
        package.Expanded = false;
        package.Expanded = true;
        Assert(system.NotesRequests.SequenceEqual([FakeSystemUpdates.Example.Id]), "Reopening uses the cached notes.");
        package.Expanded = false;
        var atomic = Find<Adw.ExpanderRow>(window, r => r.Title == "atomic-desktop");
        atomic.Expanded = true;
        Find<Label>(atomic, l => l.Label_ == "Update notes");
        Find<Label>(atomic, l => l.Label_ == "No update notes were provided for this package.");
        atomic.Expanded = false;

        var completed = Find<Adw.ExpanderRow>(window, r => r.Title == "Last update installed");
        Assert(completed.Subtitle!.EndsWith(" · 1 package installed", StringComparison.Ordinal),
            "The past result shows the date and count, not the available update count.");
        completed.Expanded = true;
        Assert(Find<Adw.ActionRow>(completed, r => r.Title == "example-app").Subtitle == "0.9-1.fc45 · x86_64",
            "History shows the installed version rather than the offered version.");
        completed.Expanded = false;

        var systemCheck = Find<Button>(window, b => b.TooltipText == "Check for System Updates");
        var update = Find<Button>(window, b => b.Label == "Update & Restart");
        var liveUpdate = Find<Button>(window, b => b.Label == "Update");
        Assert(!liveUpdate.Visible, "Restart-required updates do not offer a live Update.");
        system.LastUpdate = new(false, [], DateTimeOffset.UtcNow, "Simulated transaction failure: <package> & details");
        await Click(systemCheck);
        Assert(system.Checks.SequenceEqual([true, true]), "Manual check refreshes repository metadata again.");
        var failed = Find<Adw.ExpanderRow>(window, r => r.Title == "Last update failed");
        failed.Expanded = true;
        Assert(Find<Label>(failed, l => l.Label_?.StartsWith("Simulated transaction failure:", StringComparison.Ordinal) == true).UseMarkup == false,
            "The recorded failure is labelled as a failure and its reason is displayed as plain text.");
        failed.Expanded = false;
        system.LastUpdate = null;
        await Click(systemCheck);
        Assert(!Find<Adw.ExpanderRow>(window, r => r.Title == "No recorded update").EnableExpansion,
            "A machine with no recorded result has an empty history state.");
        Assert(update.Visible && system.Restarts == 0, "Restart-required updates offer Update & Restart.");

        // A listed version superseded before install fails its download and
        // automatically refreshes, explaining instead of dead-ending.
        system.DownloadFails = true;
        await Click(update);
        for (var tries = 0; system.Checks.Count < 4 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Checks.Count == 4, "Download failure triggers an automatic recheck.");
        Assert(Find<Label>(window, l => l.Label_?.Contains("no longer available") == true).Label_ is not null,
            "The refresh explains that the listed update is no longer available.");
        system.DownloadFails = false;

        // Download, then straight to the restart request (fake fails first).
        await Click(update);
        Assert(system.Downloaded.SequenceEqual(["example-app;1.0-1.fc45;x86_64;updates"]), "Blocked packages are not downloaded.");
        for (var tries = 0; system.Restarts == 0 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Restarts == 1 && update.Visible,
            "Download goes straight to a restart request; failure leaves the button available.");

        await Click(update);
        for (var tries = 0; system.Restarts == 1 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Restarts == 2 && system.Downloaded.Length == 1, "Clicking again retries the restart without re-downloading.");

        system.RestartFails = false;
        await Click(update);
        for (var tries = 0; system.Restarts == 2 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Restarts == 3 && !update.Visible, "Successful restart request hides the action.");
        window.Close();
        await CheckDesktopReload(app);
        await CheckFleetPage(app);
        await CheckLongFleetTable(app);
        Console.WriteLine("Passed: Package notes, last update, live and offline updates, desktop module reloads, and automatic Fleet checks.");
        exitCode = 0;
    }
    catch (Exception error) { Console.Error.WriteLine(error); }
    finally { app.Quit(); }
};
app.RunWithSynchronizationContext(["Atomic.Updater.Tests"]);
return exitCode;

static void CheckDnfHistory()
{
    // The newest transaction removes a package, so it is not an update; the
    // upgrade before it is, and its replaced old version is not counted.
    var selected = SystemUpdates.SelectDnfTransaction("""
        [
          {"id": 3, "status": "Ok", "start_time": 300, "end_time": 310, "actions": ["Erase"]},
          {"id": 2, "status": "Ok", "start_time": 200, "end_time": 210, "actions": ["Upgrade"]},
          {"id": 1, "status": "Ok", "start_time": 100, "end_time": 110, "actions": ["Upgrade"]}
        ]
        """);
    Assert(selected is { Id: 2, Succeeded: true } && selected.Value.CompletedAt == DateTimeOffset.FromUnixTimeSeconds(210),
        "The latest installing DNF transaction is selected, skipping removals.");
    var packages = SystemUpdates.ParseDnfHistoryPackages("""
        [{"packages": [
          {"nevra": "atomic-desktop-0:202612282256.d83c857-1.fc45.x86_64", "action": "Upgrade", "repository": "atomic-desktop"},
          {"nevra": "atomic-desktop-0:202612282239.d487e7c-1.fc45.x86_64", "action": "Replaced", "repository": "@System"},
          {"nevra": "example-app-1.0-1.fc45.noarch", "action": "Install", "repository": "updates"}
        ]}]
        """);
    Assert(packages.Length == 2 && packages[0].Name == "atomic-desktop" &&
        packages[0].Version == "202612282256.d83c857-1.fc45" && packages[0].Architecture == "x86_64" &&
        packages[1].Name == "example-app" && packages[1].Architecture == "noarch",
        "Only installed package versions are listed, with any epoch stripped.");
    var failed = SystemUpdates.SelectDnfTransaction("""
        [{"id": 4, "status": "Error", "start_time": 400, "end_time": 410, "actions": ["Upgrade"]}]
        """);
    Assert(failed is { Id: 4, Succeeded: false } && failed.Value.Error.Contains("Error", StringComparison.Ordinal),
        "A failed DNF update is reported as a failure.");
}

static void CheckModuleStatus()
{
    var build = new string('a', 64);
    var oldBuild = new string('b', 64);
    var root = Directory.CreateTempSubdirectory("atomic-updater-modules-");
    try
    {
        var released = root.CreateSubdirectory("releases/new");
        released.CreateSubdirectory("session");
        Directory.CreateSymbolicLink(Path.Combine(root.FullName, "current"), "releases/new");
        var reply = $"""
            taskbar  Taskbar & Quick Settings
              active: {oldBuild}
              installed: {build}
              module file: {released.FullName}/session/modules/v7/Atomic.Taskbar.dll
            window-chrome  Window Chrome
              active: {build}
              installed: {build}
            dashboard-apps  App grid
              active: built-in
              installed: {build}
            dashboard-audio  Audio
              active: {oldBuild}
              installed: Could not find a part of the path '/example'.
            unknown-module  Unknown
              active: {oldBuild}
              installed: {build}
            """;
        var modules = DesktopModules.Parse(reply);
        Assert(modules.Length == 4, "Only supported module commands are accepted.");
        Assert(modules.Where(module => module.Pending).Select(module => module.Id).SequenceEqual(["taskbar", "dashboard-apps"]),
            "Installed and active builds are compared, including a built-in active build, but missing files aren’t reloadable.");
        Assert(!DesktopModules.SessionIsSuperseded(modules, root.FullName), "A session on the installed RPM can reload available files.");
        var superseded = reply.Replace("/releases/new/", "/releases/old/", StringComparison.Ordinal);
        Assert(DesktopModules.SessionIsSuperseded(DesktopModules.Parse(superseded), root.FullName),
            "A running session from a superseded RPM release is detected, without claiming a sign-in would finish an update.");
    }
    finally { root.Delete(recursive: true); }
}

static async Task CheckDesktopReload(Adw.Application app)
{
    var system = new FakeSystemUpdates { UpdatesAvailable = false, RestartRequiredOnCheck = false };
    var modules = new FakeDesktopModules();
    var window = new UpdaterWindow(app, system, modules, new FakeFleetBackend(), FleetTests.Inventory).Window;
    window.Present();
    var check = Find<Button>(window, b => b.TooltipText == "Check for System Updates");
    var reload = Find<Button>(window, b => b.Label == "Reload modules");
    Assert(!reload.Visible, "An up-to-date session does not offer module reload.");

    modules.State = new([FakeDesktopModules.Taskbar, FakeDesktopModules.Audio, FakeDesktopModules.Current]);
    modules.FailId = "taskbar";
    await Click(check);
    Assert(reload.Visible, "A module-only update is actionable without an RPM update.");
    await Click(reload);
    Assert(modules.Reloads.SequenceEqual(["taskbar", "dashboard-audio"]) && reload.Visible,
        "Only newer modules are reloaded. One failure does not prevent other reloads or a retry.");
    Find<Label>(window, l => l.Label_?.Contains("Taskbar: test failure", StringComparison.Ordinal) == true);
    modules.FailId = null;
    await Click(reload);
    Assert(modules.Reloads.SequenceEqual(["taskbar", "dashboard-audio", "taskbar"]) && !reload.Visible,
        "The retry reloads only the remaining module and hides the action once up to date.");
    Assert(system.Downloaded.Length == 0 && system.Restarts == 0, "A standalone reload does not install packages or restart.");

    system.UpdatesAvailable = true;
    await Click(check);
    var update = Find<Button>(window, b => b.Label == "Update");
    var restart = Find<Button>(window, b => b.Label == "Update & Restart");
    Assert(update.Visible && restart.Visible && !reload.Visible,
        "An available update offers both Update and Update & Restart, with live Update as the primary action.");
    // Update & Restart downloads for offline installation instead of installing live.
    var restartsBefore = system.Restarts;
    await Click(restart);
    for (var tries = 0; system.Restarts == restartsBefore && tries < 30; tries++) await Task.Delay(20);
    Assert(system.Restarts == restartsBefore + 1 && restart.Visible && !update.Visible && !system.LiveInstalled,
        "Update & Restart downloads then requests a restart; failure leaves the prepared updates ready to retry.");
    await Click(check);
    Assert(update.Visible && restart.Visible, "Re-checking restores both update actions.");
    var reloadsBeforeInstall = modules.Reloads.Count;
    system.OnLiveInstall = () => modules.State = new([FakeDesktopModules.Audio]);
    await Click(update);
    Assert(system.LiveInstalled && modules.Reloads.Count == reloadsBeforeInstall + 1 && modules.Reloads[^1] == "dashboard-audio",
        "Live Update checks module builds again after installing packages and reloads the newly available build.");

    system.UpdatesAvailable = false;
    modules.State = new([FakeDesktopModules.Taskbar], SessionSuperseded: true);
    await Click(check);
    Assert(!reload.Visible, "A superseded desktop session must not be offered a live reload.");
    Assert(!Walk(window).OfType<Label>().Any(l => l.Visible && l.Label_ == "Sign out and back in to finish updating ATOMIC Desktop."),
        "A superseded session makes no claim that signing in would finish an update.");
    window.Close();
}

static async Task CheckFleetPage(Adw.Application app)
{
    var slow = new TaskCompletionSource<FleetStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
    var backend = new FakeFleetBackend { InspectOverride = computer => computer.Host == "beta" ? slow.Task : null };
    backend.NeedsUpdates.Add("alpha");
    var system = new FakeSystemUpdates();
    FleetTests.Inventory.Save("alpha\nbeta\n");
    var updater = new UpdaterWindow(app, system, new FakeDesktopModules(), backend, FleetTests.Inventory);
    var window = updater.Window;
    Assert(backend.Calls.Count == 0, "Fleet checks start when the window opens, not when it is constructed.");
    window.Present();
    var table = Find<ColumnView>(window, table => table.GetMapped());
    var columns = table.GetColumns();
    Assert(Enumerable.Range(0, (int)columns.GetNItems()).Select(i => ((ColumnViewColumn)columns.GetObject((uint)i)!).Title)
        .SequenceEqual(["", "Computer", "Updates", "Connection", "IP address", "OS", "Access", "CPU", "GPU", "Memory", "Disk"]),
        "Fleet information is in an actual table with update status in its own prominent column.");
    Assert(!Walk(window).OfType<Button>().Any(button => button.Label is "Check status" or "Check updates"),
        "Fleet uses one refresh control instead of separate check buttons.");
    var refresh = Find<Button>(window, button => button.Label == "Refresh" && button.GetMapped());
    var local = Find<CheckButton>(table, b => b.TooltipText == $"Select {FleetComputer.Local.Host}");
    var alpha = Find<CheckButton>(table, b => b.TooltipText == "Select alpha");
    var beta = Find<CheckButton>(table, b => b.TooltipText == "Select beta");
    var update = Find<Button>(window, b => b.Label == "Update" && b.GetMapped());
    Assert(!update.Sensitive && !local.Active && !alpha.Active && !beta.Active,
        "Fleet opens automatically but selects no computers for actions.");
    Assert(backend.Calls.Order().SequenceEqual(new[] { "status:alpha", "status:beta", "check:alpha",
        $"status:{FleetComputer.Local.Host}", $"check:{FleetComputer.Local.Host}" }.Order()),
        "Opening checks status and RPM availability even while another computer is still connecting.");
    Assert(system.Checks.Count == 0, "The Fleet start does not redundantly refresh local PackageKit.");
    Assert(Find<Label>(table, l => l.Label_ == "Updates available").HasCssClass("warning") &&
        Find<Label>(table, l => l.Label_ == "Up to date").HasCssClass("success"),
        "Updates available and up to date are distinct, labelled states.");
    await Task.Delay(120); // Wait for GTK to apply styles and bind the first rows.
    var osLabel = Find<Label>(table, l => l.Label_ == "Fedora 45");
    var computerHeading = Find<Label>(table, label => label.Label_ == "Computer");
    computerHeading.GetLayout().GetPixelSize(out _, out var headingHeight);
    osLabel.GetLayout().GetPixelSize(out _, out var bodyHeight);
    Assert(headingHeight > bodyHeight, $"Column headings are larger than body text ({headingHeight} vs {bodyHeight}).");
    Assert(Walk(table).OfType<Label>().Count(l => l.Label_ == "Sudo missing") == 1,
        "Only the host missing passwordless sudo shows a warning; local restart uses desktop authorisation.");
    Assert(Walk(table).OfType<Label>().Any(version => version.Label_ == "test-version" &&
        version.GetParent() is Box software && Walk(software).OfType<Label>().Any(l => l.Label_ == "Updates available")),
        "The installed version is subtext in the Updates cell.");
    var frame = Find<ScrolledWindow>(window, scroll => scroll.HasCssClass("fleet-frame"));
    Assert(frame.GetParent() is Overlay { MarginStart: > 0 }, "The table is inset and framed.");
    await Task.Delay(100); // Allocations settle after the table rows bind.
    var adjustment = frame.GetVadjustment();
    Assert(frame.GetHeight() < window.GetHeight() / 2 && adjustment.Upper <= adjustment.PageSize,
        "A short table fits its rows without expanding its frame to fill the page.");
    Assert(!Walk(window).OfType<Button>().Any(button => button.Label is "Select remotes" or "Clear remotes"),
        "Bulk selection no longer uses the toolbar remotes buttons.");
    var header = Find<CheckButton>(window, checkbox => checkbox.TooltipText == "Select all computers (including this computer)");
    var picked = frame.GetParent()!.Pick(23, FleetTable.HeaderHeight / 2f, PickFlags.Default);
    Assert(header.GetMapped() && (picked == header || picked?.IsAncestor(header) == true),
        $"The selection column header is a pointer-accessible checkbox (picked {picked?.GetType().Name ?? "nothing"}).");
    Assert(header.Activate() && header.Active && !header.Inconsistent && alpha.Active && beta.Active && local.Active && !update.Sensitive,
        "The header selects every computer, including the management node, without triggering any operation.");
    Assert(header.Activate() && !header.Active && !header.Inconsistent && !alpha.Active && !beta.Active && !local.Active,
        "Toggling a fully selected table clears all rows.");
    alpha.Active = true;
    Assert(!header.Active && header.Inconsistent && update.Sensitive, "A subset is shown as mixed, and an unselected probing computer does not block it.");
    Assert(header.Activate() && header.Active && !header.Inconsistent && alpha.Active && beta.Active && local.Active,
        "Toggling a mixed selection selects all rows.");
    beta.Active = local.Active = false;
    slow.SetResult(new FleetStatus("Connectivity not confirmed", ["192.0.2.27"], false, Detail: "Connection timed out"));
    for (var tries = 0; !Walk(table).OfType<Label>().Any(l => l.Label_ == "Unreachable") && tries < 30; tries++)
        await Task.Delay(20);
    Find<Label>(table, l => l.Label_ == "Unreachable");
    Find<Label>(table, l => l.Label_ == "Not checked");
    Assert(!backend.Calls.Contains("check:beta"), "Unreachable hosts are not marked up to date and do not get another SSH attempt for RPMs.");
    Assert(!Walk(window).OfType<Button>().Any(b => b.TooltipText?.StartsWith("Details for ") == true), "No duplicated details dialog remains.");
    Find<Label>(table, l => l.Label_ == "90% /boot");
    var gpu = Find<Label>(table, l => l.Label_ == "25%");
    var meter = Find<ProgressBar>(gpu.GetParent()!, bar => bar.HasCssClass("fleet-meter"));
    Assert(meter.GetOrientation() == Orientation.Vertical && meter.Inverted && meter.Fraction == 0.25 &&
        meter.GetHeight() >= 24 && meter.GetWidth() <= 12 && gpu.GetWidth() > 0,
        $"The GPU meter fills upwards and fits beside its value ({meter.GetWidth()}×{meter.GetHeight()} pixels).");
    for (var tries = 0; !Walk(table).OfType<Label>().Any(l => l.Label_ == "35%") && tries < 65; tries++) await Task.Delay(100);
    Find<Label>(table, l => l.Label_ == "35%");
    Assert(backend.SampleCounts.Values.All(count => count > 1), "Repeated background samples update live CPU meters.");
    backend.Calls.Clear();
    await Click(update);
    var confirmation = window.GetVisibleDialog() as Adw.AlertDialog;
    Assert(confirmation?.Heading == "Update?", "Fleet mutations still require explicit confirmation.");
    await Click(Find<Button>(confirmation!, button => button.Label == "Update"));
    for (var tries = 0; !backend.Calls.Contains("check:alpha") && tries < 30; tries++) await Task.Delay(20);
    Assert(backend.Calls.SequenceEqual(["install:alpha", "status:alpha", "check:alpha"]) &&
        Walk(table).OfType<Label>().Count(l => l.Label_ == "Up to date") == 2,
        "Successful updates recheck automatically and change the update status without touching other computers.");
    backend.Calls.Clear();
    backend.AtomicVersions["alpha"] = "updated-outside-updater";
    backend.NeedsUpdates.Add(FleetComputer.Local.Host);
    await Click(refresh);
    Assert(backend.Calls.Order().SequenceEqual(new[] { "status:alpha", "status:beta", "check:alpha",
        $"status:{FleetComputer.Local.Host}", $"check:{FleetComputer.Local.Host}" }.Order()),
        "Refresh rechecks every computer, including unreachable hosts and the unselected management node, without changing any of them.");
    Find<Label>(table, label => label.Label_ == "updated-outside-updater");
    Find<Label>(table, label => label.Label_ == "Updates available");
    Assert(alpha.Active && !beta.Active && !local.Active, "Refreshing preserves the action selection.");
    window.Close();
}

static async Task CheckLongFleetTable(Adw.Application app)
{
    FleetTests.Inventory.Save(string.Join('\n', Enumerable.Range(1, 26).Select(i => $"test-host-{i:D2}")));
    var updater = new UpdaterWindow(app, new FakeSystemUpdates(), new FakeDesktopModules(), new FakeFleetBackend(), FleetTests.Inventory);
    var window = updater.Window;
    window.SetDefaultSize(840, 420);
    window.Present();
    var frame = Find<ScrolledWindow>(window, scroll => scroll.HasCssClass("fleet-frame"));
    var adjustment = frame.GetVadjustment();
    for (var tries = 0; (adjustment.PageSize <= 0 || adjustment.Upper <= adjustment.PageSize) && tries < 30; tries++)
        await Task.Delay(20);
    Assert(frame.GetHeight() > 0 && adjustment.Upper > adjustment.PageSize,
        "A long table scrolls instead of growing past the window.");
    Assert(Find<Button>(window, b => b.Label == "Update then restart").GetMapped(), "Fleet actions stay visible below a long table.");
    var header = Find<CheckButton>(window, checkbox => checkbox.TooltipText == "Select all computers (including this computer)");
    var horizontal = frame.GetHadjustment();
    Assert(horizontal.Upper - horizontal.PageSize > 80 && header.GetMapped(), "In a narrow window the checkbox starts over its visible column.");
    horizontal.Value = 80;
    Assert(!header.GetMapped(), "The checkbox scrolls away when its selection column is no longer visible.");
    horizontal.Value = 0;
    Assert(header.GetMapped(), "Scrolling back shows the selection header again.");
    window.Close();
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static T Find<T>(Widget widget, Func<T, bool> predicate) where T : Widget => Walk(widget).OfType<T>().First(predicate);

static IEnumerable<Widget> Walk(Widget widget)
{
    yield return widget;
    for (var child = widget.GetFirstChild(); child is not null; child = child.GetNextSibling())
        foreach (var node in Walk(child))
            yield return node;
}

static async Task Click(Button button)
{
    for (var tries = 0; !button.GetMapped() && tries < 30; tries++) await Task.Delay(20);
    Assert(button.GetMapped() && button.IsSensitive(), $"Button is not ready: {button.Label ?? button.TooltipText}.");
    Assert(button.Activate(), $"Could not activate {button.Label ?? button.TooltipText}.");
    await Task.Delay(350); // GTK animates keyboard activation before emitting "clicked".
}

internal sealed class FakeSystemUpdates : ISystemUpdates
{
    public static readonly SystemPackage Example = SystemPackage.Parse("example-app;1.0-1.fc45;x86_64;updates");
    public List<bool> Checks { get; } = [];
    public List<string> NotesRequests { get; } = [];
    public OfflineUpdateResult? LastUpdate { get; set; } = new(true,
        [SystemPackage.Parse("example-app;0.9-1.fc45;x86_64;updates")], DateTimeOffset.UtcNow, "");
    public string[] Downloaded { get; private set; } = [];
    public int Restarts { get; private set; }
    public int Schedules { get; private set; }
    public bool RestartFails { get; set; } = true;
    public bool DownloadFails { get; set; }

    public bool RestartRequiredOnCheck { get; set; } = true;
    public bool UpdatesAvailable { get; set; } = true;
    public Action? OnLiveInstall { get; set; }

    public Task<SystemUpdateState> Check(bool refresh, Action<int>? progress = null)
    {
        Checks.Add(refresh);
        progress?.Invoke(100);
        return Task.FromResult(new SystemUpdateState(UpdatesAvailable ? [
            Example, SystemPackage.Parse("atomic-desktop;1;noarch;atomic-desktop", blocked: true),
        ] : [], RestartRequired: RestartRequiredOnCheck, InstalledAtomicVersion: "0.9-1.fc45"));
    }

    public Task<SystemUpdateState> InstallLive(string[] packageIds, Action<int>? progress = null)
    {
        Downloaded = packageIds;
        if (DownloadFails) throw new IOException("Failed to download packages");
        LiveInstalled = true;
        OnLiveInstall?.Invoke();
        progress?.Invoke(100);
        return Task.FromResult(new SystemUpdateState([]));
    }

    public bool LiveInstalled { get; private set; }

    public Task<SystemUpdateNotes?> GetNotes(string packageId)
    {
        NotesRequests.Add(packageId);
        return Task.FromResult<SystemUpdateNotes?>(packageId == Example.Id
            ? new("Fix <saving> & printing.", "Full changelog") : null);
    }

    public Task<OfflineUpdateResult?> GetLastUpdate() => Task.FromResult(LastUpdate);

    public Task<SystemUpdateState> Download(string[] packageIds, Action<int>? progress = null)
    {
        Downloaded = packageIds;
        if (DownloadFails) throw new IOException("Failed to download packages");
        progress?.Invoke(50);
        return Task.FromResult(new SystemUpdateState([Example], Prepared: true));
    }

    public Task<SystemUpdateState> Schedule()
    {
        Schedules++;
        return Task.FromResult(new SystemUpdateState([Example], Prepared: true, Scheduled: true));
    }

    public Task RestartToInstall()
    {
        Restarts++;
        return RestartFails ? Task.FromException(new IOException("Simulated restart failure")) : Task.CompletedTask;
    }
}

internal sealed class FakeDesktopModules : IDesktopModules
{
    private static readonly string Old = new('a', 64);
    private static readonly string New = new('b', 64);
    public static readonly DesktopModule Taskbar = new("taskbar", "Taskbar", Old, New);
    public static readonly DesktopModule Audio = new("dashboard-audio", "Audio", Old, New);
    public static readonly DesktopModule Current = new("window-chrome", "Window Chrome", Old, Old);
    public DesktopModuleState State { get; set; } = new([Current]);
    public List<string> Reloads { get; } = [];
    public string? FailId { get; set; }

    public Task<DesktopModuleState> Check() => Task.FromResult(State);

    public Task Reload(string id)
    {
        Reloads.Add(id);
        if (FailId == id) return Task.FromException(new IOException("test failure"));
        State = State with
        {
            Modules = State.Modules.Select(module => module.Id == id ? module with { Active = module.Installed } : module).ToArray(),
        };
        return Task.CompletedTask;
    }
}
