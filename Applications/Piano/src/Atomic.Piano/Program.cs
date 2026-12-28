using Atomic.Piano;

Adw.Module.Initialize();
GLib.Functions.SetApplicationName("ATOMIC Piano");
var app = Adw.Application.New(PianoWindow.ApplicationId, Gio.ApplicationFlags.HandlesCommandLine);
app.OnStartup += (_, _) =>
{
    if (Gdk.Display.GetDefault() is not { } display)
        return;
    using var style = Gtk.CssProvider.New();
    style.LoadFromString("""
        button.piano-touch, menubutton.piano-touch > button {
            min-height: 60px;
            min-width: 60px;
            padding: 0 14px;
            font-size: 1.25em;
        }
        button.piano-icon, menubutton.piano-icon > button { padding: 0; }
        menubutton.piano-speed-button > button { min-width: 60px; padding: 0 8px; }
        button.piano-listen { min-width: 120px; }
        checkbutton.piano-speed-choice {
            min-height: 60px;
            min-width: 160px;
            padding: 0 12px;
            border-radius: 8px;
            font-size: 1.25em;
        }
        checkbutton.piano-speed-choice:hover { background-color: alpha(currentColor, 0.08); }
        /* Keep the native single-choice semantics and keyboard navigation, but draw just a tick. */
        checkbutton.piano-speed-choice > radio {
            min-width: 22px;
            min-height: 22px;
            margin-left: 5px;
            margin-right: 5px;
            border: none;
            background: none;
            box-shadow: none;
            -gtk-icon-shadow: none;
            -gtk-icon-source: none;
            -gtk-icon-size: 22px;
        }
        checkbutton.piano-speed-choice > radio:checked {
            color: @accent_color;
            -gtk-icon-source: -gtk-icontheme("object-select-symbolic");
        }
        .piano-song-title { font-size: 1.55em; }
        .piano-composer { font-size: 1.2em; }
        .piano-library-song .title { font-size: 1.15em; }
        .piano-library-song .subtitle { font-size: 1em; }
        button.piano-play { background-color: @success_bg_color; color: @success_fg_color; }
        button.piano-play:hover { background-color: shade(@success_bg_color, 1.12); }
        button.piano-play:active { background-color: shade(@success_bg_color, 0.9); }
        .piano-feedback-line { min-height: 1.65em; }
        .piano-bar-navigator { background: #1b1a29; color: #e2dfed; border-radius: 10px; }
        menubutton.piano-bar-jump > button {
            min-height: 44px;
            padding: 0 5px;
            border-radius: 9px;
            font-weight: bold;
            background: #302641;
            color: #e9ddff;
        }
        menubutton.piano-bar-jump > button:hover { background: #47365f; }
        spinbutton.piano-bar-number, button.piano-bar-go { min-height: 42px; }
        .piano-wrong { color: @error_color; font-weight: bold; }
        """);
    Gtk.StyleContext.AddProviderForDisplay(display, style, 600);
};
PianoWindow? window = null;
PianoWindow PresentWindow()
{
    if (window is null)
    {
        window = new PianoWindow(app);
        window.Window.OnCloseRequest += (_, _) =>
        {
            window = null;
            return false;
        };
    }
    window.Window.Present();
    return window;
}
app.OnActivate += (_, _) => PresentWindow();
app.OnCommandLine += (sender, args) =>
{
    var command = args.CommandLine;
    var window = PresentWindow();
    if (command.GetArguments(out _).Skip(1).FirstOrDefault(argument => argument != "--") is { } path)
    {
        using var file = command.CreateFileForArg(path);
        _ = window.OpenMidiFile(file.GetPath());
    }
    return 0;
};
return app.RunWithSynchronizationContext([PianoWindow.ApplicationId, .. args]);
