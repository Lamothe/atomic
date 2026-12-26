using Atomic.Updater;
using Gtk;

if (args.SequenceEqual(["--check-fedora"]))
{
    var result = await new SystemUpdates().Check(refresh: false);
    Console.WriteLine($"PackageKit check: {result.Packages.Length} RPM updates; prepared: {result.Prepared}; scheduled: {result.Scheduled}.");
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
        Assert(Find<Adw.ActionRow>(window, r => r.Title == "example-app").Subtitle == "1.0-1.fc45 · x86_64",
            "Package name, version and architecture are visible.");

        var systemCheck = Find<Button>(window, b => b.TooltipText == "Check for System Updates");
        var download = Find<Button>(window, b => b.Label == "Update & Reboot…");
        await Click(systemCheck);
        Assert(system.Checks.SequenceEqual([false, true]), "Manual check refreshes repository metadata.");
        Assert(download.Visible && system.Restarts == 0, "Updates are ready for Update & Reboot.");

        await Click(download);
        Assert(system.Downloaded.SequenceEqual(["example-app;1.0-1.fc45;x86_64;updates"]), "Blocked packages are not downloaded.");
        // Download completion immediately requests the restart (no confirmation dialog);
        // the fake fails first, so the action stays available for a retry.
        for (var tries = 0; system.Restarts == 0 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Restarts == 1 && download.Visible && download.Label == "Update & Reboot…",
            "Download goes straight to a restart request; failure leaves the button available.");

        await Click(download);
        for (var tries = 0; system.Restarts == 1 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Restarts == 2 && download.Visible, "Clicking again retries the restart without re-downloading.");
        Assert(system.Downloaded.Length == 1, "Retry does not download again.");

        system.RestartFails = false;
        await Click(download);
        for (var tries = 0; system.Restarts == 2 && tries < 30; tries++) await Task.Delay(20);
        Assert(system.Restarts == 3 && !download.Visible, "Successful restart request hides the action.");
        Console.WriteLine("Passed: System package review, download and restart.");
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
