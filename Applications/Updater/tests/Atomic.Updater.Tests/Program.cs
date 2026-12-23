using Atomic.Updater;
using Gtk;

if (args.SequenceEqual(["--check-fedora"]))
{
    var result = await new SystemUpdates().Check(refresh: false);
    Console.WriteLine($"PackageKit check: {result.Packages.Length} RPM updates; prepared: {result.Prepared}; scheduled: {result.Scheduled}.");
    return 0;
}

Adw.Module.Initialize();
var app = Adw.Application.New("local.atomic.Updater.Test", Gio.ApplicationFlags.NonUnique);
int exitCode = 1;
app.OnActivate += async (_, _) =>
{
    try
    {
        var finishInstall = new TaskCompletionSource<UpdateResult>();
        var alternateSession = false;
        var logoutFails = true;
        var logoutAttempts = 0;
        var system = new FakeSystemUpdates();
        var moduleChecks = 0;
        var reloaded = new List<string>();
        var installed = new string('b', 64);
        ModuleStatus Module(string id, string name) => new(id, name, reloaded.Contains(id) ? installed : "old", installed, "none", "/fake");
        var revision = new string('a', 40);
        var info = new UpdateInfo(revision, "available", [], [],
            Enumerable.Range(1, 30).Select(i => new Change($"Change {i}", i % 2 == 0 ? "Details" : "", ["ATOMIC Desktop"])).ToArray());
        var updater = new UpdaterWindow(app, (action, selected, log) =>
        {
            if (action == UpdateAction.Check)
                return Task.FromResult(new UpdateResult(0, info));
            Assert(selected == revision, "Install uses the checked revision.");
            log("Building fixture…\n");
            return finishInstall.Task;
        }, () => !alternateSession, () =>
        {
            logoutAttempts++;
            return logoutFails ? Task.FromException(new IOException("Simulated log out failure")) : Task.CompletedTask;
        }, system, () =>
        {
            moduleChecks++;
            IReadOnlyList<ModuleStatus> modules = [Module("taskbar", "Taskbar"), Module("window-chrome", "Window Chrome"),
                new("dashboard", "Dashboard", installed, installed, "none", "/fake")];
            return Task.FromResult(modules);
        }, module =>
        {
            reloaded.Add(module.Id);
            return Task.FromResult($"Reloaded {module.Name}");
        });
        var window = updater.Window;
        window.Present();
        var logOut = Find<Button>(window, b => b.Name == "upgrade-log-out");
        var later = Find<Button>(window, b => b.Name == "upgrade-later");
        var install = Find<Button>(window, b => b.Label == "Build and Install");
        var check = Find<Button>(window, b => b.TooltipText == "Check for Updates");
        var changes = Find<Adw.PreferencesGroup>(window, g => g.Title == "What’s new");
        Assert(Walk(changes).OfType<Adw.ExpanderRow>().Count() == 15, "Expandable changes are shown.");
        Assert(install.Visible && !logOut.Visible && !later.Visible, "No session actions before install.");
        var views = Find<Adw.ViewStack>(window, _ => true);
        var moduleSection = Find<Adw.ExpanderRow>(window, r => r.Title == "Desktop Modules");
        Assert(views.VisibleChildName == "atomic" && moduleChecks == 1 && system.Checks.Count == 0,
            "ATOMIC opens by default; it shows module status without querying System until selected.");
        updater.ShowSystem();
        var systemPage = views.GetChildByName("system")!;
        var download = Find<Button>(systemPage, b => b.Label == "Download Updates");
        var restart = Find<Button>(systemPage, b => b.Label == "Restart to Install…");
        var systemCheck = Find<Button>(window, b => b.TooltipText == "Check for System Updates");
        Assert(views.VisibleChildName == "system" && system.Checks.SequenceEqual([false]) && !check.Visible,
            "Opening System switches tabs and loads packages without forcing a refresh.");
        Assert(Find<Adw.ActionRow>(systemPage, r => r.Title == "example-app").Subtitle == "1.0-1.fc45 · x86_64",
            "Package name, version and architecture are visible.");
        await Click(systemCheck);
        Assert(system.Checks.SequenceEqual([false, true]), "Manual check refreshes repository metadata.");
        Assert(download.Visible && !restart.Visible && system.Restarts == 0, "Updates can be downloaded but not yet installed.");
        await Click(download);
        Assert(system.Downloaded.SequenceEqual(["example-app;1.0-1.fc45;x86_64;updates"]), "Blocked packages are not downloaded.");
        Assert(!download.Visible && restart.Visible && system.Restarts == 0, "Downloading never restarts the computer.");
        await Click(restart);
        var restartDialog = (Adw.AlertDialog)window.GetVisibleDialog()!;
        Assert(restartDialog.DefaultResponse == "cancel", "Restart requires explicit confirmation.");
        await Click(Find<Button>(restartDialog, b => b.Label == "Cancel"));
        Assert(restart.Visible && system.Restarts == 0, "Cancelling restart keeps the prepared updates ready.");
        await Click(restart);
        await Click(Find<Button>(window.GetVisibleDialog()!, b => b.Label == "Restart and Install"));
        Assert(restart.Visible && system.Restarts == 1, "An unsuccessful restart leaves the action available.");
        views.VisibleChildName = "atomic";

        await Click(install);
        Assert(!install.Visible && !logOut.Visible && !later.Visible, "No session actions during install.");
        finishInstall.SetResult(new UpdateResult(1));
        Assert(install.Visible && !logOut.Visible && !later.Visible, "Failure offers retry, not session actions.");

        finishInstall = new();
        await Click(install);
        finishInstall.SetResult(new UpdateResult(0));
        Assert(!install.Visible && logOut.Visible && later.Visible, "Success offers session actions.");
        Assert(changes.Title == "Recently installed changes", "Success retains the change list.");
        Assert(moduleSection.Expanded && moduleChecks == 2, "A successful install expands and refreshes the inline module list.");
        await Click(Find<Button>(moduleSection, b => b.Label == "Reload All Available"));
        Assert(reloaded.SequenceEqual(["taskbar", "window-chrome"]) && moduleSection.Subtitle == "No module reloads available",
            $"Batch reload should update pending modules. Reloaded: {string.Join(", ", reloaded)}; status: {moduleSection.Subtitle}.");
        await Click(Find<Button>(moduleSection, b => b.TooltipText == "Reload Taskbar"));
        Assert(reloaded.Last() == "taskbar" && reloaded.Count == 3, "Individual module reload is available.");
        await Click(logOut);
        var dialog = (Adw.AlertDialog)window.GetVisibleDialog()!;
        Assert(dialog.DefaultResponse == "cancel" && logoutAttempts == 0, "Log out requires confirmation.");
        await Click(Find<Button>(dialog, b => b.Label == "Cancel"));
        Assert(logoutAttempts == 0 && logOut.Visible, "Cancelling leaves the session unchanged.");
        await Click(logOut);
        await Click(Find<Button>(window.GetVisibleDialog()!, b => b.Label == "Log Out"));
        Assert(logoutAttempts == 1 && logOut.Visible, "A logout error leaves the action available.");
        await Click(later);
        Assert(!logOut.Visible && !later.Visible && logoutAttempts == 1, "Later dismisses the choices without logging out.");

        await Click(check);
        finishInstall = new();
        await Click(install);
        finishInstall.SetResult(new UpdateResult(0));
        logoutFails = false;
        await Click(logOut);
        await Click(Find<Button>(window.GetVisibleDialog()!, b => b.Label == "Log Out"));
        Assert(logoutAttempts == 2 && !logOut.Visible && !later.Visible, "Confirmation sends one logout request.");

        alternateSession = true;
        await Click(check);
        finishInstall = new();
        await Click(install);
        finishInstall.SetResult(new UpdateResult(0));
        Assert(!logOut.Visible && !later.Visible, "Updater does not offer to end a non-ATOMIC session.");
        updater.ShowSystem();
        system.RestartFails = false;
        await Click(restart);
        await Click(Find<Button>(window.GetVisibleDialog()!, b => b.Label == "Restart and Install"));
        Assert(system.Restarts == 2 && !restart.Visible, "Confirmation requests one restart and hides the action after success.");
        Console.WriteLine("Passed: System package review, download and restart; ATOMIC builds, inline module reloads and logout.");
        exitCode = 0;
    }
    catch (Exception error) { Console.Error.WriteLine(error); }
    finally { app.Quit(); }
};
app.RunWithSynchronizationContext(["Atomic.Updater.Tests"]);
return exitCode;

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
    private static readonly SystemPackage Example = SystemPackage.Parse("example-app;1.0-1.fc45;x86_64;updates");
    public List<bool> Checks { get; } = [];
    public string[] Downloaded { get; private set; } = [];
    public int Restarts { get; private set; }
    public bool RestartFails { get; set; } = true;

    public Task<SystemUpdateState> Check(bool refresh)
    {
        Checks.Add(refresh);
        return Task.FromResult(new SystemUpdateState([Example, SystemPackage.Parse("blocked;1;noarch;updates", blocked: true)]));
    }

    public Task<SystemUpdateState> Download(string[] packageIds)
    {
        Downloaded = packageIds;
        return Task.FromResult(new SystemUpdateState([Example], Prepared: true));
    }

    public Task RestartToInstall()
    {
        Restarts++;
        return RestartFails ? Task.FromException(new IOException("Simulated restart failure")) : Task.CompletedTask;
    }
}
