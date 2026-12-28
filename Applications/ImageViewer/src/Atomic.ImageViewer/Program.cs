using Atomic.ImageViewer;

Adw.Module.Initialize();
GLib.Functions.SetApplicationName(ViewerWindow.AppName);
using var app = Adw.Application.New("atomic.imageviewer", Gio.ApplicationFlags.HandlesCommandLine);
app.OnStartup += (_, _) => ViewerWindow.Configure(app);
app.OnActivate += (_, _) =>
{
    if (app.GetActiveWindow() is { Visible: true } active)
        active.Present();
    else
        new ViewerWindow(app).Show();
};
app.OnCommandLine += (sender, request) =>
{
    var command = request.CommandLine;
    var paths = command.GetArguments(out _).Skip(1).Where(argument => argument != "--").ToArray();
    if (paths.Length == 0)
        sender.Activate();
    else
        foreach (var path in paths)
        {
            using var file = command.CreateFileForArg(path);
            new ViewerWindow(app).Show(file);
        }
    return 0;
};
return app.RunWithSynchronizationContext(["atomic-image-viewer", .. args]);
