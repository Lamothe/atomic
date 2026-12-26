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
        // Download completion immediately asks before restarting.
        Adw.AlertDialog? restartDialog = null;
        for (var tries = 0; restartDialog is null && tries < 30; tries++)
        {
            restartDialog = window.GetVisibleDialog() as Adw.AlertDialog;
            if (restartDialog is null) await Task.Delay(20);
        }
        Assert(restartDialog is not null && restartDialog.DefaultResponse == "cancel", "Restart requires explicit confirmation.");
        Assert(system.Restarts == 0, "Downloading never restarts the computer by itself.");
        await Click(Find<Button>(restartDialog!, b => b.Label == "Cancel"));
        Assert(download.Visible && download.Label == "Restart to Install…" && system.Restarts == 0,
            "Cancelling restart keeps the prepared updates ready behind the same button.");

        await Click(download);
        await Click(Find<Button>(window.GetVisibleDialog()!, b => b.Label == "Restart and Install"));
        Assert(download.Visible && download.Label == "Restart to Install…" && system.Restarts == 1,
            "An unsuccessful restart leaves the action available.");

        system.RestartFails = false;
        await Click(download);
        await Click(Find<Button>(window.GetVisibleDialog()!, b => b.Label == "Restart and Install"));
        Assert(system.Restarts == 2 && !download.Visible, "Confirmation requests one restart and hides the action after success.");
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
