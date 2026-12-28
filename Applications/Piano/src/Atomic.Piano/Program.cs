using Atomic.Piano;

Adw.Module.Initialize();
GLib.Functions.SetApplicationName("ATOMIC Piano");
var app = Adw.Application.New(PianoWindow.ApplicationId, Gio.ApplicationFlags.DefaultFlags);
app.OnStartup += (_, _) =>
{
    if (Gdk.Display.GetDefault() is not { } display)
        return;
    using var style = Gtk.CssProvider.New();
    style.LoadFromString("""
        button.piano-touch, menubutton.piano-touch > button {
            min-height: 48px;
            min-width: 48px;
            padding: 0 12px;
            font-size: 1.15em;
        }
        button.piano-icon, menubutton.piano-icon > button { padding: 0; }
        menubutton.piano-speed-button > button { min-width: 54px; padding: 0 8px; }
        button.piano-listen { min-width: 112px; }
        checkbutton.piano-speed-choice {
            min-height: 48px;
            min-width: 144px;
            padding: 0 10px;
            border-radius: 8px;
            font-size: 1.15em;
        }
        checkbutton.piano-speed-choice:hover { background-color: alpha(currentColor, 0.08); }
        .piano-song-title { font-size: 1.4em; }
        .piano-composer { font-size: 1.15em; }
        .piano-library-song .title { font-size: 1.15em; }
        .piano-library-song .subtitle { font-size: 1em; }
        button.piano-play { background-color: @success_bg_color; color: @success_fg_color; }
        button.piano-play:hover { background-color: shade(@success_bg_color, 1.12); }
        button.piano-play:active { background-color: shade(@success_bg_color, 0.9); }
        .piano-feedback-line { min-height: 1.65em; }
        .piano-wrong { color: @error_color; font-weight: bold; }
        """);
    Gtk.StyleContext.AddProviderForDisplay(display, style, 600);
};
PianoWindow? window = null;
app.OnActivate += (_, _) =>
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
};
return app.RunWithSynchronizationContext([PianoWindow.ApplicationId, .. args]);
