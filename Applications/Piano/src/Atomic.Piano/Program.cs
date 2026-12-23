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
        .piano-panel { padding: 16px 20px; border-radius: 14px; background: alpha(currentColor, 0.055); }
        .piano-target { font-size: 42px; font-weight: 800; color: @accent_color; }
        .piano-complete { font-size: 34px; color: @success_color; }
        .piano-eyebrow { font-size: 11px; font-weight: 800; letter-spacing: 0.08em; }
        .piano-good { color: @success_color; font-weight: bold; }
        .piano-wrong { color: @error_color; font-weight: bold; }
        .piano-dot { min-width: 10px; min-height: 10px; border-radius: 6px; }
        .piano-blue { background: #3b94f7; }
        .piano-green { background: #33b078; }
        .piano-red { background: #d63847; }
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
