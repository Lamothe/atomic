using Atomic.Manager;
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

if (args is ["--check-removal-preview", var removalEndpoint, var removalName])
    return await FleetTests.CheckRealRemovalPreview(removalEndpoint, removalName);

if (args is ["--check-scheduled-fleet"])
{
    await CheckScheduledFleet();
    return 0;
}
await FleetTests.CheckBackend();
CheckModuleStatus();
CheckDnfHistory();
Adw.Module.Initialize();
var app = Adw.Application.New("atomic.manager.test", Gio.ApplicationFlags.NonUnique);
int exitCode = 1;
app.OnActivate += async (_, _) =>
{
    try
    {
        await CheckRefreshSpinner(app);
        await CheckLocalFleet(app);
        await CheckFleetPage(app);
        await CheckConcurrentUpdates(app);
        await CheckHiddenNightlyRun(app);
        await CheckPackageWorkspace(app);
        await CheckLongFleetList(app);
        Console.WriteLine("Passed: Fleet-only Manager, local module reloads, automatic checks, Fleet actions and package listing, filtering, install and removal.");
        exitCode = 0;
    }
    catch (Exception error) { Console.Error.WriteLine(error); }
    finally { app.Quit(); }
};
app.RunWithSynchronizationContext(["Atomic.Manager.Tests"]);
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
    var root = Directory.CreateTempSubdirectory("atomic-manager-modules-");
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

static async Task CheckRefreshSpinner(Adw.Application app)
{
    FleetTests.Inventory.Save("");
    var check = new TaskCompletionSource<FleetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var backend = new FakeFleetBackend { CheckUpdatesOverride = _ => check.Task };
    var window = new ManagerWindow(app, backend, new FakeDesktopModules(), FleetTests.Inventory).Window;
    window.Present();
    try
    {
        var spinner = Find<Adw.Spinner>(window, _ => true);
        var paintable = WidgetPaintable.New(spinner);
        var frames = 0;
        paintable.OnInvalidateContents += (_, _) => frames++;
        var refresh = Find<Button>(window, button => button.TooltipText == "Recheck status and updates for all computers");
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            Assert(spinner.GetMapped(), $"Check {attempt} shows the spinner.");
            // A single redraw on map doesn't mean the spinner is animating.
            var previousFrames = frames;
            for (var tries = 0; frames - previousFrames < 3 && tries < 50; tries++) await Task.Delay(20);
            Assert(frames - previousFrames >= 3, $"Check {attempt} animates the spinner.");
            check.SetResult(new(FleetOutcome.Succeeded, "RPMs are up to date", PendingPackages: []));
            for (var tries = 0; spinner.Visible && tries < 50; tries++) await Task.Delay(20);
            Assert(!spinner.Visible, $"Check {attempt} hides the spinner when finished.");
            if (attempt == 1)
            {
                check = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await Click(refresh);
            }
        }
    }
    finally { window.Close(); }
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
    var window = new ManagerWindow(app, backend, modules, FleetTests.Inventory).Window;
    window.Present();
    var list = Find<ListBox>(window, widget => widget.GetMapped());
    Assert(!Walk(window).OfType<StackSwitcher>().Any(), "Even without enrolled remotes, Manager opens Fleet with the local computer and no tab switcher.");
    for (var tries = 0; backend.Calls.Count < 3 && tries < 30; tries++) await Task.Delay(20);
    Assert(backend.Calls.SequenceEqual([$"status:{FleetComputer.Local.Host}", $"check:{FleetComputer.Local.Host}", $"installed:{FleetComputer.Local.Host}"]) &&
        Walk(window).OfType<Label>().Any(l => l.Label_ == "192.0.2.15 · Fedora 45"),
        "The local computer is listed first, selected, and checked automatically.");
    var reload = Find<Button>(window, button => button.Label == "Reload modules");
    for (var tries = 0; !reload.Visible && tries < 50; tries++) await Task.Delay(20);
    Assert(reload.Visible, "Eligible local module updates appear when the local RPMs are up to date.");
    await Click(reload);
    Assert(modules.Reloads.SequenceEqual(["taskbar", "dashboard-audio"]) && reload.Visible,
         $"A failed reload does not stop other modules and can be retried from Fleet ({string.Join(",", modules.Reloads)}; reload visible: {reload.Visible}).");
    modules.FailId = null;
    await Click(reload);
    Assert(modules.Reloads.SequenceEqual(["taskbar", "dashboard-audio", "taskbar"]) && !reload.Visible &&
        !backend.Calls.Any(call => call.StartsWith("install:") || call.StartsWith("restart:")),
        "Reload modules retries only the remaining module; it does not install or restart.");

    modules.State = new([FakeDesktopModules.Audio]);
    await Click(Find<Button>(window, button => button.Label == "Update"));
    var confirmation = (Adw.AlertDialog)window.GetVisibleDialog()!;
    await Click(Find<Button>(confirmation, button => button.Label == "Update"));
    Assert(backend.Calls.Contains($"install:{FleetComputer.Local.Host}") && modules.Reloads[^1] == "dashboard-audio",
        "Updating this computer from Fleet retains automatic module reload for the running release.");

    var refresh = Find<Button>(window, button => button.TooltipText == "Recheck status and updates for all computers");
    modules.State = new([FakeDesktopModules.Taskbar], SessionSuperseded: true);
    await Click(refresh);
    Assert(!reload.Visible, "Modules in a superseded compositor session cannot be reloaded.");

    backend.OfflinePrepared = true;
    await Click(refresh);
    Find<Label>(window, label => label.Label_ == "Restart to install");
    Assert(!reload.Visible && Find<ToggleButton>(window, button => button.Label == "Updates").Active,
        "Prepared offline updates open Updates and take precedence over module reloads.");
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
    var manager = new ManagerWindow(app, backend, new FakeDesktopModules(), FleetTests.Inventory);
    var window = manager.Window;
    Assert(backend.Calls.Count == 0, "Fleet checks start when the window opens, not when it is constructed.");
    window.Present();
    var list = Find<ListBox>(window, widget => widget.GetMapped());
    Assert(!Walk(window).OfType<ColumnView>().Any() && !Walk(window).OfType<CheckButton>().Any(),
        "Fleet is a list of computers with a details pane: no table and no selection column.");
    Assert(!Walk(window).OfType<Label>().Any(l => l.Label_ is "IP address" or "Access" or "Connection"),
        "There are no separate IP, access, connection or updates columns.");
    Assert(Walk(window).OfType<Adw.NavigationSplitView>().Any(), "The computer list and details page sit side by side in a split view.");
    Assert(window.Title == "ATOMIC Manager" && Find<Adw.HeaderBar>(window, _ => true).DecorationLayout == ":minimize,close" &&
        !Walk(window).OfType<Label>().Any(l => l.Label_ == "Computers") &&
        Find<Label>(window, l => l.Label_ == "Packages").GetMapped(),
        "Manager has no maximise control or Computers heading, and packages are part of the details.");
    for (var tries = 0; backend.Calls.Count < 5 && tries < 50; tries++) await Task.Delay(20);
    var refresh = Find<Button>(window, button => button.TooltipText == "Recheck status and updates for all computers" && button.GetMapped());
    Assert(backend.Calls.Where(call => !call.StartsWith("installed:")).Order().SequenceEqual(new[] { "status:alpha", "status:beta", "check:alpha",
        $"status:{FleetComputer.Local.Host}", $"check:{FleetComputer.Local.Host}" }.Order()),
        "Opening checks status and RPM availability even while another computer is still connecting.");
    Assert(!Walk(window).OfType<StackSwitcher>().Any(), "Fleet has no tab switcher when remotes are enrolled either.");
    for (var tries = 0; !Walk(window).OfType<Label>().Any(l => l.Label_ == "Up to date") && tries < 50; tries++) await Task.Delay(20);
    var localRow = Find<ListBoxRow>(list, row => Walk(row).OfType<Label>().Any(label => label.Label_ == FleetComputer.Local.Host));
    var localCaption = Find<Label>(localRow, label => label.HasCssClass("caption"));
    Assert(localCaption.Label_ == "Up to date" && localCaption.HasCssClass("dim-label") && !Find<Adw.Spinner>(localRow, _ => true).Visible &&
        Find<Label>(Find<Box>(window, box => box.HasCssClass("manager-status-badge")), label => label.Label_ == "Up to date").HasCssClass("success"),
        "The sidebar displays status under the computer name in the existing caption style, without an IP or local suffix.");
    Assert(!Walk(window).OfType<Label>().Any(l => l.Label_ is "Sudo missing" or "Unverified"),
        "There is no passwordless-sudo access check in the details.");
    await SelectComputer(window, "alpha");
    var heading = Find<Box>(window, box => box.HasCssClass("manager-detail-heading"));
    var identity = (Box)heading.GetFirstChild()!;
    var computerName = Find<Label>(identity, label => label.Label_ == "ALPHA");
    var metadata = Find<Label>(identity, label => label.Label_ == "192.0.2.15 · Fedora 45");
    var badge = Find<Box>(heading, box => box.HasCssClass("manager-status-badge"));
    Assert(heading.GetOrientation() == Orientation.Horizontal && identity.Hexpand &&
        computerName.HasCssClass("title-1") && metadata.HasCssClass("dim-label") &&
        heading.GetLastChild() == badge && badge.HasCssClass("warning") && !badge.Hexpand &&
        Find<Label>(badge, label => label.Label_ == "2 updates · 1 ATOMIC").GetMapped(),
        "The header displays the uppercase computer name over its IP and OS, with the status badge on the right.");
    await SelectComputer(window, "beta");
    var update = Find<Button>(window, b => b.Label == "Update");
    var betaRow = Find<ListBoxRow>(list, row => Walk(row).OfType<Label>().Any(label => label.Label_ == "beta"));
    var betaSpinner = Find<Adw.Spinner>(betaRow, _ => true);
    Assert(!update.Sensitive && betaSpinner.Visible &&
        Find<Label>(betaRow, label => label.HasCssClass("caption")).Label_ == "Connecting…",
        "A computer waiting for a response shows a spinner and a connection caption.");
    slow.SetResult(new FleetStatus("Connectivity not confirmed", ["192.0.2.27"], false, Detail: "Connection timed out"));
    for (var tries = 0; !Walk(window).OfType<Label>().Any(l => l.Label_ == "Unreachable") && tries < 30; tries++)
        await Task.Delay(20);
    Find<Label>(window, l => l.Label_ == "Unreachable");
    Assert(!betaSpinner.Visible && Walk(window).OfType<Label>().Count(l => l.Label_ == "Unreachable") == 2 &&
        !Walk(window).OfType<Label>().Any(l => l.Label_ == "Not checked"),
        "An unreachable computer reports the connection failure in its Status, not a separate not-checked state.");
    Assert(!backend.Calls.Contains("check:beta"), "Unreachable hosts are not marked up to date and do not get another SSH attempt for RPMs.");
    Assert(!Walk(window).OfType<Button>().Any(b => b.TooltipText?.StartsWith("Details for ") == true), "No duplicated details dialog remains.");
    await SelectComputer(window, FleetComputer.Local.Host);
    var disk = Find<Label>(window, l => l.Label_ == "90%");
    var diskTooltip = disk.GetParent()?.TooltipText;
    Assert(diskTooltip?.StartsWith("/: 50% used", StringComparison.Ordinal) == true && diskTooltip.Contains("/var: 90% used"),
        "The disk cell shows only the fullest filesystem's percentage; mount points and capacities stay in the tooltip.");
    var gpu = Find<Label>(window, l => l.Label_ == "25%");
    var graphs = Find<Box>(window, box => box.HasCssClass("manager-graphs"));
    var plots = Walk(graphs).OfType<DrawingArea>().ToArray();
    Assert(graphs.Homogeneous && plots.Length == 4 && plots.All(plot => plot.GetWidth() > 30) &&
        plots.Max(plot => plot.GetWidth()) - plots.Min(plot => plot.GetWidth()) <= 1 && Walk(graphs).Contains(gpu),
        "CPU, GPU, memory and disk display equal-width live graphs in one row.");
    for (var tries = 0; !Walk(window).OfType<Label>().Any(l => l.Label_ == "35%") && tries < 65; tries++) await Task.Delay(100);
    Find<Label>(window, l => l.Label_ == "35%");
    Assert(backend.SampleCounts.Values.All(count => count > 1), "Repeated background samples update live CPU graphs.");
    await SelectComputer(window, "alpha");
    Assert(Walk(window).OfType<Label>().Count(label => label.Label_ == "alpha") == 1 &&
        Find<Label>(window, label => label.Label_ == "alpha").HasCssClass("warning") &&
        Find<Label>(window, label => label.Label_ == FleetComputer.Local.Host).HasCssClass("success"),
        "Computer names appear only in the list and reflect their update state.");
    Assert(Find<ToggleButton>(window, button => button.Label == "Updates").Active, "A computer with pending updates opens Updates automatically.");
    Assert(Find<Adw.ActionRow>(window, row => row.Title == "atomic-browser").Subtitle == "2-1.fc45 · x86_64 · atomic-desktop" &&
        Find<Adw.ActionRow>(window, row => row.Title == "systemd").Subtitle!.Contains("Replaces: systemd-old.x86_64 257-1.fc45"),
        "The embedded RPM list shows offered versions, repositories, and replacements.");
    var more = Find<MenuButton>(window, button => button.IconName == "view-more-symbolic");
    foreach (var action in new[] { "Restart", "Update then restart" })
    {
        for (var tries = 0; (!more.GetMapped() || window.GetVisibleDialog() is not null) && tries < 30; tries++)
            await Task.Delay(20);
        more.Popup();
        await Click(Find<Button>(more.Popover!, button => button.Label == action + "…"));
        var restart = window.GetVisibleDialog() as Adw.AlertDialog;
        Assert(restart?.Heading == action + "?" && restart.Body?.EndsWith("Save your work first.", StringComparison.Ordinal) == true,
            $"The {action} confirmation shows the warning without a computer name.");
        await Click(Find<Button>(restart!, button => button.Label == "Cancel"));
    }
    backend.Calls.Clear();
    await Click(update);
    var confirmation = window.GetVisibleDialog() as Adw.AlertDialog;
    Assert(confirmation?.Heading == "Update?", "Fleet mutations still require explicit confirmation.");
    await Click(Find<Button>(confirmation!, button => button.Label == "Update"));
    for (var tries = 0; !backend.Calls.Contains("check:alpha") && tries < 30; tries++) await Task.Delay(20);
    for (var tries = 0; !Walk(window).OfType<Label>().Any(l => l.Label_ == "Up to date") && tries < 50; tries++) await Task.Delay(20);
    Assert(backend.Calls.SequenceEqual(["install:alpha", "status:alpha", "check:alpha", "installed:alpha"]) &&
        Find<ToggleButton>(window, button => button.Label == "Installed").Active &&
        Walk(window).OfType<Label>().Count(l => l.Label_ == "Up to date") >= 1,
        "Successful updates recheck automatically and change the update status without touching other computers.");
    backend.Calls.Clear();
    backend.PackagesByHost[FleetComputer.Local.Host] = [new(new("firefox", "151.0-1", "x86_64", "updates"), [])];
    await Click(refresh);
    Assert(backend.Calls.Where(call => !call.StartsWith("installed:")).Order().SequenceEqual(new[] { "status:alpha", "status:beta", "check:alpha",
        $"status:{FleetComputer.Local.Host}", $"check:{FleetComputer.Local.Host}" }.Order()),
        "Refresh rechecks every computer, including unreachable hosts and the management node, without changing any of them.");
    for (var tries = 0; !Walk(window).OfType<Label>().Any(l => l.Label_ == "Up to date") && tries < 50; tries++) await Task.Delay(20);
    Assert(!Walk(window).OfType<Label>().Any(label => label.GetMapped() && label.Label_ == "2 updates \u00b7 1 ATOMIC"),
        "Refreshing preserves the displayed computer and updates its status without leaving a stale list behind.");
    await SelectComputer(window, FleetComputer.Local.Host);
    Find<Label>(window, label => label.Label_ == "1 update");
    window.Close();
}

static async Task CheckConcurrentUpdates(Adw.Application app)
{
    FleetTests.Inventory.Save("alpha\ngamma\n");
    var alpha = new TaskCompletionSource<FleetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var gamma = new TaskCompletionSource<FleetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var backend = new FakeFleetBackend { InstallOverride = computer => computer.Host == "alpha" ? alpha.Task : gamma.Task };
    var window = new ManagerWindow(app, backend, new FakeDesktopModules(), FleetTests.Inventory).Window;
    window.Present();
    var toolbar = Find<Box>(window, box => box.HasCssClass("manager-actions"));
    var operation = (Label)toolbar.GetFirstChild()!;
    var list = Find<ListBox>(window, box => box.HasCssClass("manager-computer-list"));
    var update = Find<Button>(toolbar, button => button.Label == "Update");
    async Task StartUpdate(string target)
    {
        await SelectComputer(window, target);
        for (var tries = 0; !update.IsSensitive() && tries < 30; tries++) await Task.Delay(20);
        await Click(update);
        var dialog = (Adw.AlertDialog)window.GetVisibleDialog()!;
        Assert(dialog.Body == "Install available Fedora and ATOMIC RPM updates live using DNF.",
            "The Update confirmation describes the action without a computer name.");
        await Click(Find<Button>(dialog, button => button.Label == "Update"));
    }
    try
    {
        await StartUpdate("alpha");
        var alphaRow = Find<ListBoxRow>(list, row => Walk(row).OfType<Label>().Any(label => label.Label_ == "alpha"));
        var alphaSpinner = Find<Adw.Spinner>(alphaRow, _ => true);
        Assert(list.IsSensitive() && !update.IsSensitive() && operation.Label_ == "Installing RPM updates…" &&
            alphaSpinner.Visible && Find<Label>(alphaRow, label => label.HasCssClass("caption")).Label_ == "Installing RPM updates…",
            "Only alpha's conflicting actions are locked while it is being updated.");
        await SelectComputer(window, FleetComputer.Local.Host);
        Assert(update.IsSensitive() && !Find<MenuButton>(toolbar, button => button.IconName == "view-more-symbolic").IsSensitive(),
            "The local computer can update but cannot restart and interrupt active remote work.");
        await StartUpdate("gamma");
        Assert(backend.Calls.Contains("install:alpha") && backend.Calls.Contains("install:gamma") && !alpha.Task.IsCompleted && !gamma.Task.IsCompleted,
            "Two confirmed updates run concurrently, rather than queuing behind one another.");
        window.Close();
        Assert(window.GetMapped(), "The Manager cannot be closed while updates are in progress.");
        var refresh = Find<Button>(window, button => button.TooltipText == "Recheck status and updates for all computers");
        backend.Calls.Clear();
        await Click(refresh);
        Assert(!backend.Calls.Any(call => call.EndsWith(":alpha") || call.EndsWith(":gamma")),
            "Refresh does not start a conflicting probe on either updating computer.");
        alpha.SetResult(new(FleetOutcome.Succeeded, "Alpha updated"));
        for (var tries = 0; !backend.Calls.Contains("check:alpha") && tries < 30; tries++) await Task.Delay(20);
        Assert(backend.Calls.Contains("check:alpha") && operation.Label_ == "Installing RPM updates…" && !update.IsSensitive(),
            "Alpha's completion rechecks alpha without replacing gamma's progress or unlocking it.");
        await SelectComputer(window, "alpha");
        Assert(update.IsSensitive() && operation.Label_ == "Alpha updated" && !alphaSpinner.Visible,
            "Alpha stops spinning when it finishes and can be used again while gamma is still updating.");
        await SelectComputer(window, "gamma");
        Assert(!update.IsSensitive() && operation.Label_ == "Installing RPM updates…", "Switching panes preserves each computer's progress.");
        gamma.SetResult(new(FleetOutcome.Failed, "Gamma update failed"));
        for (var tries = 0; operation.Label_ != "Gamma update failed" && tries < 30; tries++) await Task.Delay(20);
        Assert(update.IsSensitive() && operation.Label_ == "Gamma update failed", "Gamma shows its own result and unlocks when finished.");
    }
    finally
    {
        alpha.TrySetResult(new(FleetOutcome.Failed, "Test ended"));
        gamma.TrySetResult(new(FleetOutcome.Failed, "Test ended"));
        await Task.Delay(100);
        window.Close();
    }
}

static async Task CheckHiddenNightlyRun(Adw.Application app)
{
    await CheckScheduledFleet();
    var manager = new ManagerWindow(app, new FakeFleetBackend(), new FakeDesktopModules(), FleetTests.Inventory, keepRunning: true);
    manager.Window.Present();
    await Task.Delay(100);
    manager.Window.Close();
    for (var tries = 0; manager.Window.GetMapped() && tries < 30; tries++) await Task.Delay(20);
    Assert(!manager.Window.GetMapped(), "Closing a resident Manager hides its window.");
    manager.Window.Present();
    Assert(manager.Window.GetMapped(), "The resident Manager window can be reopened.");
    manager.Stop();
    manager.Window.Destroy();
}

static async Task CheckScheduledFleet()
{
    var gamma = new TaskCompletionSource<FleetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var backend = new FakeFleetBackend
    {
        InstallOverride = computer => computer.Host switch
        {
            "gamma" => gamma.Task,
            "failed" => Task.FromResult(new FleetResult(FleetOutcome.Failed, "Update failed")),
            _ => Task.FromResult(new FleetResult(FleetOutcome.Succeeded, "Update completed")),
        },
        NeedsRestartOverride = computer => Task.FromResult(computer.Host != "alpha"),
    };
    var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
    var work = new ScheduledFleet(backend).Run(FleetInventory.Parse("alpha\nfailed\ngamma\n"), log.Enqueue);
    Assert(!work.IsCompleted &&
        backend.Calls.Contains($"needs-restart:{FleetComputer.Local.Host}") &&
        !backend.Calls.Any(call => call.StartsWith("restart:")),
        "Headless nightly work waits for remote work before the required local restart.");
    gamma.SetResult(new(FleetOutcome.Succeeded, "Update completed"));
    var result = await work;
    Assert(result.Outcome == "Partially succeeded" && result.Details.Length == 4 &&
        backend.Calls.Where(call => call.StartsWith("restart:")).SequenceEqual(["restart:gamma", $"restart:{FleetComputer.Local.Host}"]) &&
        !backend.Calls.Contains("needs-restart:failed") && log.Any(line => line.Contains("alpha:") && line.Contains("no restart needed")),
        "Only successful updates with a positive recommendation restart, the local restart comes last, and each result is recorded.");
    Console.WriteLine("Passed: scheduled fleet reports per-computer results and defers the local restart until the remotes finish.");
}

static async Task CheckLongFleetList(Adw.Application app)
{
    FleetTests.Inventory.Save(string.Join('\n', Enumerable.Range(1, 26).Select(i => $"test-host-{i:D2}")));
    var manager = new ManagerWindow(app, new FakeFleetBackend(), new FakeDesktopModules(), FleetTests.Inventory);
    var window = manager.Window;
    window.SetDefaultSize(1080, 490);
    window.Present();
    var frame = Find<ScrolledWindow>(window, scroll => scroll.HasCssClass("manager-list-scroll"));
    var adjustment = frame.GetVadjustment();
    for (var tries = 0; (adjustment.PageSize <= 0 || adjustment.Upper <= adjustment.PageSize) && tries < 30; tries++)
        await Task.Delay(20);
    Assert(frame.GetHeight() > 0 && adjustment.Upper > adjustment.PageSize,
        $"A long computer list scrolls instead of growing past the window ({window.GetWidth()}×{window.GetHeight()}; {frame.GetWidth()}×{frame.GetHeight()}; page {adjustment.PageSize}, upper {adjustment.Upper}).");
    Assert(Find<Button>(window, b => b.Label == "Update").GetMapped() &&
        Find<Button>(window, b => b.Label == "Manage computers…").GetMapped(),
        "The update action and computer management remain visible beside scrollable content.");
    var split = Find<Adw.NavigationSplitView>(window, view => view.GetMapped());
    for (var tries = 0; split.Collapsed && tries < 30; tries++) await Task.Delay(20);
    Assert(!split.Collapsed, "At this width the list and the details page are side by side.");
    Assert(split.ShowContent, "Selecting a computer shows its details beside the list.");
    var sidebar = split.Sidebar!;
    var details = split.Content!;
    Assert(!Walk(sidebar).OfType<Adw.ToolbarView>().Any() &&
        details.Child is Adw.ToolbarView { BottomBarStyle: Adw.ToolbarStyle.Flat } &&
        Find<Box>(details, box => box.HasCssClass("manager-actions")).GetMapped() &&
        Find<Button>(sidebar, button => button.Label == "Manage computers…").GetMapped(),
        "Only the details pane has a bottom toolbar; Manage computers remains part of the sidebar.");
    window.Close();
    var narrowWindow = new ManagerWindow(app, new FakeFleetBackend(), new FakeDesktopModules(), FleetTests.Inventory).Window;
    narrowWindow.SetDefaultSize(560, 480);
    narrowWindow.Present();
    var narrowSplit = Find<Adw.NavigationSplitView>(narrowWindow, _ => true);
    for (var tries = 0; !narrowSplit.Collapsed && tries < 30; tries++) await Task.Delay(20);
    Assert(narrowSplit.Collapsed, "A narrow window switches to single-pane navigation.");
    await SelectComputer(narrowWindow, "test-host-01");
    Assert(narrowSplit.ShowContent, "Choosing a computer in the narrow view opens its details.");
    await Click(Find<Button>(narrowWindow, b => b.TooltipText == "Back to computer list"));
    Assert(!narrowSplit.ShowContent, "The narrow-view back button returns to the computer list.");
    var compactActions = Find<Box>(narrowSplit.Content!, box => box.HasCssClass("manager-actions"));
    for (var tries = 0; compactActions.GetMapped() && tries < 40; tries++) await Task.Delay(20);
    Assert(!compactActions.GetMapped() &&
        Find<Button>(narrowSplit.Sidebar!, button => button.Label == "Manage computers…").GetMapped(),
        "The details status bar is hidden on the compact computer list.");
    narrowWindow.Close();
}

static async Task CheckPackageWorkspace(Adw.Application app)
{
    FleetTests.Inventory.Save("alpha\n");
    var backend = new FakeFleetBackend();
    var window = new ManagerWindow(app, backend, new FakeDesktopModules(), FleetTests.Inventory).Window;
    window.Present();
    await SelectComputer(window, "alpha");
    var page = Find<Box>(window, box => box.HasCssClass("manager-details"));
    var tabs = Walk(page).OfType<ToggleButton>().ToArray();
    Assert(tabs.Select(button => button.Label).SequenceEqual(["Installed", "Updates", "Available"]) && tabs[0].Active,
        "Installed comes first and is selected by default for a computer with no updates.");
    Assert(backend.Calls.Count(call => call == "installed:alpha") == 1, "Opening a current computer loads its installed RPMs without a search.");
    await Click(tabs[2]);
    for (var tries = 0; !Find<Entry>(page, entry => entry.PlaceholderText == "Search by package name").Sensitive && tries < 50; tries++) await Task.Delay(20);
    var entry = Find<Entry>(page, entry => entry.PlaceholderText == "Search by package name");
    entry.SetText("demo");
    var search = Find<Button>(page, button => button.Label == "Search");
    await Click(search);
    Assert(Find<Adw.ActionRow>(page, row => row.Title == "demo-package").Subtitle == "1.2-3 · x86_64 · updates" &&
        backend.Calls.Contains("search:alpha:demo"), "Search shows versions from the selected computer.");
    var install = Find<Button>(page, button => button.Label == "Install…");
    await Click(install);
    var dialog = (Adw.AlertDialog)window.GetVisibleDialog()!;
    Assert(dialog.Heading == "Install demo-package?" && dialog.Body == "Review the changes DNF proposes." &&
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
    Assert(tabs[2].Active, "Rechecking after an install preserves the manually selected tab.");
    await Click(Find<ToggleButton>(page, button => button.Label == "Installed"));
    Find<Label>(page, label => label.Label_ == "2 installed packages");
    Find<Label>(page, label => label.Label_ == "foundational-rpm");
    Find<Label>(page, label => label.Label_ == "demo-package");
    Assert(backend.Calls.Count(call => call == "installed:alpha") == 2, "Installed reloads the complete list after an install.");
    var filter = Find<Entry>(page, entry => entry.PlaceholderText == "Filter installed packages");
    filter.SetText("missing");
    Find<Label>(page, label => label.Label_ == "No installed packages match.");
    filter.SetText("DEMO");
    Find<Label>(page, label => label.Label_ == "1 of 2 installed packages");
    Assert(backend.Calls.Count(call => call == "installed:alpha") == 2, "Filtering is local and case-insensitive.");
    var remove = Find<Button>(page, button => button.TooltipText?.StartsWith("Preview removal of demo-package ") == true);
    await Click(remove);
    dialog = (Adw.AlertDialog)window.GetVisibleDialog()!;
    Assert(dialog.Heading == "Remove demo-package?" &&
        dialog.Body == "Review the packages that will be removed. Other packages that depend on this one may also be removed." &&
        dialog.GetResponseAppearance("apply") == Adw.ResponseAppearance.Destructive &&
        Find<Label>(dialog, label => label.Label_ == "Remove: demo-addon-1-1.noarch (Dependency)").GetMapped(),
        "Removal previews dependent RPMs and requires destructive confirmation.");
    await Click(Find<Button>(dialog, button => button.Label == "Cancel"));
    Assert(backend.DemoPackageInstalled && !backend.Calls.Any(call => call.StartsWith("package-remove:")), "Cancel does not apply the removal.");
    await Click(remove);
    dialog = (Adw.AlertDialog)window.GetVisibleDialog()!;
    await Click(Find<Button>(dialog, button => button.Label == "Remove"));
    Assert(!backend.DemoPackageInstalled && backend.Calls.Count(call => call == "package-remove:alpha:demo-package") == 1 &&
        backend.Calls.Count(call => call == "installed:alpha") == 3, "Only the selected host is changed, and the Installed list reloads.");
    Find<Label>(page, label => label.Label_ == "Removed demo-package.");
    Find<Label>(page, label => label.Label_ == "No installed packages match.");
    filter.SetText("");
    Find<Label>(page, label => label.Label_ == "1 installed package");
    backend.PackagesByHost["alpha"] = [new(new("foundational-rpm", "2.1-1", "noarch", "updates"), [])];
    await Click(Find<Button>(window, button => button.TooltipText == "Recheck status and updates for all computers"));
    Assert(tabs[0].Active && Find<Label>(page, label => label.Label_ == "1 update").GetMapped(),
        "New updates are reported without overriding a tab the user selected.");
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

static async Task SelectComputer(Widget window, string endpoint)
{
    for (var tries = 0; tries < 30; tries++)
    {
        var row = Walk(window).OfType<ListBoxRow>().FirstOrDefault(candidate =>
            Walk(candidate).OfType<Label>().Any(label => label.Label_ == endpoint));
        if (row is not null)
        {
            var parent = row.GetParent();
            while (parent is not null and not ListBox) parent = parent.GetParent();
            if (parent is ListBox list)
            {
                list.SelectRow(row);
                await Task.Delay(100);
                return;
            }
        }
        await Task.Delay(20);
    }
    throw new InvalidOperationException($"Computer row not found: {endpoint}");
}

static async Task Click(Button button)
{
    for (var tries = 0; !button.GetMapped() && tries < 30; tries++) await Task.Delay(20);
    Assert(button.GetMapped() && button.IsSensitive(), $"Button is not ready: {button.Label ?? button.TooltipText}, visible {button.Visible}, mapped {button.GetMapped()}, sensitive {button.IsSensitive()}.");
    // A headless X server need not deliver focus or keyboard animation events.
    // Emit the same signal as a pointer click after checking the real widget state.
    GtkTestSignals.Click(button.Handle.DangerousGetHandle(), "clicked");
    await Task.Delay(100);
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

internal static class GtkTestSignals
{
    [System.Runtime.InteropServices.DllImport("libgobject-2.0.so.0", EntryPoint = "g_signal_emit_by_name")]
    internal static extern void Click(IntPtr widget, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string signal);
}
