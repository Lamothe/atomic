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
        Assert(!Walk(window).OfType<Adw.SplitButton>().Any(), "Update is a single button, not a split drop-up.");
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

        // One button: download, then straight to the restart request (fake fails first).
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
        Console.WriteLine("Passed: Package notes, last update, single-button Update & Restart.");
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
    public static readonly SystemPackage Example = SystemPackage.Parse("example-app;1.0-1.fc45;x86_64;updates");
    public List<bool> Checks { get; } = [];
    public List<string> NotesRequests { get; } = [];
    public OfflineUpdateResult? LastUpdate { get; set; } = new(true,
        [SystemPackage.Parse("example-app;0.9-1.fc45;x86_64;updates")], DateTimeOffset.UtcNow, "");
    public string[] Downloaded { get; private set; } = [];
    public int Restarts { get; private set; }
    public int Schedules { get; private set; }
    public bool RestartFails { get; set; } = true;

    public bool RestartRequiredOnCheck { get; set; } = true;

    public Task<SystemUpdateState> Check(bool refresh, Action<int>? progress = null)
    {
        Checks.Add(refresh);
        progress?.Invoke(100);
        return Task.FromResult(new SystemUpdateState([
            Example, SystemPackage.Parse("atomic-desktop;1;noarch;atomic-desktop", blocked: true),
        ], RestartRequired: RestartRequiredOnCheck, InstalledAtomicVersion: "0.9-1.fc45"));
    }

    public Task<SystemUpdateState> InstallLive(string[] packageIds, Action<int>? progress = null)
    {
        Downloaded = packageIds;
        LiveInstalled = true;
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
