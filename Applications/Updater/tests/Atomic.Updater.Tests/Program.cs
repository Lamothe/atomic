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

if (args is ["--check-package-preview", var endpoint, var name])
    return await FleetTests.CheckRealPackagePreview(endpoint, name);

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
        await CheckLocalFleet(app);
        await CheckFleetPage(app);
        await CheckLongFleetTable(app);
        await CheckPackageWorkspace(app);
        Console.WriteLine("Passed: Fleet-only Updater, local module reloads, automatic checks, Fleet actions and package search and install preview.");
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

static async Task CheckLocalFleet(Adw.Application app)
{
    FleetTests.Inventory.Save("");
    var backend = new FakeFleetBackend();
    var modules = new FakeDesktopModules
    {
        State = new([FakeDesktopModules.Taskbar, FakeDesktopModules.Audio, FakeDesktopModules.Current]),
        FailId = "taskbar",
    };
    var window = new UpdaterWindow(app, backend, modules, FleetTests.Inventory).Window;
    window.Present();
    var table = Find<ColumnView>(window, widget => widget.GetMapped());
    Assert(!Walk(window).OfType<StackSwitcher>().Any(), "Even without enrolled remotes, Updater opens the Fleet table with no tab switcher.");
    var local = Find<CheckButton>(table, button => button.TooltipText == $"Select {FleetComputer.Local.Host}");
    Assert(!local.Active && backend.Calls.SequenceEqual([$"status:{FleetComputer.Local.Host}", $"check:{FleetComputer.Local.Host}"]),
        "The local row is included and checked automatically without being selected.");
    var reload = Find<Button>(window, button => button.Label == "Reload modules");
    Assert(reload.Visible, "Eligible local module updates appear when the local RPMs are up to date.");
    await Click(reload);
    Assert(modules.Reloads.SequenceEqual(["taskbar", "dashboard-audio"]) && reload.Visible,
        "A failed reload does not stop other modules and can be retried from Fleet.");
    modules.FailId = null;
    await Click(reload);
    Assert(modules.Reloads.SequenceEqual(["taskbar", "dashboard-audio", "taskbar"]) && !reload.Visible &&
        !backend.Calls.Any(call => call.StartsWith("install:") || call.StartsWith("restart:")),
        "Reload modules retries only the remaining module; it does not install or restart.");

    modules.State = new([FakeDesktopModules.Audio]);
    local.Active = true;
    await Click(Find<Button>(window, button => button.Label == "Update"));
    var confirmation = (Adw.AlertDialog)window.GetVisibleDialog()!;
    await Click(Find<Button>(confirmation, button => button.Label == "Update"));
    Assert(backend.Calls.Contains($"install:{FleetComputer.Local.Host}") && modules.Reloads[^1] == "dashboard-audio",
        "Updating this computer from Fleet retains automatic module reload for the running release.");

    var refresh = Find<Button>(window, button => button.Label == "Refresh");
    modules.State = new([FakeDesktopModules.Taskbar], SessionSuperseded: true);
    await Click(refresh);
    Assert(!reload.Visible, "Modules in a superseded compositor session cannot be reloaded.");

    backend.OfflinePrepared = true;
    await Click(refresh);
    Find<Label>(table, label => label.Label_ == "Restart to install");
    Assert(!reload.Visible, "Prepared offline updates remain actionable in the local row and take precedence over module reloads.");
    window.Close();
}

static async Task CheckFleetPage(Adw.Application app)
{
    var slow = new TaskCompletionSource<FleetStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
    var backend = new FakeFleetBackend { InspectOverride = computer => computer.Host == "beta" ? slow.Task : null };
    backend.PackagesByHost["alpha"] =
    [
        new(new("atomic-browser", "2-1.fc45", "x86_64", "atomic-desktop"), []),
        new(new("systemd", "1:258-4.fc45", "x86_64", "updates"), [new("systemd-old", "257-1.fc45", "x86_64", "fedora")]),
    ];
    FleetTests.Inventory.Save("alpha\nbeta\n");
    var updater = new UpdaterWindow(app, backend, new FakeDesktopModules(), FleetTests.Inventory);
    var window = updater.Window;
    Assert(backend.Calls.Count == 0, "Fleet checks start when the window opens, not when it is constructed.");
    window.Present();
    var table = Find<ColumnView>(window, table => table.GetMapped());
    var columns = table.GetColumns();
    Assert(Enumerable.Range(0, (int)columns.GetNItems()).Select(i => ((ColumnViewColumn)columns.GetObject((uint)i)!).Title)
        .SequenceEqual(["", "Computer", "Status", "OS", "CPU", "GPU", "Memory", "Disk"]),
        "Fleet information is in an actual table with one merged Status column.");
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
    Assert(!Walk(window).OfType<StackSwitcher>().Any(), "Fleet has no tab switcher when remotes are enrolled either.");
    Assert(Find<Label>(table, l => l.Label_ == "2 updates · 1 ATOMIC").HasCssClass("warning") &&
        Find<Label>(table, l => l.Label_ == "Up to date").HasCssClass("success"),
        "Updates available and up to date are distinct, labelled states.");
    await Task.Delay(120); // Wait for GTK to apply styles and bind the first rows.
    Assert(Walk(table).OfType<Label>().Any(l => l.Label_ == "192.0.2.15 \u2013 This computer" && l.HasCssClass("caption")) &&
        Walk(table).OfType<Label>().Count(l => l.Label_ == "192.0.2.15" && l.HasCssClass("caption")) >= 1,
        "The local computer shows its IP address and \u201cThis computer\u201d on one caption line; remotes show just the IP.");
    var osLabel = Find<Label>(table, l => l.Label_ == "Fedora 45");
    var computerHeading = Find<Label>(table, label => label.Label_ == "Computer");
    computerHeading.GetLayout().GetPixelSize(out _, out var headingHeight);
    osLabel.GetLayout().GetPixelSize(out _, out var bodyHeight);
    Assert(headingHeight <= bodyHeight && headingHeight * 4 >= bodyHeight * 3,
        $"Column headings stay close to body-text size ({headingHeight} vs {bodyHeight}).");
    Assert(!Walk(table).OfType<Label>().Any(l => l.Label_ is "Sudo missing" or "Unverified" or "Online" or "Local"),
        "There is no separate access or connection column: reachable computers show their update status, not their connection.");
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
    Assert(Walk(table).OfType<Label>().Count(l => l.Label_ == "Unreachable") == 1 &&
        !Walk(table).OfType<Label>().Any(l => l.Label_ == "Not checked"),
        "An unreachable computer reports the connection failure in its Status, not a separate not-checked state.");
    Assert(!backend.Calls.Contains("check:beta"), "Unreachable hosts are not marked up to date and do not get another SSH attempt for RPMs.");
    Assert(!Walk(window).OfType<Button>().Any(b => b.TooltipText?.StartsWith("Details for ") == true), "No duplicated details dialog remains.");
    var disk = Find<Label>(table, l => l.Label_ == "90%");
    var diskTooltip = disk.GetParent()?.TooltipText;
    Assert(diskTooltip?.StartsWith("/: 50% used", StringComparison.Ordinal) == true && diskTooltip.Contains("/var: 90% used"),
        "The disk cell shows only the fullest filesystem's percentage; mount points and capacities stay in the tooltip.");
    var gpu = Find<Label>(table, l => l.Label_ == "25%");
    var meter = Find<ProgressBar>(gpu.GetParent()!, bar => bar.HasCssClass("fleet-meter"));
    Assert(meter.GetOrientation() == Orientation.Vertical && meter.Inverted && meter.Fraction == 0.25 &&
        meter.GetHeight() >= 24 && meter.GetWidth() <= 12 && gpu.GetWidth() > 0,
        $"The GPU meter fills upwards and fits beside its value ({meter.GetWidth()}×{meter.GetHeight()} pixels).");
    for (var tries = 0; !Walk(table).OfType<Label>().Any(l => l.Label_ == "35%") && tries < 65; tries++) await Task.Delay(100);
    Find<Label>(table, l => l.Label_ == "35%");
    Assert(backend.SampleCounts.Values.All(count => count > 1), "Repeated background samples update live CPU meters.");
    backend.Calls.Clear();
    var nav = Find<Adw.NavigationView>(window, view => view.GetMapped());
    await Click(Find<Button>(table, button => button.TooltipText == "View 2 updates for alpha"));
    var packages = nav.GetVisiblePage();
    Assert(packages?.Title == "Packages" && !backend.Calls.Any(), "The count opens the pending list without starting a new check or installation.");
    Assert(Find<Adw.WindowTitle>(packages!, title => title.Title == "Packages").Subtitle == "alpha",
        "The package view clearly identifies the target computer.");
    Assert(Find<Adw.ActionRow>(packages!, row => row.Title == "atomic-browser").Subtitle == "2-1.fc45 · x86_64 · atomic-desktop" &&
        Find<Adw.ActionRow>(packages!, row => row.Title == "systemd").Subtitle!.Contains("Replaces: systemd-old.x86_64 257-1.fc45"),
        "The list shows each offered version and repository, with replacement information.");
    Assert(nav.Pop(), "The Packages page can return to Fleet.");
    await Click(update);
    var confirmation = window.GetVisibleDialog() as Adw.AlertDialog;
    Assert(confirmation?.Heading == "Update?", "Fleet mutations still require explicit confirmation.");
    await Click(Find<Button>(confirmation!, button => button.Label == "Update"));
    for (var tries = 0; !backend.Calls.Contains("check:alpha") && tries < 30; tries++) await Task.Delay(20);
    Assert(backend.Calls.SequenceEqual(["install:alpha", "status:alpha", "check:alpha"]) &&
        Walk(table).OfType<Label>().Count(l => l.Label_ == "Up to date") == 2,
        "Successful updates recheck automatically and change the update status without touching other computers.");
    backend.Calls.Clear();
    backend.PackagesByHost[FleetComputer.Local.Host] = [new(new("firefox", "151.0-1", "x86_64", "updates"), [])];
    await Click(refresh);
    Assert(backend.Calls.Order().SequenceEqual(new[] { "status:alpha", "status:beta", "check:alpha",
        $"status:{FleetComputer.Local.Host}", $"check:{FleetComputer.Local.Host}" }.Order()),
        "Refresh rechecks every computer, including unreachable hosts and the unselected management node, without changing any of them.");
    Find<Label>(table, label => label.Label_ == "1 update");
    Assert(!Walk(table).OfType<Label>().Any(label => label.GetMapped() && label.Label_ == "2 updates · 1 ATOMIC"),
        "Refresh updates the counts without leaving a stale list behind.");
    Assert(alpha.Active && !beta.Active && !local.Active, "Refreshing preserves the action selection.");
    window.Close();
}

static async Task CheckLongFleetTable(Adw.Application app)
{
    FleetTests.Inventory.Save(string.Join('\n', Enumerable.Range(1, 26).Select(i => $"test-host-{i:D2}")));
    var updater = new UpdaterWindow(app, new FakeFleetBackend(), new FakeDesktopModules(), FleetTests.Inventory);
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

static async Task CheckPackageWorkspace(Adw.Application app)
{
    FleetTests.Inventory.Save("alpha\n");
    var backend = new FakeFleetBackend();
    var window = new UpdaterWindow(app, backend, new FakeDesktopModules(), FleetTests.Inventory).Window;
    window.Present();
    var launcher = Find<Button>(window, button => button.Label == "Packages");
    Assert(!launcher.Sensitive, "Fleet only opens the package workspace for one selected computer.");
    var local = Find<CheckButton>(window, check => check.TooltipText == $"Select {FleetComputer.Local.Host}");
    var remote = Find<CheckButton>(window, check => check.TooltipText == "Select alpha");
    remote.Active = local.Active = true;
    Assert(!launcher.Sensitive, "This release does not modify packages on several computers at once.");
    local.Active = false;
    await Click(launcher);
    var nav = Find<Adw.NavigationView>(window, widget => widget.GetMapped());
    var page = nav.GetVisiblePage()!;
    Assert(Find<Adw.WindowTitle>(page, title => title.Title == "Packages").Subtitle == "alpha" &&
        Find<ToggleButton>(page, button => button.Label == "Available").Active,
        "An up-to-date computer can open Packages directly in Available.");
    var entry = Find<Entry>(page, _ => true);
    entry.SetText("demo");
    var search = Find<Button>(page, button => button.Label == "Search");
    await Click(search);
    Assert(Find<Adw.ActionRow>(page, row => row.Title == "demo-package").Subtitle == "1.2-3 · x86_64 · updates" &&
        backend.Calls.Contains("search:alpha:demo:False"), "Search shows versions from the selected computer.");
    var install = Find<Button>(page, button => button.Label == "Install…");
    await Click(install);
    var dialog = (Adw.AlertDialog)window.GetVisibleDialog()!;
    Assert(dialog.Heading == "Install demo-package?" &&
        Find<Label>(dialog, label => label.Label_ == "Install: demo-library-4.0-1.x86_64 (Dependency)").GetMapped() &&
        !backend.Calls.Any(call => call.StartsWith("package-install:")), "Preview shows dependency changes and does not install.");
    await Click(Find<Button>(dialog, button => button.Label == "Cancel"));
    Assert(!backend.DemoPackageInstalled, "Cancelling leaves the package uninstalled.");
    await Click(install);
    dialog = (Adw.AlertDialog)window.GetVisibleDialog()!;
    await Click(Find<Button>(dialog, button => button.Label == "Install"));
    Assert(backend.DemoPackageInstalled && backend.Calls.Count(call => call.StartsWith("package-install:")) == 1 &&
        backend.Calls.Count(call => call == "check:alpha") == 2 && !backend.Calls.Any(call => call.StartsWith("restart:")),
        "Confirmation installs only on the target, refreshes that Fleet row, and does not restart anything.");
    Find<Label>(page, label => label.Label_ == "Installed demo-package.");
    await Click(Find<ToggleButton>(page, button => button.Label == "Installed"));
    await Click(search);
    Find<Adw.ActionRow>(page, row => row.Title == "demo-package");
    Assert(!Walk(page).OfType<Button>().Any(button => button.Label == "Install…"), "Installed RPMs are read-only here.");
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
