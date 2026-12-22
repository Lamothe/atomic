using Atomic.Files;

Adw.Module.Initialize();
GLib.Functions.SetApplicationName("ATOMIC Files");
var flags = Gio.ApplicationFlags.HandlesCommandLine;
if (Environment.GetEnvironmentVariable("ATOMIC_FILES_NEW_INSTANCE") == "1")
    flags |= Gio.ApplicationFlags.NonUnique;
var app = Adw.Application.New(FileWindow.ApplicationId, flags);
var preferences = Preferences.Load();

app.OnStartup += (_, _) =>
{
    if (Gdk.Display.GetDefault() is not { } display)
        return;
    using var style = Gtk.CssProvider.New();
    style.LoadFromString("""
        .path-bar { padding: 0 3px; border-radius: 8px; background: alpha(currentColor, 0.08); }
        .path-bar button { min-width: 0; padding: 4px 7px; }
        .path-bar .current-crumb { font-weight: bold; }
        .files-grid { padding: 12px; }
        .files-list row { min-height: 36px; }
        .file-drop-target {
            background-color: alpha(@accent_bg_color, 0.22);
            box-shadow: inset 0 0 0 2px @accent_bg_color;
            border-radius: 8px;
        }
        """);
    Gtk.StyleContext.AddProviderForDisplay(display, style, 600);
};
app.OnActivate += (_, _) =>
{
    var window = new FileWindow(app, preferences);
    window.NewTab(FileSystem.Home);
    window.Window.Present();
};
app.OnCommandLine += (sender, args) =>
{
    var command = args.CommandLine;
    var locations = command.GetArguments(out _).Skip(1).Where(argument => argument != "--").ToArray();
    if (locations.Length == 0)
    {
        app.Activate();
        return 0;
    }

    var window = new FileWindow(app, preferences);
    foreach (var location in locations)
        window.OpenArgument(command.CreateFileForArg(location));
    window.Window.Present();
    return 0;
};
return app.RunWithSynchronizationContext([FileWindow.ApplicationId, .. args]);
