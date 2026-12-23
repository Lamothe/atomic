using Atomic.Updater;

if (args.Length is < 1 or > 2 || (args.Length == 2 && args[1] != "system"))
{
    Console.Error.WriteLine("Pass the directory containing workflow.py, optionally followed by 'system'.");
    return 2;
}

Adw.Module.Initialize();
GLib.Functions.SetApplicationName("ATOMIC Updater");
const string applicationId = "local.atomic.Updater";
var app = Adw.Application.New(applicationId, Gio.ApplicationFlags.HandlesCommandLine);
var workflow = new UpdateWorkflow(Path.GetFullPath(args[0]));
UpdaterWindow? updater = null;
app.OnCommandLine += (sender, eventArgs) =>
{
    updater ??= new UpdaterWindow(app, workflow);
    if (eventArgs.CommandLine.GetArguments(out _).Skip(1).SequenceEqual(["system"]))
        updater.ShowSystem();
    updater.Window.Present();
    return 0;
};
return app.RunWithSynchronizationContext([applicationId, .. args.Skip(1)]);
