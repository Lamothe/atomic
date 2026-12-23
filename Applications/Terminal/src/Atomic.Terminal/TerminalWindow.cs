using Atomic.Shared.WindowChrome;

namespace Atomic.Terminal;

internal sealed class TerminalWindow
{
    private readonly TerminalApplication app;
    private readonly Adw.TabView tabs = Adw.TabView.New();
    private readonly Adw.TabOverview overview = Adw.TabOverview.New();
    private readonly Adw.WindowTitle title = Adw.WindowTitle.New(TerminalApplication.Name, "");
    private readonly Gtk.MenuButton menu = Gtk.MenuButton.New();
    private readonly Gtk.MenuButton tabMenu = Gtk.MenuButton.New();
    private readonly Adw.ToastOverlay toasts = Adw.ToastOverlay.New();
    private readonly Gtk.Entry search = Gtk.Entry.New();
    private readonly Gtk.Box searchBar = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
    private readonly List<TabState> closedTabs = [];
    private readonly Gio.Menu terminalMenu;
    private Adw.TabPage? contextPage;
    private Adw.AlertDialog? confirmation;
    private bool approved;
    private bool closing;
    private int zoom;

    internal TerminalWindow(TerminalApplication app)
    {
        this.app = app;
        Window = Adw.ApplicationWindow.New(app.GtkApp);
        Window.Title = TerminalApplication.Name;
        Window.IconName = TerminalApplication.Id;
        tabs.Shortcuts = 0;
        tabs.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() != "selected-page" || Active is not { } active)
                return;
            active.Page.NeedsAttention = false;
            UpdateTitle(active);
            if (searchBar.Visible)
                Find(false);
            else if (!overview.Open)
                active.Widget.GrabFocus();
        };
        tabs.OnClosePage += (_, args) =>
        {
            var tab = app.TabFor(args.Page);
            if (!approved && tab.HasRunningCommand)
                Confirm("Close this tab?", "A command is still running in this tab.",
                    yes => FinishCloseTab(tab, yes));
            else
                FinishCloseTab(tab, true);
            return true;
        };
        tabs.OnPageDetached += (_, _) =>
        {
            if (tabs.NPages == 0 && !closing)
                GLib.Functions.IdleAdd(0, () => { if (tabs.NPages == 0 && !closing) Window.Close(); return false; });
        };
        tabs.OnPageAttached += (_, args) =>
        {
            var tab = app.TabFor(args.Page);
            tab.Owner = this;
            HadShell |= tab.IsShell;
            tab.Page = args.Page;
            tab.Zoom(zoom);
        };
        tabs.OnCreateWindow += (_, _) =>
        {
            var window = app.CreateWindow();
            window.SizeLike(this);
            window.Window.Present();
            return window.tabs;
        };
        Window.OnCloseRequest += (_, _) => CloseWindow();

        AddActions();
        using var primary = Menu(
            [("New Tab", "new-tab"), ("New Window", "new-window"), ("Reopen Closed Tab", "reopen-tab")],
            [("Find…", "find"), ("Zoom In", "zoom-in"), ("Zoom Out", "zoom-out"), ("Original Size", "zoom-reset"), ("Full Screen", "fullscreen")],
            [("Keyboard Shortcuts", "shortcuts")]);
        using var tabActions = Menu(
            [("Rename Tab…", "rename-tab"), ("Move Tab to New Window", "detach-tab")],
            [("Close Other Tabs", "close-other-tabs"), ("Close Tab", "close-context-tab")]);
        terminalMenu = Menu(
            [("Copy", "copy"), ("Paste", "paste"), ("Select All", "select-all")],
            [("Find…", "find"), ("Reset", "reset"), ("Reset and Clear", "reset-clear")]);
        tabs.MenuModel = tabActions;
        tabs.OnSetupMenu += (_, args) => contextPage = args.Page;
        var header = Adw.HeaderBar.New();
        if (GtkWindowChrome.DecorationLayout is { } layout)
            header.DecorationLayout = layout;
        header.TitleWidget = title;
        header.PackStart(IconButton("tab-new-symbolic", "New Tab", "new-tab"));
        tabMenu.IconName = "pan-down-symbolic";
        tabMenu.TooltipText = "Tab Menu";
        tabMenu.MenuModel = tabActions;
        header.PackStart(tabMenu);
        menu.IconName = "open-menu-symbolic";
        menu.TooltipText = "Main Menu";
        menu.MenuModel = primary;
        header.PackEnd(menu);
        var tabButton = Adw.TabButton.New();
        tabButton.View = tabs;
        tabButton.TooltipText = "Tab Overview";
        tabButton.OnClicked += (_, _) => overview.Open = !overview.Open;
        header.PackEnd(tabButton);

        var bar = Adw.TabBar.New();
        bar.View = tabs;
        bar.Autohide = true;
        bar.ExpandTabs = false;
        var toolbar = Adw.ToolbarView.New();
        toolbar.AddTopBar(header);
        toolbar.AddTopBar(bar);
        BuildSearchBar();
        toolbar.AddTopBar(searchBar);
        toolbar.Content = tabs;
        overview.View = tabs;
        overview.Child = toolbar;
        overview.EnableNewTab = true;
        overview.OnCreateTab += (_, _) => NewTab(Active?.Directory).Page;
        toasts.Child = overview;
        Window.Content = toasts;
    }

    internal Adw.ApplicationWindow Window { get; }
    internal string? CurrentDirectory => Active?.Directory;
    internal bool HadShell { get; private set; }
    private TerminalTab? Active => tabs.SelectedPage is { } page ? app.TabFor(page) : null;
    private TerminalTab? ContextTab => (contextPage is { } page ? app.FindTab(page) : null) ?? Active;
    private IEnumerable<TerminalTab> OrderedTabs => Enumerable.Range(0, tabs.NPages).Select(i => app.TabFor(tabs.GetNthPage(i)));

    internal TerminalTab NewTab(string? directory, string? customTitle = null, string[]? command = null)
    {
        var tab = new TerminalTab(this, SessionStore.UsableDirectory(directory) ?? SessionStore.Home, customTitle, command ?? [], terminalMenu);
        app.AddTab(tab);
        HadShell |= tab.IsShell;
        tab.Page = tabs.Append(tab.Container);
        tabs.SelectedPage = tab.Page;
        searchBar.Visible = false;
        tab.Widget.GrabFocus();
        UpdateTitle(tab);
        // Let GTK allocate the initial grid before VTE starts the shell.
        GLib.Functions.IdleAdd(200, () => { tab.Start(); return false; });
        return tab;
    }

    internal void Restore(SessionState session)
    {
        foreach (var tab in session.Tabs)
            NewTab(tab.Directory, tab.Title);
        if (tabs.NPages != 0)
            tabs.SelectedPage = tabs.GetNthPage(session.Selected);
    }

    internal void SizeLike(TerminalWindow? source, SessionState? session = null)
    {
        var (cellWidth, cellHeight) = Active?.CellSize ?? (9, 18);
        int width = 212 * Math.Max(cellWidth, 8) + 22, height = 51 * Math.Max(cellHeight, 16) + 60;
        if (session is { Width: > 0, Height: > 0 })
            (width, height) = (session.Width, session.Height);
        if (source is not null)
            source.Window.GetDefaultSize(out width, out height);
        var display = Window.GetDisplay();
        var monitor = source?.Window.GetSurface() is { } surface ? display.GetMonitorAtSurface(surface) : null;
        monitor ??= display.GetMonitors().GetObject(0) as Gdk.Monitor;
        if (monitor is not null)
        {
            monitor.GetGeometry(out var area);
            width = Math.Min(width, Math.Max(320, area.Width - 40));
            height = Math.Min(height, Math.Max(200, area.Height - 112));
        }
        Window.SetDefaultSize(Math.Max(320, width), Math.Max(200, height));
    }

    internal SessionState Snapshot()
    {
        Window.GetDefaultSize(out var width, out var height);
        var selected = Active;
        var shellTabs = OrderedTabs.Where(tab => tab.IsShell && !tab.Exited).Take(64).ToArray();
        return new(width, height, shellTabs.Select(tab => new TabState(tab.Directory, tab.CustomTitle)).ToArray(),
            Math.Max(0, Array.IndexOf(shellTabs, selected)));
    }

    private bool CloseWindow()
    {
        if (!approved && OrderedTabs.Any(tab => tab.HasRunningCommand))
        {
            Confirm("Close this window?", "Commands are still running in this window.", yes =>
            {
                if (!yes)
                    return;
                approved = true;
                Window.Close();
            });
            return true;
        }
        closing = true;
        app.Closing(this);
        foreach (var tab in OrderedTabs.ToArray())
            app.RemoveTab(tab);
        return false;
    }

    private void FinishCloseTab(TerminalTab tab, bool yes)
    {
        if (yes && !closing)
        {
            if (tab.IsShell)
            {
                closedTabs.Add(new(tab.Directory, tab.CustomTitle));
                if (closedTabs.Count > 32)
                    closedTabs.RemoveAt(0);
            }
            // Closing the final tab should remember the dimensions, but not reopen that tab.
            tabs.ClosePageFinish(tab.Page, true);
            app.RemoveTab(tab);
        }
        else if (!closing)
            tabs.ClosePageFinish(tab.Page, false);
    }

    internal void ChildExited(TerminalTab tab) => tabs.ClosePage(tab.Page);

    private void Confirm(string heading, string body, Action<bool> result)
    {
        if (confirmation is not null)
        {
            result(false);
            return;
        }
        var dialog = confirmation = Adw.AlertDialog.New(heading, body);
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("close", "Close");
        dialog.DefaultResponse = dialog.CloseResponse = "cancel";
        dialog.SetResponseAppearance("close", Adw.ResponseAppearance.Destructive);
        dialog.OnResponse += (_, args) => { confirmation = null; result(args.Response == "close"); };
        dialog.Present(Window);
    }

    internal void UpdateTitle(TerminalTab tab)
    {
        if (tab.Page is not { } page)
            return;
        var text = tab.Title;
        page.Title = text;
        page.Tooltip = GLib.Functions.MarkupEscapeText(text, -1);
        if (page.Selected)
        {
            title.Subtitle = text;
            Window.Title = $"{TerminalApplication.Name} — {text}";
        }
    }

    private void Rename(TerminalTab tab)
    {
        var dialog = Adw.AlertDialog.New("Rename Tab", "Leave blank to use the shell title.");
        var entry = Gtk.Entry.New();
        entry.SetText(tab.CustomTitle ?? "");
        entry.MaxLength = 180;
        entry.ActivatesDefault = true;
        dialog.ExtraChild = entry;
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("rename", "Rename");
        dialog.DefaultResponse = "rename";
        dialog.CloseResponse = "cancel";
        dialog.OnResponse += (_, args) =>
        {
            if (args.Response != "rename")
                return;
            tab.CustomTitle = entry.GetText().Trim();
            UpdateTitle(tab);
        };
        dialog.Present(Window);
        entry.GrabFocus();
    }

    internal void Zoom(int step)
    {
        zoom = step == 0 ? 0 : Math.Clamp(zoom + step, -5, 6);
        foreach (var tab in OrderedTabs)
            tab.Zoom(zoom);
    }

    private void BuildSearchBar()
    {
        searchBar.AddCssClass("terminal-search");
        searchBar.Visible = false;
        search.Hexpand = true;
        search.PlaceholderText = "Find in terminal";
        search.SetIconFromIconName(Gtk.EntryIconPosition.Primary, "edit-find-symbolic");
        search.OnChanged += (_, _) => Find(false);
        var keys = Gtk.EventControllerKey.New();
        keys.PropagationPhase = Gtk.PropagationPhase.Capture;
        keys.OnKeyPressed += (_, args) =>
        {
            switch (args.Keyval)
            {
                case Gdk.Constants.KEY_Escape: HideSearch(); return true;
                case Gdk.Constants.KEY_Return or Gdk.Constants.KEY_KP_Enter:
                    Find(!args.State.HasFlag(Gdk.ModifierType.ShiftMask));
                    return true;
                default: return false;
            }
        };
        search.AddController(keys);
        searchBar.Append(search);
        searchBar.Append(IconButton("go-up-symbolic", "Previous Match", "find-previous"));
        searchBar.Append(IconButton("go-down-symbolic", "Next Match", "find-next"));
        searchBar.Append(IconButton("window-close-symbolic", "Close Search", "hide-search"));
    }

    private void Find(bool next)
    {
        if (!searchBar.Visible)
            return;
        var text = search.GetText();
        if (Active?.Find(text, next) == false && text.Length > 0)
            search.AddCssClass("error");
        else
            search.RemoveCssClass("error");
    }

    private void HideSearch()
    {
        searchBar.Visible = false;
        Active?.Find("", true);
        Active?.Widget.GrabFocus();
    }

    internal void ShowError(string heading, string body)
    {
        var dialog = Adw.AlertDialog.New(heading, body);
        dialog.AddResponse("ok", "OK");
        dialog.Present(Window);
    }

    internal async void OpenLink(string uri)
    {
        try { using var launcher = Gtk.UriLauncher.New(uri); await launcher.LaunchAsync(Window); }
        catch (Exception error) { if (!closing) ShowError("Could not open link", error.Message); }
    }

    private void AddActions()
    {
        Action("new-tab", () => { NewTab(Active?.Directory); overview.Open = false; });
        Action("new-window", () => app.NewShellWindow(this, Active?.Directory));
        Action("close-window", Window.Close);
        Action("close-tab", () => { if (Active is { } tab) tabs.ClosePage(tab.Page); });
        Action("reopen-tab", () =>
        {
            if (closedTabs.Count == 0)
                return;
            var tab = closedTabs[^1];
            closedTabs.RemoveAt(closedTabs.Count - 1);
            NewTab(tab.Directory, tab.Title);
        });
        Action("previous-tab", () => { if (!tabs.SelectPreviousPage() && tabs.NPages > 1) tabs.SelectedPage = tabs.GetNthPage(tabs.NPages - 1); });
        Action("next-tab", () => { if (!tabs.SelectNextPage() && tabs.NPages > 1) tabs.SelectedPage = tabs.GetNthPage(0); });
        Action("move-left", () => { if (tabs.SelectedPage is { } page) tabs.ReorderBackward(page); });
        Action("move-right", () => { if (tabs.SelectedPage is { } page) tabs.ReorderForward(page); });
        for (var i = 0; i < 10; i++)
        {
            var index = i;
            Action($"tab-{i + 1}", () => { if (index < tabs.NPages) tabs.SelectedPage = tabs.GetNthPage(index); });
        }
        Action("overview", () => overview.Open = !overview.Open);
        Action("main-menu", menu.Popup);
        Action("tab-menu", tabMenu.Popup);
        Action("shortcuts", () => Shortcuts.Show(Window));
        Action("close-context-tab", () => { if (ContextTab is { } tab) tabs.ClosePage(tab.Page); });
        Action("rename-tab", () => { if (ContextTab is { } tab) Rename(tab); });
        Action("detach-tab", () =>
        {
            if (tabs.NPages < 2 || ContextTab is not { } tab)
                return;
            var target = app.CreateWindow();
            target.SizeLike(this);
            tabs.TransferPage(tab.Page, target.tabs, 0);
            target.Window.Present();
        });
        Action("close-other-tabs", () =>
        {
            if (ContextTab is not { } tab)
                return;
            var others = OrderedTabs.Where(other => other != tab).ToArray();
            if (!others.Any(other => other.HasRunningCommand))
                tabs.CloseOtherPages(tab.Page);
            else
                Confirm("Close other tabs?", "Commands are still running in the other tabs.", yes =>
                {
                    if (!yes)
                        return;
                    approved = true;
                    tabs.CloseOtherPages(tab.Page);
                    approved = false;
                });
        });
        Action("copy", () =>
        {
            if (Active is not { HasSelection: true } tab)
                return;
            tab.Copy();
            var toast = Adw.Toast.New("Copied to Clipboard");
            toast.Timeout = 2;
            toasts.AddToast(toast);
        });
        Action("paste", () => Active?.Paste());
        Action("select-all", () => Active?.SelectAll());
        Action("reset", () => Active?.Reset(false));
        Action("reset-clear", () => Active?.Reset(true));
        Action("find", () => { overview.Open = false; searchBar.Visible = true; search.GrabFocus(); });
        Action("find-next", () => Find(true));
        Action("find-previous", () => Find(false));
        Action("hide-search", HideSearch);
        Action("zoom-in", () => Zoom(1));
        Action("zoom-out", () => Zoom(-1));
        Action("zoom-reset", () => Zoom(0));
        Action("fullscreen", () => { if (Window.IsFullscreen()) Window.Unfullscreen(); else Window.Fullscreen(); });
    }

    private void Action(string name, Action invoke)
    {
        var action = Gio.SimpleAction.New(name, null);
        action.OnActivate += (_, _) => invoke();
        Window.AddAction(action);
    }

    private static Gtk.Button IconButton(string icon, string tooltip, string action)
    {
        var button = Gtk.Button.NewFromIconName(icon);
        button.TooltipText = tooltip;
        button.ActionName = $"win.{action}";
        return button;
    }

    private static Gio.Menu Menu(params (string Label, string Action)[][] sections)
    {
        var menu = Gio.Menu.New();
        foreach (var section in sections)
        {
            using var group = Gio.Menu.New();
            foreach (var (label, action) in section)
                group.Append(label, $"win.{action}");
            menu.AppendSection(null, group);
        }
        return menu;
    }
}
