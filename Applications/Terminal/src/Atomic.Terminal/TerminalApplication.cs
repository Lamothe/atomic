namespace Atomic.Terminal;

internal sealed class TerminalApplication
{
    internal const string Id = "local.atomic.Terminal";
    internal const string Name = "ATOMIC Terminal";
    private readonly List<TerminalWindow> windows = [];
    private readonly Dictionary<nint, TerminalTab> tabs = [];
    private readonly SessionStore? store;
    private SessionState? saved;
    private bool canRestore = true;

    internal TerminalApplication(bool separate)
    {
        if (!separate)
        {
            store = SessionStore.ForUser();
            saved = store.Load();
        }
        GtkApp = Adw.Application.New(Id, Gio.ApplicationFlags.HandlesCommandLine |
            (separate ? Gio.ApplicationFlags.NonUnique : Gio.ApplicationFlags.DefaultFlags));
        GtkApp.OnStartup += (_, _) =>
        {
            Adw.StyleManager.GetDefault().ColorScheme = Adw.ColorScheme.ForceDark;
            Shortcuts.Install(GtkApp);
            using var style = Gtk.CssProvider.New();
            style.LoadFromString("""
                /* Paint the spacing around the header, tabs and search bar too. */
                .terminal-window toolbarview > .top-bar { background: #2e2e32; color: #fff; }
                .terminal-window.atomic-chrome toolbarview > .top-bar { background: #121212; color: #ededed; }
                .terminal-window vte-terminal { padding: 6px 8px; }
                .terminal-bell { background: alpha(white, 0.16); }
                .terminal-search { padding: 5px 8px; }
                """);
            Gtk.StyleContext.AddProviderForDisplay(Gdk.Display.GetDefault()!, style, 600);
        };
        GtkApp.OnActivate += (_, _) => Open(new(false, null, null, false, false, []));
        GtkApp.OnCommandLine += (sender, args) =>
        {
            var command = args.CommandLine;
            var status = 0;
            try
            {
                Open(LaunchRequest.Parse(command.GetArguments(out _)[1..], command.GetCwd() ?? SessionStore.Home));
            }
            catch (ArgumentException error)
            {
                command.PrinterrLiteral($"{Name}: {error.Message}\n");
                status = 2;
            }
            // GirCore can retain the command-line object after this handler returns.
            // Finish the remote invocation without waiting for its finalisation.
            if (command.GetIsRemote())
            {
                command.SetExitStatus(status);
                command.Done();
            }
            return status;
        };
    }

    internal Adw.Application GtkApp { get; }

    internal TerminalWindow CreateWindow()
    {
        var window = new TerminalWindow(this);
        window.Window.AddCssClass("terminal-window");
        if (Atomic.Shared.WindowChrome.GtkWindowChrome.DecorationLayout is not null)
            window.Window.AddCssClass("atomic-chrome");
        windows.Add(window);
        return window;
    }

    internal void NewShellWindow(TerminalWindow source, string? directory)
    {
        var window = CreateWindow();
        window.NewTab(directory);
        window.SizeLike(source);
        window.Window.Present();
    }

    private void Open(LaunchRequest request)
    {
        var active = GtkApp.GetActiveWindow();
        var source = windows.FirstOrDefault(window => window.Window == active) ?? windows.LastOrDefault();
        var window = request.Tab && source is not null ? source : CreateWindow();
        if (!ReferenceEquals(window, source))
        {
            if (canRestore && request.CanRestore && saved is { Tabs.Length: > 0 } session)
                window.Restore(session);
            else
                window.NewTab(request.Directory, request.Title, request.Command);
            window.SizeLike(source, saved);
        }
        else
            window.NewTab(request.Directory ?? source!.CurrentDirectory, request.Title, request.Command);
        canRestore = false;
        if (request.Maximise)
            window.Window.Maximize();
        if (request.Fullscreen)
            window.Window.Fullscreen();
        window.Window.Present();
    }

    internal void Closing(TerminalWindow window)
    {
        windows.Remove(window);
        if (windows.Count == 0 && window.HadShell)
            store?.Save(window.Snapshot());
    }

    private static nint Key(Gtk.Widget widget) => widget.Handle.DangerousGetHandle();
    internal TerminalTab TabFor(Adw.TabPage page) => tabs[Key(page.Child!)];
    internal TerminalTab? FindTab(Adw.TabPage page) => page.Child is { } child ? tabs.GetValueOrDefault(Key(child)) : null;
    internal void AddTab(TerminalTab tab) => tabs.Add(Key(tab.Container), tab);
    internal void RemoveTab(TerminalTab tab)
    {
        tab.Close();
        tabs.Remove(Key(tab.Container));
    }
}
