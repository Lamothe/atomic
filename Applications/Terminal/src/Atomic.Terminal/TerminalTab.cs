using System.Runtime.InteropServices;

namespace Atomic.Terminal;

internal sealed class TerminalTab
{
    private static readonly Vte.SpawnCallback SpawnFinished = FinishSpawn;
    private static readonly Vte.TerminalSignal Bell = (_, data) => FromSignal(data)?.FlashBell();
    private static readonly Vte.ChildSignal ChildExited = (_, _, data) => FromSignal(data)?.OnChildExited();
    private static readonly Vte.DestroySignal FreeSignal = (data, _) => GCHandle.FromIntPtr(data).Free();
    private static readonly uint[] AnsiColours =
    [
        0x241f31, 0xc01c28, 0x2ec27e, 0xf5c211, 0x1e78e4, 0x9841bb, 0x0ab9dc, 0xc0bfbc,
        0x5e5c64, 0xed333b, 0x57e389, 0xf8e45c, 0x51a1ff, 0xc061cb, 0x4fd2fd, 0xf6f5f4,
    ];
    private readonly string initialDirectory;
    private readonly Gio.Cancellable spawn = Gio.Cancellable.New();
    private readonly Gtk.Box flash = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
    private readonly Gtk.ScrolledWindow scroll = Gtk.ScrolledWindow.New();
    private readonly string[] command;
    private string? search;
    private int pid;
    private bool closed;
    private bool exited;

    internal TerminalTab(TerminalWindow owner, string directory, string? title, string[] command, Gio.Menu menu)
    {
        Owner = owner;
        initialDirectory = directory;
        CustomTitle = title;
        this.command = command;
        Widget = new Gtk.Widget(new Gtk.Internal.WidgetHandle(Vte.vte_terminal_new(), false));
        Widget.Hexpand = Widget.Vexpand = true;
        using var font = Pango.FontDescription.FromString("Adwaita Mono 11");
        Vte.vte_terminal_set_font(Handle, font.Handle.DangerousGetHandle());
        GC.KeepAlive(font);
        ApplyColours();
        Vte.vte_terminal_set_scrollback_lines(Handle, 10_000);
        Vte.vte_terminal_set_audible_bell(Handle, 0);
        Vte.vte_terminal_set_bold_is_bright(Handle, 0);
        Vte.vte_terminal_set_scroll_on_keystroke(Handle, 1);
        Vte.vte_terminal_set_scroll_on_output(Handle, 0);
        Vte.vte_terminal_set_backspace_binding(Handle, 2); // ASCII DEL
        Vte.vte_terminal_set_delete_binding(Handle, 3);    // CSI 3~
        Vte.vte_terminal_set_allow_hyperlink(Handle, 1);
        Vte.vte_terminal_search_set_wrap_around(Handle, 1);
        Vte.vte_terminal_set_context_menu_model(Handle, menu.Handle.DangerousGetHandle());
        AddLinks();

        scroll.HscrollbarPolicy = Gtk.PolicyType.Never;
        scroll.Child = Widget;
        Container = Gtk.Overlay.New();
        Container.Child = scroll;
        flash.Visible = flash.CanTarget = false;
        flash.AddCssClass("terminal-bell");
        Container.AddOverlay(flash);
        ConnectSignals();
        Widget.OnNotify += (_, args) =>
        {
            if (!closed && args.Pspec.GetName() == "window-title")
                Owner.UpdateTitle(this);
        };

        var wheel = Gtk.EventControllerScroll.New(Gtk.EventControllerScrollFlags.Vertical | Gtk.EventControllerScrollFlags.Discrete);
        wheel.PropagationPhase = Gtk.PropagationPhase.Capture;
        wheel.OnScroll += (_, args) =>
        {
            if (!wheel.GetCurrentEventState().HasFlag(Gdk.ModifierType.ControlMask) || args.Dy == 0)
                return false;
            Owner.Zoom(args.Dy < 0 ? 1 : -1);
            return true;
        };
        Container.AddController(wheel);
    }

    internal Gtk.Widget Widget { get; }
    internal Gtk.Overlay Container { get; }
    internal TerminalWindow Owner { get; set; }
    internal Adw.TabPage Page { get; set; } = null!;
    internal string? CustomTitle { get; set; }
    internal bool IsShell => command.Length == 0;
    internal string Title => CleanTitle(CustomTitle) ?? CleanTitle(Marshal.PtrToStringUTF8(Vte.vte_terminal_get_window_title(Handle))) ?? DefaultTitle();

    private string DefaultTitle()
    {
        if (!IsShell)
            return Path.GetFileName(command[0]);
        var directory = Directory;
        if (directory == SessionStore.Home)
            return "Home";
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        return name.Length == 0 ? "/" : name;
    }
    internal (int Width, int Height) CellSize => ((int)Vte.vte_terminal_get_char_width(Handle), (int)Vte.vte_terminal_get_char_height(Handle));
    internal bool Exited => exited;
    internal bool HasSelection => Vte.vte_terminal_get_has_selection(Handle) != 0;
    private nint Handle => Widget.Handle.DangerousGetHandle();

    // Use the actual local shell directory, not a path supplied by terminal output or SSH.
    internal string Directory
    {
        get
        {
            if (pid > 0)
            {
                try
                {
                    if (SessionStore.UsableDirectory(new FileInfo($"/proc/{pid}/cwd").LinkTarget) is { } cwd)
                        return cwd;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return SessionStore.UsableDirectory(initialDirectory) ?? SessionStore.Home;
        }
    }

    internal bool HasRunningCommand
    {
        get
        {
            if (exited || closed)
                return false;
            if (!IsShell)
                return true;
            if (pid <= 0)
                return false;
            var pty = Vte.vte_terminal_get_pty(Handle);
            var foreground = pty == 0 ? -1 : Vte.tcgetpgrp(Vte.vte_pty_get_fd(pty));
            if (foreground > 0 && foreground != pid)
                return true;
            try { return File.ReadAllText($"/proc/{pid}/task/{pid}/children").Any(char.IsAsciiDigit); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    private static TerminalTab? FromSignal(nint data) => (TerminalTab?)GCHandle.FromIntPtr(data).Target;

    private void ConnectSignals()
    {
        // GTK owns the signal closures; they must not keep a closed tab alive.
        Vte.ConnectBell(Handle, "bell", Bell, GCHandle.ToIntPtr(GCHandle.Alloc(this, GCHandleType.Weak)), FreeSignal, 0);
        Vte.ConnectChild(Handle, "child-exited", ChildExited, GCHandle.ToIntPtr(GCHandle.Alloc(this, GCHandleType.Weak)), FreeSignal, 0);
    }

    private void OnChildExited()
    {
        exited = true;
        pid = 0;
        if (!closed)
            Owner.ChildExited(this);
    }

    private static string? CleanTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;
        var clean = string.Concat(title.EnumerateRunes().Where(r => !System.Text.Rune.IsControl(r)).Take(180));
        return string.IsNullOrWhiteSpace(clean) ? null : clean;
    }

    private unsafe void ApplyColours()
    {
        var foreground = Vte.Colour.FromRgb(0xffffff);
        var background = Vte.Colour.FromRgb(0x1c1c1f);
        var palette = stackalloc Vte.Colour[AnsiColours.Length];
        for (var i = 0; i < AnsiColours.Length; i++)
            palette[i] = Vte.Colour.FromRgb(AnsiColours[i]);
        Vte.vte_terminal_set_colors(Handle, in foreground, in background, palette, (nuint)AnsiColours.Length);
    }

    internal void Start()
    {
        if (closed)
            return;
        var shell = Environment.GetEnvironmentVariable("SHELL");
        if (string.IsNullOrEmpty(shell) || !Path.IsPathFullyQualified(shell) || !File.Exists(shell))
            shell = Marshal.PtrToStringUTF8(Vte.vte_get_user_shell()) ?? "/bin/sh";
        using var argv = GLib.Internal.Utf8StringArrayNullTerminatedOwnedHandle.Create(IsShell ? [shell] : command);
        using var env = GLib.Internal.Utf8StringArrayNullTerminatedOwnedHandle.Create(["TERM_PROGRAM=atomic-terminal"]);
        var callbackData = GCHandle.Alloc(this);
        Vte.vte_terminal_spawn_async(Handle, 0, Directory, argv.DangerousGetHandle(), env.DangerousGetHandle(), Vte.SearchPath,
            0, 0, 0, -1, spawn.Handle.DangerousGetHandle(), SpawnFinished, GCHandle.ToIntPtr(callbackData));
    }

    private static void FinishSpawn(nint terminal, int pid, nint error, nint data)
    {
        var callbackData = GCHandle.FromIntPtr(data);
        var tab = (TerminalTab)callbackData.Target!;
        callbackData.Free();
        if (tab.closed || tab.exited)
            return;
        tab.pid = pid;
        if (error != 0)
        {
            tab.exited = true;
            tab.Owner.ShowError("Could not start the terminal", Vte.ErrorMessage(error));
        }
        else
            tab.Owner.UpdateTitle(tab);
    }

    internal void Close()
    {
        closed = true;
        spawn.Cancel();
        spawn.Dispose();
        // Unparent and release the VTE widget so it closes its own PTY.
        scroll.Child = null;
        Widget.Dispose();
    }

    private void FlashBell()
    {
        if (closed)
            return;
        if (!Page.Selected)
            Page.NeedsAttention = true;
        if (flash.Visible)
            return;
        flash.Visible = true;
        GLib.Functions.TimeoutAdd(0, 120, () => { flash.Visible = false; return false; });
    }

    private void AddLinks()
    {
        var regex = Vte.vte_regex_new_for_match("https?://[^\\s<>\"']+[^\\s<>\"'.,;:!?)\\]]", -1, Vte.Utf | Vte.Multiline | Vte.Caseless, out var error);
        if (regex == 0)
        {
            if (error != 0)
                Vte.g_error_free(error);
            return;
        }
        Vte.vte_terminal_match_add_regex(Handle, regex, 0);
        Vte.vte_regex_unref(regex);
        var click = Gtk.GestureClick.New();
        click.Button = 1;
        click.PropagationPhase = Gtk.PropagationPhase.Capture;
        click.OnPressed += (sender, args) =>
        {
            if (!click.GetCurrentEventState().HasFlag(Gdk.ModifierType.ControlMask))
                return;
            var address = Vte.vte_terminal_check_hyperlink_at(Handle, args.X, args.Y);
            if (address == 0)
                address = Vte.vte_terminal_check_match_at(Handle, args.X, args.Y, out _);
            if (address == 0)
                return;
            var text = Marshal.PtrToStringUTF8(address);
            Vte.g_free(address);
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host))
            {
                click.SetState(Gtk.EventSequenceState.Claimed);
                Owner.OpenLink(uri.AbsoluteUri);
            }
        };
        Widget.AddController(click);
    }

    internal void Copy() => Vte.vte_terminal_copy_clipboard_format(Handle, 1); // VTE_FORMAT_TEXT
    internal void Paste() => Vte.vte_terminal_paste_clipboard(Handle);
    internal void SelectAll() => Vte.vte_terminal_select_all(Handle);
    internal void Reset(bool clear) => Vte.vte_terminal_reset(Handle, 1, clear ? 1 : 0);
    internal void Zoom(int step) => Vte.vte_terminal_set_font_scale(Handle, Math.Pow(1.15, step));

    internal bool Find(string text, bool next)
    {
        if (text != search)
        {
            search = text;
            nint regex = 0;
            if (text.Length > 0)
            {
                // Quote the literal search text, including any embedded PCRE end-quote.
                regex = Vte.vte_regex_new_for_search("\\Q" + text.Replace("\\E", "\\E\\\\E\\Q") + "\\E", -1,
                    Vte.Utf | Vte.Multiline | Vte.Caseless, out var error);
                if (error != 0)
                    Vte.g_error_free(error);
            }
            Vte.vte_terminal_search_set_regex(Handle, regex, 0);
            if (regex != 0)
                Vte.vte_regex_unref(regex);
        }
        return text.Length != 0 && (next ? Vte.vte_terminal_search_find_next(Handle) : Vte.vte_terminal_search_find_previous(Handle)) != 0;
    }
}
