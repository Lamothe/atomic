using Atomic.Updater;

if (args.Length == 0)
{
    Console.Error.WriteLine("Pass the Updater assets directory, optionally followed by a command.");
    return 2;
}

if (args.Length > 1 && args is not [_, "system"])
    return UpdateWorkflow.CommandLine(Path.GetFullPath(args[0]), args[1..]);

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
