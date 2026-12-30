using Atomic.Files;
using Atomic.Shared.WindowChrome;

Adw.Module.Initialize();
GLib.Functions.SetApplicationName("ATOMIC Files");
var flags = Gio.ApplicationFlags.HandlesCommandLine;
if (Environment.GetEnvironmentVariable("ATOMIC_FILES_NEW_INSTANCE") == "1")
    flags |= Gio.ApplicationFlags.NonUnique;
var app = Adw.Application.New(FileWindow.ApplicationId, flags);
var preferences = Preferences.Load();
var transfers = new FileTransfers(app);

app.OnStartup += (_, _) =>
{
    if (Gdk.Display.GetDefault() is not { } display)
        return;
    using var style = Gtk.CssProvider.New();
    style.LoadFromString("""
        .path-bar { padding: 0 3px; border-radius: 8px; background: alpha(currentColor, 0.08); }
        .path-bar button { min-width: 0; padding: 4px 7px; }
        .path-bar .current-crumb { font-weight: bold; }
        .files-folder-tree > row:not(:selected):hover {
            background-color: alpha(currentColor, 0.035);
        }
        .files-folder-tree > row:selected,
        .files-folder-tree > row:selected:hover,
        .files-folder-tree > row:selected:focus-within {
            background-color: alpha(@accent_bg_color, 0.28);
        }
        .files-grid { padding: 12px; }
        .files-list { padding: 0 24px; }
        /* The outer padding aligns the header and rows. Extend the list's rubberband area into the gutters. */
        .files-list > listview {
            margin: 0 -24px;
            min-width: 48px;
            padding: 16px 0 24px;
            border-spacing: 8px;
        }
        .files-list > listview > row {
            margin: 0 24px;
            min-height: 36px;
            border-radius: 9px;
        }
        .files-list > listview > row > cell { padding: 6px; }
        .files-list > header > button:not(:first-child),
        .files-list > listview > row > cell:not(:first-child) {
            padding-left: 10px;
            padding-right: 10px;
        }
        .file-drop-target {
            background-color: alpha(@accent_bg_color, 0.22);
            box-shadow: inset 0 0 0 2px @accent_bg_color;
            border-radius: 8px;
        }
        """);
    Gtk.StyleContext.AddProviderForDisplay(display, style, 600);

    // GTK draws Files' titlebar, so the compositor's window chrome does not style it.
    if (GtkWindowChrome.DecorationLayout is not null)
    {
        using var chromeStyle = Gtk.CssProvider.New();
        chromeStyle.LoadFromString("""
            /* Include libadwaita's spacing around the header and tab bar. */
            .files-toolbar > .top-bar,
            headerbar { background: #121212; color: #ededed; }
            """);
        Gtk.StyleContext.AddProviderForDisplay(display, chromeStyle, 600);
    }
};
app.OnActivate += (_, _) =>
{
    var window = new FileWindow(app, preferences, transfers);
    window.NewTab(FileSystem.Home);
    window.Window.Present();
};
app.OnCommandLine += (sender, args) =>
{
    var command = args.CommandLine;
    var locations = command.GetArguments(out _).Skip(1).Where(argument => argument != "--").ToArray();
    if (locations is ["--google-drive"])
    {
        var drive = new FileWindow(app, preferences, transfers);
        drive.NewTab(BrowserLocation.GoogleDriveRoot);
        drive.Window.Present();
        return 0;
    }
    if (locations.Length == 0)
    {
        app.Activate();
        return 0;
    }

    var window = new FileWindow(app, preferences, transfers);
    foreach (var location in locations)
        window.OpenArgument(command.CreateFileForArg(location));
    window.Window.Present();
    return 0;
};
return app.RunWithSynchronizationContext([FileWindow.ApplicationId, .. args]);
