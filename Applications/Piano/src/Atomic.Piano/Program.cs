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
