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

Adw.Module.Initialize();
var app = Adw.Application.New("atomic.updater.test", Gio.ApplicationFlags.NonUnique);
int exitCode = 1;
app.OnActivate += async (_, _) =>
{
    try
    {
        var system = new FakeSystemUpdates();
        var updater = new UpdaterWindow(app, system);
        var window = updater.Window;
        window.Present();

        // Opening the window loads system packages without forcing a refresh.
        for (var tries = 0; system.Checks.Count == 0 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Checks.SequenceEqual([false]), "Opening loads packages without forcing a refresh.");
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
        Find<Label>(atomic, l => l.Label_ == "What’s new");
        Find<Label>(atomic, l => l.Label_ == "No update notes were provided for this package.");
        atomic.Expanded = false;

        var completed = Find<Adw.ExpanderRow>(window, r => r.Title == "Offline update installed");
        Assert(completed.Subtitle!.EndsWith(" · 1 package installed", StringComparison.Ordinal),
            "The past result shows the date and count, not the available update count.");
        completed.Expanded = true;
        Assert(Find<Adw.ActionRow>(completed, r => r.Title == "example-app").Subtitle == "0.9-1.fc45 · x86_64",
            "History shows the installed version rather than the offered version.");
        completed.Expanded = false;

        var systemCheck = Find<Button>(window, b => b.TooltipText == "Check for System Updates");
        var split = Find<Adw.SplitButton>(window, b => b.Label == "Update");
        Assert(split.Direction == ArrowType.Up && split.HasCssClass("suggested-action"),
            "Update is a native accent-coloured split button with an upwards menu.");
        var update = Find<Button>(split, b => b.Label == "Update");
        var options = Find<Gtk.MenuButton>(split, _ => true);
        Assert(!Walk(window).OfType<Button>().Any(b => b.Label == "Update & Reboot…"),
            "The old Update & Reboot button is gone.");
        system.LastUpdate = new(false, [], DateTimeOffset.UtcNow, "Simulated transaction failure: <package> & details");
        await Click(systemCheck);
        Assert(system.Checks.SequenceEqual([false, true]), "Manual check refreshes repository metadata.");
        var failed = Find<Adw.ExpanderRow>(window, r => r.Title == "Offline update failed");
        failed.Expanded = true;
        Assert(Find<Label>(failed, l => l.Label_?.StartsWith("Simulated transaction failure:", StringComparison.Ordinal) == true).UseMarkup == false,
            "The recorded failure is labelled as a failure and its reason is displayed as plain text.");
        failed.Expanded = false;
        system.LastUpdate = null;
        await Click(systemCheck);
        Assert(!Find<Adw.ExpanderRow>(window, r => r.Title == "No recorded offline update").EnableExpansion,
            "A machine with no recorded result has an empty history state.");
        Assert(split.Visible == true && system.Restarts == 0, "Updates are ready for Update.");

        // Plain Update downloads and schedules for the next restart without restarting now.
        await Click(update);
        Assert(system.Downloaded.SequenceEqual(["example-app;1.0-1.fc45;x86_64;updates"]), "Blocked packages are not downloaded.");
        for (var tries = 0; system.Schedules == 0 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Schedules == 1 && system.Restarts == 0, "Update schedules the downloaded updates without restarting.");
        Assert(!update.IsSensitive() && options.IsSensitive(),
            "Once scheduled, plain Update is done but the drop-up can still restart now.");

        // The drop-up offers Update & Restart; the fake fails first, so it stays available for a retry.
        await ClickUpdateAndRestart(options, window);
        for (var tries = 0; system.Restarts == 0 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Restarts == 1 && split.Visible == true,
            "Update & Restart requests a restart; failure leaves the action available.");

        await ClickUpdateAndRestart(options, window);
        for (var tries = 0; system.Restarts == 1 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Restarts == 2 && split.Visible == true, "Choosing Update & Restart again retries the restart.");
        Assert(system.Downloaded.Length == 1 && system.Schedules == 1, "Retry does not download or schedule again.");

        system.RestartFails = false;
        await ClickUpdateAndRestart(options, window);
        for (var tries = 0; system.Restarts == 2 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Restarts == 3 && split.Visible == false, "Successful restart request hides the action.");
        Console.WriteLine("Passed: Package notes, offline results, system update, scheduling and restart.");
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

static async Task ClickUpdateAndRestart(Gtk.MenuButton options, Widget window)
{
    for (var tries = 0; !options.GetMapped() && tries < 30; tries++) await Task.Delay(20);
    Assert(options.GetMapped() && options.IsSensitive(), "Drop-up is not ready.");
    Assert(options.Activate(), "Could not open the drop-up.");
    await Task.Delay(350);
    Gtk.Label? itemLabel = null;
    for (var tries = 0; tries < 30; tries++)
    {
        // PopoverMenu items carry their text in a child label rather than Button.Label,
        // and activate through the menu cell widget holding that label.
        itemLabel = Walk(window).OfType<Gtk.Label>()
            .FirstOrDefault(l => l.GetLabel() == "Update & Restart…" && l.GetMapped());
        if (itemLabel is not null) break;
        await Task.Delay(20);
    }
    Assert(itemLabel?.GetParent() is { } cell && cell.Activate(), "Drop-up offers Update & Restart….");
    await Task.Delay(350);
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

    public Task<SystemUpdateState> Check(bool refresh)
    {
        Checks.Add(refresh);
        return Task.FromResult(new SystemUpdateState([
            Example, SystemPackage.Parse("atomic-desktop;1;noarch;atomic-desktop", blocked: true),
        ]));
    }

    public Task<SystemUpdateNotes?> GetNotes(string packageId)
    {
        NotesRequests.Add(packageId);
        return Task.FromResult<SystemUpdateNotes?>(packageId == Example.Id
            ? new("Fix <saving> & printing.", "Full changelog") : null);
    }

    public Task<OfflineUpdateResult?> GetLastUpdate() => Task.FromResult(LastUpdate);

    public Task<SystemUpdateState> Download(string[] packageIds)
    {
        Downloaded = packageIds;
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
