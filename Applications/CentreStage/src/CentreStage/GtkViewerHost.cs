using System.Runtime.InteropServices;
using Atomic.CentreStage.Core;
using Silk.NET.Windowing;

namespace Atomic.CentreStage;

/// <summary>GTK owns the surrounding chrome, not the GLFW window or its GL context.</summary>
internal sealed class GtkViewerHost : IDisposable
{
    private const string Gtk = "libgtk-3.so.0";
    private const string Gdk = "libgdk-3.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string Gio = "libgio-2.0.so.0";
    private const string Glib = "libglib-2.0.so.0";
    private const string X11 = "libX11.so.6";
    private const int Horizontal = 0;
    private const int Vertical = 1;
    private readonly IWindow _window;
    private readonly PresentationSettings _initial;
    private readonly Action _requestClose;
    private readonly List<Delegate> _callbacks = new();
    private readonly Dictionary<AppearanceControl, nint> _controls = new();
    private nint _top;
    private nint _header;
    private nint _sidebar;
    private nint _frameSection;
    private readonly nint[] _frameButtons = new nint[2];
    private readonly DemoAction?[] _frameActions = new DemoAction?[2];
    private IReadOnlyList<(DemoAction? Action, string Text, bool Enabled)>? _frameControls;
    private nint _socket;
    private nint _interfaceSettings;
    private int _gtkDarkPreference;
    private bool _sidebarVisible;
    private bool _embedded;
    private bool _updating;
    private bool _disposed;
    public Func<uint, bool>? KeyPressed { get; set; }
    public Action<DemoAction>? ActionRequested { get; set; }

    private GtkViewerHost(IWindow window, PresentationSettings initial, Action requestClose)
    {
        _window = window;
        _initial = initial;
        Settings = initial;
        _requestClose = requestClose;
    }

    public PresentationSettings Settings { get; private set; }

    public static GtkViewerHost? TryCreate(IWindow window, PresentationSettings initial, string title, Action requestClose)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(requestClose);
        // Do not even initialise GTK when GLFW selected a different native backend.
        if (!OperatingSystem.IsLinux() || window.Native?.X11 is not { } x11 || x11.Item1 == 0 || x11.Item2 == 0)
        {
            return null;
        }

        GtkViewerHost? host = null;
        try
        {
            if (gdk_display_get_default() == 0)
            {
                // GTK may otherwise select Wayland even though GLFW is using X11.
                gdk_set_allowed_backends("x11");
            }
            if (gtk_init_check(0, 0) == 0)
            {
                return null;
            }
            var display = gdk_display_get_default();
            if (display == 0 || g_type_check_instance_is_a(display, gdk_x11_display_get_type()) == 0)
            {
                return null;
            }
            var gtkXDisplay = gdk_x11_display_get_xdisplay(display);
            if (gtkXDisplay == 0 || Marshal.PtrToStringAnsi(XDisplayString(gtkXDisplay)) != Marshal.PtrToStringAnsi(XDisplayString(x11.Item1))
                || XDefaultScreen(gtkXDisplay) != XDefaultScreen(x11.Item1))
            {
                return null;
            }

            host = new GtkViewerHost(window, initial, requestClose);
            host.Build(title, x11.Item2);
            return host;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            Console.Error.WriteLine($"GTK viewer unavailable: {ex.Message}");
            host?.Dispose();
            return null;
        }
    }

    // GTK 3 does not automatically follow GNOME's newer colour-scheme setting.
    // Keep the GTK theme's normal light/dark variants in sync with it.
    private void ApplyDesktopColourScheme()
    {
        var source = g_settings_schema_source_get_default();
        var schema = source == 0 ? 0 : g_settings_schema_source_lookup(source, "org.gnome.desktop.interface", 1);
        if (schema == 0)
        {
            return;
        }
        try
        {
            if (g_settings_schema_has_key(schema, "color-scheme") == 0)
            {
                return;
            }
            _interfaceSettings = g_settings_new_full(schema, 0, 0);
        }
        finally
        {
            g_settings_schema_unref(schema);
        }
        if (_interfaceSettings == 0)
        {
            return;
        }
        var gtkSettings = gtk_settings_get_default();
        if (gtkSettings != 0)
        {
            g_object_get(gtkSettings, "gtk-application-prefer-dark-theme", out _gtkDarkPreference, 0);
        }
        Connect(_interfaceSettings, "changed::color-scheme", new NotifyCallback((_, _, _) => UpdateDesktopColourScheme()));
        UpdateDesktopColourScheme();
    }

    private void UpdateDesktopColourScheme()
    {
        var value = g_settings_get_string(_interfaceSettings, "color-scheme");
        if (value == 0)
        {
            return;
        }
        try
        {
            var preference = Marshal.PtrToStringUTF8(value);
            var dark = preference switch
            {
                "prefer-dark" => 1,
                "prefer-light" => 0,
                _ => _gtkDarkPreference,
            };
            var settings = gtk_settings_get_default();
            if (settings != 0)
            {
                g_object_set(settings, "gtk-application-prefer-dark-theme", dark, 0);
            }
        }
        finally
        {
            g_free(value);
        }
    }

    private void Build(string title, nuint xid)
    {
        ApplyDesktopColourScheme();
        _top = gtk_window_new(0);
        gtk_window_set_wmclass(_top, Program.DesktopAppId, Program.DesktopAppId);
        _header = gtk_header_bar_new();
        gtk_header_bar_set_show_close_button(_header, 1);
        if (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Split(':').Contains("ATOMIC") == true ||
            Environment.GetEnvironmentVariable("ATOMIC_SERVER_DECORATIONS") == "1")
        {
            gtk_header_bar_set_decoration_layout(_header, ":minimize,close");
        }
        gtk_window_set_titlebar(_top, _header);
        SetTitle(title);
        var size = _window.Size;
        var scale = Math.Max(1, gtk_widget_get_scale_factor(_top));
        gtk_window_set_default_size(_top, Math.Max(1, size.X / scale), Math.Max(1, size.Y / scale));
        if (Environment.GetEnvironmentVariable("CENTRESTAGE_WINDOW_POS")?.Split(',') is [var xs, var ys]
            && int.TryParse(xs, out var x) && int.TryParse(ys, out var y))
        {
            gtk_window_move(_top, x, y);
        }
        Connect(_top, "delete-event", new EventCallback((_, _, _) =>
        {
            try { _requestClose(); }
            catch (Exception ex) { Console.Error.WriteLine($"GTK close request failed: {ex.Message}"); }
            return 1; // Leave the GL window alive for the renderer's closing frame.
        }));

        Connect(_top, "key-press-event", new EventCallback((_, ev, _) =>
        {
            return gdk_event_get_keyval(ev, out var key) != 0 && KeyPressed?.Invoke(key) == true ? 1 : 0;
        }));

        var hamburger = gtk_button_new_from_icon_name("open-menu-symbolic", 1);
        gtk_widget_set_tooltip_text(hamburger, "Toggle side panel (F8)");
        gtk_header_bar_pack_end(_header, hamburger);
        Connect(hamburger, "clicked", new WidgetCallback((_, _) => ToggleSidebar()));

        var content = gtk_box_new(Horizontal, 0);
        gtk_container_add(_top, content);
        _socket = gtk_socket_new();
        gtk_widget_set_size_request(_socket, 1, 1);
        // GLFW can destroy its X window during Run's Reset. Keep our shell alive
        // until Dispose rather than letting GtkSocket's default handler destroy it.
        Connect(_socket, "plug-removed", new BoolCallback((_, _) => 1));
        gtk_box_pack_start(content, _socket, 1, 1, 0);

        _sidebar = gtk_scrolled_window_new(0, 0);
        gtk_scrolled_window_set_policy(_sidebar, 1, 1); // automatic scrollbars
        gtk_widget_set_size_request(_sidebar, 300, -1);
        gtk_widget_set_hexpand(_sidebar, 0);
        gtk_box_pack_start(content, _sidebar, 0, 1, 0);
        var panel = gtk_box_new(Vertical, 8);
        gtk_widget_set_margin_start(panel, 16);
        gtk_widget_set_margin_end(panel, 16);
        gtk_widget_set_margin_top(panel, 16);
        gtk_widget_set_margin_bottom(panel, 16);
        gtk_container_add(_sidebar, panel);
        // The seam's state controls (once drawn on the 3D view). Their labels
        // and sensitivity follow the seam's state; the section stays hidden
        // until the render loop supplies controls (SetFrameControls).
        _frameSection = gtk_box_new(Vertical, 8);
        gtk_box_pack_start(panel, _frameSection, 0, 0, 0);
        AddLabel(_frameSection, "Frame processing");
        for (var i = 0; i < _frameButtons.Length; ++i)
        {
            var slot = i;
            _frameButtons[i] = gtk_button_new_with_label("");
            gtk_box_pack_start(_frameSection, _frameButtons[i], 0, 0, 0);
            Connect(_frameButtons[i], "clicked", new WidgetCallback((_, _) =>
            {
                if (_frameActions[slot] is { } action)
                {
                    ActionRequested?.Invoke(action);
                }
            }));
        }
        AddLabel(panel, "Lighting");
        AddScale(panel, AppearanceControl.EnvironmentIntensity, "Environment", 2);
        AddScale(panel, AppearanceControl.EnvironmentRotation, "Rotation (degrees)", 0);
        AddScale(panel, AppearanceControl.Exposure, "Exposure (stops)", 2);
        AddLabel(panel, "Skin");
        AddLabel(panel, $"Material family: {Settings.SkinFamilies}");
        AddSwitch(panel, AppearanceControl.SubsurfaceScattering, "Subsurface scattering");
        AddScale(panel, AppearanceControl.SubsurfaceRadius, "Radius (model proportion)", 4);
        AddLabel(panel, "Diffuse only; reflections stay sharp");
        AddSwitch(panel, AppearanceControl.SpecularAntialiasing, "Specular antialiasing");
        AddLabel(panel, "Colour");
        AddScale(panel, AppearanceControl.Saturation, "Saturation", 2);
        var reset = gtk_button_new_with_label("Reset appearance");
        gtk_box_pack_start(panel, reset, 0, 0, 0);
        Connect(reset, "clicked", new WidgetCallback((_, _) => Reset()));
        SyncControls();

        gtk_widget_show_all(_top);
        gtk_widget_hide(_sidebar);
        gtk_widget_hide(_frameSection); // shown per state by SetFrameControls
        // A socket must be realised before adding the already-created foreign XID.
        gtk_socket_add_id(_socket, xid);
        if (gtk_socket_get_plug_window(_socket) == 0)
        {
            throw new InvalidOperationException("Could not embed the GLFW X11 window in GtkSocket.");
        }
        _embedded = true;

    }

    private static void AddLabel(nint panel, string text)
    {
        var label = gtk_label_new(text);
        gtk_label_set_xalign(label, 0);
        gtk_label_set_line_wrap(label, 1);
        gtk_box_pack_start(panel, label, 0, 0, 0);
    }

    private void AddScale(nint panel, AppearanceControl control, string label, int digits)
    {
        AddLabel(panel, label);
        var (min, max) = AppearanceControls.Range(control);
        // Environment overrides may exceed the normal interactive range; show
        // their real values rather than silently displaying a clamped value.
        var initial = control switch
        {
            AppearanceControl.EnvironmentIntensity => Settings.EnvironmentIntensity,
            AppearanceControl.EnvironmentRotation => Settings.EnvironmentRotation,
            AppearanceControl.Exposure => Settings.Exposure,
            AppearanceControl.SubsurfaceRadius => Settings.SubsurfaceRadius,
            AppearanceControl.Saturation => Settings.Saturation,
            _ => 0f,
        };
        min = Math.Min(min, initial);
        max = Math.Max(max, initial);
        var scale = gtk_scale_new_with_range(Horizontal, min, max, Math.Pow(10, -digits));
        gtk_scale_set_digits(scale, digits);
        gtk_scale_set_draw_value(scale, 1);
        gtk_range_set_round_digits(scale, -1); // Display precision must not quantise dragging.
        gtk_widget_set_hexpand(scale, 1);
        gtk_box_pack_start(panel, scale, 0, 0, 0);
        _controls.Add(control, scale);
        Connect(scale, "value-changed", new WidgetCallback((widget, _) =>
        {
            if (_updating) { return; }
            var value = (float)gtk_range_get_value(widget);
            Settings = control switch
            {
                AppearanceControl.EnvironmentIntensity => Settings with { EnvironmentIntensity = value },
                AppearanceControl.EnvironmentRotation => Settings with { EnvironmentRotation = value },
                AppearanceControl.Exposure => Settings with { Exposure = value },
                AppearanceControl.SubsurfaceRadius => Settings with { SubsurfaceRadius = value },
                AppearanceControl.Saturation => Settings with { Saturation = value },
                _ => Settings,
            };
        }));
    }

    private void AddSwitch(nint panel, AppearanceControl control, string label)
    {
        var row = gtk_box_new(Horizontal, 8);
        var text = gtk_label_new(label);
        gtk_label_set_xalign(text, 0);
        gtk_label_set_line_wrap(text, 1);
        gtk_box_pack_start(row, text, 1, 1, 0);
        var toggle = gtk_switch_new();
        gtk_widget_set_valign(toggle, 3); // GTK_ALIGN_CENTER
        gtk_box_pack_start(row, toggle, 0, 0, 0);
        gtk_box_pack_start(panel, row, 0, 0, 0);
        _controls.Add(control, toggle);
        Connect(toggle, "notify::active", new NotifyCallback((widget, _, _) =>
        {
            if (_updating) { return; }
            var on = gtk_switch_get_active(widget) != 0;
            Settings = control == AppearanceControl.SubsurfaceScattering
                ? Settings with { SubsurfaceScattering = on ? 0.65f : 0f }
                : Settings with { SpecularAntialiasing = on ? 1f : 0f };
        }));
    }

    private void Reset()
    {
        Settings = _initial;
        SyncControls();
    }

    private void SyncControls()
    {
        _updating = true;
        try
        {
            gtk_range_set_value(_controls[AppearanceControl.EnvironmentIntensity], Settings.EnvironmentIntensity);
            gtk_range_set_value(_controls[AppearanceControl.EnvironmentRotation], Settings.EnvironmentRotation);
            gtk_range_set_value(_controls[AppearanceControl.Exposure], Settings.Exposure);
            gtk_range_set_value(_controls[AppearanceControl.SubsurfaceRadius], Settings.SubsurfaceRadius);
            gtk_range_set_value(_controls[AppearanceControl.Saturation], Settings.Saturation);
            gtk_switch_set_active(_controls[AppearanceControl.SubsurfaceScattering], Settings.SubsurfaceScattering > 0f ? 1 : 0);
            gtk_switch_set_active(_controls[AppearanceControl.SpecularAntialiasing], Settings.SpecularAntialiasing > 0f ? 1 : 0);
        }
        finally { _updating = false; }
    }

    /// <summary>
    /// Mirrors the seam's state controls into the side-panel (called every
    /// frame; no-ops while unchanged). A null or empty list hides the section.
    /// </summary>
    public void SetFrameControls(IReadOnlyList<(DemoAction? Action, string Text, bool Enabled)>? controls)
    {
        if (_disposed)
        {
            return;
        }
        controls ??= Array.Empty<(DemoAction? Action, string Text, bool Enabled)>();
        if (_frameControls is { } previous)
        {
            var same = previous.Count == controls.Count;
            for (var i = 0; same && i < controls.Count; ++i)
            {
                same = previous[i] == controls[i];
            }
            if (same)
            {
                return;
            }
        }
        _frameControls = new List<(DemoAction? Action, string Text, bool Enabled)>(controls);
        Show(_frameSection, controls.Count > 0);
        for (var i = 0; i < _frameButtons.Length; ++i)
        {
            if (i >= controls.Count)
            {
                _frameActions[i] = null;
                Show(_frameButtons[i], false);
                continue;
            }
            var (action, text, enabled) = controls[i];
            _frameActions[i] = action;
            gtk_button_set_label(_frameButtons[i], text);
            gtk_widget_set_sensitive(_frameButtons[i], action is not null && enabled ? 1 : 0);
            Show(_frameButtons[i], true);
        }
    }

    /// <summary>
    /// Test hook: emit the first frame button's real "clicked" signal - the
    /// same handler entry point a GTK button press reaches, minus the OS
    /// pointer delivery (which stays a manual check).
    /// </summary>
    public bool ActivateFrameButton()
    {
        if (_disposed || _frameActions[0] is null)
        {
            return false;
        }
        g_signal_emit_by_name(_frameButtons[0], "clicked");
        return true;
    }

    private static void Show(nint widget, bool visible)
    {
        if (visible) { gtk_widget_show(widget); } else { gtk_widget_hide(widget); }
    }

    public bool CloseSidebar()
    {
        if (_disposed || !_sidebarVisible) { return false; }
        _sidebarVisible = false;
        gtk_widget_hide(_sidebar);
        return true;
    }

    public void ToggleSidebar()
    {
        if (_disposed) { return; }
        if (_sidebarVisible) { CloseSidebar(); }
        else { _sidebarVisible = true; gtk_widget_show(_sidebar); }
    }

    public void SetTitle(string title)
    {
        if (_disposed || _top == 0) { return; }
        gtk_window_set_title(_top, title);
        gtk_header_bar_set_title(_header, title);
    }

    public void Pump()
    {
        if (_disposed) { return; }
        // Bound the work even if a continuous event source is ready.
        for (var i = 0; i < 100 && gtk_events_pending() != 0; i++)
        {
            gtk_main_iteration_do(0);
        }
    }

    public void ToggleFullscreen()
    {
        if (_disposed) { return; }
        var native = gtk_widget_get_window(_top);
        if (native != 0 && (gdk_window_get_state(native) & (1 << 4)) != 0)
        {
            gtk_window_unfullscreen(_top);
        }
        else
        {
            gtk_window_fullscreen(_top);
        }
    }

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        if (_top != 0)
        {
            // If disposed before GLFW Reset, detach first: destroying the socket
            // must never destroy the renderer's still-live foreign X window.
            if (_embedded && _window.IsInitialized && _window.Native?.X11 is { } x11 && x11.Item1 != 0 && x11.Item2 != 0)
            {
                XReparentWindow(x11.Item1, x11.Item2, XDefaultRootWindow(x11.Item1), 0, 0);
                XSync(x11.Item1, 0);
            }
            gtk_widget_destroy(_top);
            _top = 0;
        }
        if (_interfaceSettings != 0)
        {
            g_object_unref(_interfaceSettings);
            _interfaceSettings = 0;
        }
        _callbacks.Clear();
        GC.SuppressFinalize(this);
    }

    private void Connect(nint widget, string signal, Delegate callback)
    {
        _callbacks.Add(callback);
        g_signal_connect_data(widget, signal, Marshal.GetFunctionPointerForDelegate(callback), 0, 0, 0);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void WidgetCallback(nint widget, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void NotifyCallback(nint widget, nint parameter, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EventCallback(nint widget, nint ev, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int BoolCallback(nint widget, nint data);

    [DllImport(Gio, CallingConvention = CallingConvention.Cdecl)] private static extern nint g_settings_schema_source_get_default();
    [DllImport(Gio, CallingConvention = CallingConvention.Cdecl)] private static extern nint g_settings_schema_source_lookup(nint source, [MarshalAs(UnmanagedType.LPUTF8Str)] string id, int recursive);
    [DllImport(Gio, CallingConvention = CallingConvention.Cdecl)] private static extern int g_settings_schema_has_key(nint schema, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [DllImport(Gio, CallingConvention = CallingConvention.Cdecl)] private static extern void g_settings_schema_unref(nint schema);
    [DllImport(Gio, CallingConvention = CallingConvention.Cdecl)] private static extern nint g_settings_new_full(nint schema, nint backend, nint path);
    [DllImport(Gio, CallingConvention = CallingConvention.Cdecl)] private static extern nint g_settings_get_string(nint settings, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [DllImport(Glib, CallingConvention = CallingConvention.Cdecl)] private static extern void g_free(nint pointer);
    [DllImport(GObject, CallingConvention = CallingConvention.Cdecl)] private static extern void g_object_unref(nint obj);
    [DllImport(GObject, CallingConvention = CallingConvention.Cdecl)] private static extern void g_object_get(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string property, out int value, nint terminator);
    [DllImport(GObject, CallingConvention = CallingConvention.Cdecl)] private static extern void g_object_set(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string property, int value, nint terminator);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_settings_get_default();
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern int gtk_init_check(nint argc, nint argv);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_window_new(int type);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_window_set_wmclass(nint window, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string windowClass);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_window_set_title(nint window, [MarshalAs(UnmanagedType.LPUTF8Str)] string title);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_window_set_titlebar(nint window, nint titlebar);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_window_set_default_size(nint window, int width, int height);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_window_move(nint window, int x, int y);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_window_fullscreen(nint window);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_window_unfullscreen(nint window);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_header_bar_new();
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_header_bar_set_title(nint bar, [MarshalAs(UnmanagedType.LPUTF8Str)] string title);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_header_bar_set_decoration_layout(nint bar, [MarshalAs(UnmanagedType.LPUTF8Str)] string layout);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_header_bar_set_show_close_button(nint bar, int show);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_header_bar_pack_end(nint bar, nint child);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_button_new_from_icon_name([MarshalAs(UnmanagedType.LPUTF8Str)] string name, int size);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_button_new_with_label([MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_button_set_label(nint button, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_box_new(int orientation, int spacing);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_box_pack_start(nint box, nint child, int expand, int fill, uint padding);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_container_add(nint container, nint widget);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_socket_new();
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_socket_add_id(nint socket, nuint window);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_socket_get_plug_window(nint socket);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_scrolled_window_new(nint horizontal, nint vertical);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_scrolled_window_set_policy(nint window, int horizontal, int vertical);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_label_new([MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_label_set_xalign(nint label, float alignment);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_label_set_line_wrap(nint label, int wrap);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_scale_new_with_range(int orientation, double min, double max, double step);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_scale_set_digits(nint scale, int digits);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_scale_set_draw_value(nint scale, int draw);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern double gtk_range_get_value(nint range);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_range_set_value(nint range, double value);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_range_set_round_digits(nint range, int digits);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_switch_new();
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern int gtk_switch_get_active(nint toggle);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_switch_set_active(nint toggle, int active);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_set_size_request(nint widget, int width, int height);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_set_margin_start(nint widget, int margin);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_set_margin_end(nint widget, int margin);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_set_margin_top(nint widget, int margin);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_set_margin_bottom(nint widget, int margin);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_set_tooltip_text(nint widget, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_set_hexpand(nint widget, int expand);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_set_sensitive(nint widget, int sensitive);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_set_valign(nint widget, int align);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_show_all(nint widget);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_show(nint widget);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_hide(nint widget);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern void gtk_widget_destroy(nint widget);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern int gtk_widget_get_scale_factor(nint widget);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gtk_widget_get_window(nint widget);
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern int gtk_events_pending();
    [DllImport(Gtk, CallingConvention = CallingConvention.Cdecl)] private static extern int gtk_main_iteration_do(int blocking);
    [DllImport(Gdk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gdk_display_get_default();
    [DllImport(Gdk, CallingConvention = CallingConvention.Cdecl)] private static extern void gdk_set_allowed_backends([MarshalAs(UnmanagedType.LPUTF8Str)] string backends);
    [DllImport(Gdk, CallingConvention = CallingConvention.Cdecl)] private static extern nuint gdk_x11_display_get_type();
    [DllImport(Gdk, CallingConvention = CallingConvention.Cdecl)] private static extern nint gdk_x11_display_get_xdisplay(nint display);
    [DllImport(Gdk, CallingConvention = CallingConvention.Cdecl)] private static extern int gdk_event_get_keyval(nint ev, out uint key);
    [DllImport(Gdk, CallingConvention = CallingConvention.Cdecl)] private static extern int gdk_window_get_state(nint window);
    [DllImport(GObject, CallingConvention = CallingConvention.Cdecl)] private static extern int g_type_check_instance_is_a(nint instance, nuint type);
    [DllImport(GObject, CallingConvention = CallingConvention.Cdecl)] private static extern nuint g_signal_connect_data(nint instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, nint callback, nint data, nint destroyData, int flags);
    [DllImport(GObject, CallingConvention = CallingConvention.Cdecl)] private static extern void g_signal_emit_by_name(nint instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(X11, CallingConvention = CallingConvention.Cdecl)] private static extern nint XDisplayString(nint display);
    [DllImport(X11, CallingConvention = CallingConvention.Cdecl)] private static extern int XDefaultScreen(nint display);
    [DllImport(X11, CallingConvention = CallingConvention.Cdecl)] private static extern nuint XDefaultRootWindow(nint display);
    [DllImport(X11, CallingConvention = CallingConvention.Cdecl)] private static extern int XReparentWindow(nint display, nuint window, nuint parent, int x, int y);
    [DllImport(X11, CallingConvention = CallingConvention.Cdecl)] private static extern int XSync(nint display, int discard);
}
