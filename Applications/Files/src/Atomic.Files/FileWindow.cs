using Atomic.Drive;
using System.Diagnostics;
using Atomic.Shared.WindowChrome;

namespace Atomic.Files;

internal sealed class FileWindow
{
    public const string ApplicationId = "atomic.files";
    private readonly Adw.Application application;
    private readonly Preferences preferences;
    private readonly FileTransfers transfers;
    private readonly TransferPanel transferPanel;
    private readonly Adw.OverlaySplitView split = Adw.OverlaySplitView.New();
    private readonly Adw.TabView tabs = Adw.TabView.New();
    private readonly Dictionary<Adw.TabPage, BrowserTab> browsers = [];
    private readonly Dictionary<string, Gio.SimpleAction> selectionActions = [];
    private readonly FolderTree tree;
    private readonly Gio.VolumeMonitor volumes = Gio.VolumeMonitor.Get();
    private readonly UnixMountMonitor unixMounts = new();
    private readonly HashSet<string> openingVolumes = new(StringComparer.Ordinal);
    private readonly Gio.Cancellable volumeRequests = Gio.Cancellable.New();
    private readonly Gtk.Box breadcrumbs = Gtk.Box.New(Gtk.Orientation.Horizontal, 2);
    private readonly Gtk.MenuButton locationMenu = Gtk.MenuButton.New();
    private readonly string? consoleProgram = FindTerminal();
    private readonly Gtk.Stack path = Gtk.Stack.New();
    private readonly Gtk.Entry address = Gtk.Entry.New();
    private readonly Gtk.SearchEntry search = Gtk.SearchEntry.New();
    private readonly FindFiltersPopover findFilters;
    private readonly Gtk.Entry server = Gtk.Entry.New();
    private readonly Gtk.Box networkBar = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
    private readonly Adw.ToastOverlay toasts = Adw.ToastOverlay.New();
    private readonly Gtk.Label selectionStatus = Widgets.EllipsizedLabel();
    private readonly Gtk.Button back;
    private readonly Gtk.Button forward;
    private readonly Gtk.Button viewButton;
    private readonly Gtk.MenuButton viewOptions = Gtk.MenuButton.New();
    private readonly Gtk.Button findButton;
    private readonly Gtk.Button sidebarButton;
    private readonly Gtk.MenuButton mainMenu = Gtk.MenuButton.New();
    private readonly Gio.Menu iconSizeMenu = Gio.Menu.New();
    private readonly Gio.Menu savedLocations = Gio.Menu.New();
    private readonly Gio.Menu currentFolderBookmark = Gio.Menu.New();
    private readonly Gio.Settings? desktopInterface;
    private bool? iconSizeMenuForList;
    private readonly FileClipboard clipboard;
    private Gtk.PopoverMenu? contextMenu;
    private bool closed;
    private bool mutating;
    private int addressRequests;

    public FileWindow(Adw.Application app, Preferences preferences, FileTransfers transfers)
    {
        application = app;
        this.preferences = preferences;
        this.transfers = transfers;
        Window = Adw.ApplicationWindow.New(app);
        transferPanel = new TransferPanel(transfers);
        transfers.Finished += OnTransferFinished;
        Window.Title = "ATOMIC Files";
        Window.SetDefaultSize(930, 590);
        Window.SetSizeRequest(360, 320);
        clipboard = new FileClipboard(Window.GetClipboard());
        if (Gio.SettingsSchemaSource.GetDefault()?.Lookup("org.gnome.desktop.interface", true) is { } schema &&
            schema.HasKey("clock-format"))
        {
            desktopInterface = Gio.Settings.NewFull(schema, null, null);
            desktopInterface.OnChanged += OnDesktopInterfaceChanged;
        }

        tree = new FolderTree(preferences, location => Navigate(location), TransferDropped, OpenVolume, RemoveMount, ShowTreeContext, Notify);
        GoogleDriveBrowser.AccountChanged += tree.ResetDrive;
        findFilters = new FindFiltersPopover(Window, ApplyFindFilters);
        back = Widgets.IconButton("go-previous-symbolic", "Back", () => Active?.Step(-1));
        forward = Widgets.IconButton("go-next-symbolic", "Forward", () => Active?.Step(1));
        viewButton = Widgets.IconButton("view-list-symbolic", "List View", ToggleView);
        findButton = Widgets.IconButton("edit-find-symbolic", "Find Files (Ctrl+F)", () =>
        {
            if (path.VisibleChildName == "search")
                StopSearch();
            else
                ShowSearch();
        });
        sidebarButton = Widgets.IconButton("sidebar-show-symbolic", "Show or Hide Sidebar",
            () => split.ShowSidebar = !split.ShowSidebar);
        sidebarButton.Visible = false;

        SetupActions();
        SetupSidebar();
        SetupContent();
        toasts.Child = split;
        Window.Content = toasts;

        var narrow = Adw.Breakpoint.New(Adw.BreakpointCondition.Parse("max-width: 682sp"));
        narrow.OnApply += (_, _) =>
        {
            split.Collapsed = true;
            split.ShowSidebar = false;
            sidebarButton.Visible = true;
        };
        narrow.OnUnapply += (_, _) =>
        {
            split.Collapsed = false;
            split.ShowSidebar = true;
            sidebarButton.Visible = false;
        };
        Window.AddBreakpoint(narrow);
        preferences.Changed += ApplyPreferences;
        unixMounts.Changed += RefreshMounts;
        volumes.OnDriveChanged += OnDriveChanged;
        volumes.OnVolumeAdded += OnVolumeAdded;
        volumes.OnVolumeChanged += OnVolumeChanged;
        volumes.OnVolumeRemoved += OnVolumeRemoved;
        volumes.OnMountAdded += OnMountAdded;
        volumes.OnMountChanged += OnMountChanged;
        volumes.OnMountRemoved += OnMountRemoved;
        Window.OnCloseRequest += (_, _) =>
        {
            closed = true;
            GoogleDriveBrowser.AccountChanged -= tree.ResetDrive;
            tree.Dispose();
            transferPanel.Dispose();
            transfers.Finished -= OnTransferFinished;
            CloseContext();
            preferences.Changed -= ApplyPreferences;
            if (desktopInterface is not null)
                desktopInterface.OnChanged -= OnDesktopInterfaceChanged;
            unixMounts.Dispose();
            volumes.OnDriveChanged -= OnDriveChanged;
            volumes.OnVolumeAdded -= OnVolumeAdded;
            volumes.OnVolumeChanged -= OnVolumeChanged;
            volumes.OnVolumeRemoved -= OnVolumeRemoved;
            volumeRequests.Cancel();
            volumes.OnMountAdded -= OnMountAdded;
            volumes.OnMountChanged -= OnMountChanged;
            volumes.OnMountRemoved -= OnMountRemoved;
            foreach (var tab in browsers.Values)
                tab.Detach();
            return false;
        };
        ApplyPreferences();
        RefreshMounts();
    }

    public Adw.ApplicationWindow Window { get; }

    public bool Uses24HourClock => desktopInterface?.GetString("clock-format") != "12h";

    private BrowserTab? Active => tabs.SelectedPage is { } page ? browsers.GetValueOrDefault(page) : null;

    public void NewTab(Gio.File location) => NewTab(new BrowserLocation(location));

    private void NewTabHere() => NewTab(Active?.Current ?? new BrowserLocation(FileSystem.Home));

    public void NewTab(BrowserLocation location)
    {
        var tab = new BrowserTab(this, preferences);
        var page = tabs.Append(tab.Widget);
        browsers.Add(page, tab);
        tabs.SelectedPage = page;
        tab.Navigate(location);
    }

    public void OpenArgument(Gio.File location)
    {
        if (Uri.TryCreate(location.GetUri(), UriKind.Absolute, out var address) && address.UserInfo.Contains(':'))
        {
            NewTab(FileSystem.Home);
            Notify("Enter the password when prompted instead of putting it in the address.");
            return;
        }
        if (location.GetPath() is { } filePath && System.IO.File.Exists(filePath))
        {
            NewTab(location.GetParent() ?? FileSystem.Home);
            OpenFile(location, alwaysAsk: false);
            return;
        }

        NewTab(location);
    }

    public void LocationChanged(BrowserTab tab)
    {
        var name = tab.Current.Label;
        if (tabs.GetPage(tab.Widget) is { } page)
            page.Title = name;
        if (tab != Active)
            return;

        var location = tab.Location;
        Window.Title = $"{name} — ATOMIC Files";
        path.VisibleChildName = "path";
        search.SetText("");
        search.PlaceholderText = $"Find in {name}";
        UpdateBreadcrumbs(tab);
        back.Sensitive = tab.CanBack;
        forward.Sensitive = tab.CanForward;
        networkBar.Visible = location.HasUriScheme("network");
        findFilters.ContentMatching = !tab.IsGoogleDrive;
        tree.Follow(tab.Current);
        UpdateCurrentFolderBookmark();
        UpdateSelection(tab);
    }

    public void UpdateSelection(BrowserTab tab)
    {
        if (tab != Active)
            return;
        var entries = tab.Selected();
        var count = entries.Length;
        var inTrash = tab.Location.HasUriScheme("trash");
        var editable = !tab.IsVirtual;
        var drive = tab.Drive;
        var ready = drive?.Ready == true;
        var canWrite = drive?.CanWrite == true;
        var downloadable = tab.IsGoogleDrive && count == 1 && GoogleDriveItems.IsDownloadable(entries[0]);
        var archive = ArchiveOperation(tab, entries);
        var label = count switch
        {
            _ when drive is { Busy: true, Loading: false } => "Working with Google Drive…",
            0 when tab.SearchInProgress => tab.Count == 0 ? "Searching…" : $"{tab.Count:N0} matches · Searching…",
            0 => tab.Count == 1 ? "1 item" : $"{tab.Count:N0} items",
            1 => $"“{entries[0].GetDisplayName()}” selected",
            _ => $"{count:N0} items selected"
        };

        if (drive is { Connected: true, Busy: false })
            label += " · Google Drive";
        selectionStatus.SetText(label);
        var canOpen = count > 0 && (!tab.IsGoogleDrive || ready);
        Enable("open", canOpen);
        Enable("open-with", count == 1 && (tab.IsGoogleDrive ? ready && downloadable : !FileSystem.IsDirectory(entries[0])));
        Enable("open-tab", count == 1 && FileSystem.IsDirectory(entries[0]) && (!tab.IsGoogleDrive || ready));
        Enable("drive-account", drive?.CanManageConnection == true);
        Enable("drive-test", canWrite);
        Enable("drive-upload", canWrite);
        Enable("drive-download", ready && downloadable);
        Enable("drive-replace", canWrite && downloadable);
        Enable("extract", archive == ZipOperation.Extract && !mutating);
        Enable("compress", archive == ZipOperation.Compress && !mutating);
        Enable("copy", count > 0 && !inTrash && !tab.IsGoogleDrive);
        Enable("copy-path", count > 0 && !tab.IsGoogleDrive);
        Enable("cut", count > 0 && editable);
        Enable("paste", (editable || canWrite) && !mutating);
        Enable("rename", count == 1 && editable);
        Enable("new-folder", editable || canWrite);
        Enable("trash", count > 0 && editable);
        Enable("delete", count > 0 && (editable || inTrash));
        Enable("restore", count > 0 && inTrash);
        Enable("star", count > 0 && (editable || tab.Location.HasUriScheme("atomic-starred")));
        Enable("properties", !tab.IsGoogleDrive && (count == 1 || count == 0 && editable));
        Enable("new-document", editable);
        Enable("new-from-template", editable);
        Enable("folder-open-with", editable);
        Enable("open-console", editable && consoleProgram is not null && tab.Location.GetPath() is not null);
        Enable("star-folder", editable);
        Enable("folder-properties", editable);
    }

    public void OpenEntry(BrowserTab tab, Gio.FileInfo entry)
    {
        if (tab.IsGoogleDrive)
        {
            if (tab.Drive is not { Ready: true } drive)
                return;
            if (FileSystem.IsDirectory(entry))
            {
                var folder = tab.DriveFolder(entry);
                if (tab == Active)
                    Navigate(folder);
                else
                    tab.Navigate(folder);
            }
            else
                drive.Open(entry, alwaysAsk: false);
            return;
        }
        var destination = FileSystem.DestinationOf(entry);
        if (FileSystem.IsDirectory(entry))
        {
            if (tab == Active)
                Navigate(destination);
            else
                tab.Navigate(destination);
        }
        else if (entry.GetFileType() == Gio.FileType.Shortcut)
        {
            OpenShortcut(tab, destination);
        }
        else
        {
            OpenFile(destination, alwaysAsk: false);
        }
    }

    public void ShowContext(Gtk.Widget relativeTo, double x, double y, Gio.FileInfo? clicked = null)
    {
        if (Active is not { } tab)
            return;
        var entries = tab.Selected();
        if (tab.IsGoogleDrive)
        {
            var driveMenu = entries.Length == 0 ? DriveLocationMenu(tab)
                : FileSystem.IsDirectory(entries[0]) ? Widgets.Menu([("Open", "open"), ("Open in New Tab", "open-tab")])
                : GoogleDriveItems.IsDownloadable(entries[0])
                    ? Widgets.Menu([("Open Downloaded Copy", "open"), ("Open With…", "open-with")],
                        [("Download…", "drive-download"), ("Replace…", "drive-replace")])
                    : Widgets.Menu([("Open in Browser", "open")]);
            ShowContext(relativeTo, x, y, driveMenu);
            return;
        }
        var inTrash = tab.Location.HasUriScheme("trash");
        var model = entries.Length == 0
            ? Widgets.Menu([("New Folder", "new-folder"), ("Paste", "paste")], [("Reload", "refresh")])
            : inTrash
                ? Widgets.Menu([("Restore from Trash", "restore"), ("Delete Permanently…", "delete")],
                    [("Copy Full Path", "copy-path")],
                    [("Properties", "properties")])
                : Widgets.Menu([("Open", "open"), ("Open in New Tab", "open-tab"), ("Open With…", "open-with")],
                    [("Cut", "cut"), ("Copy", "copy"), ("Copy Full Path", "copy-path"), ("Rename…", "rename")],
                    [("Toggle Star", "star"), ("Move to Trash", "trash"), ("Delete Permanently…", "delete")],
                    [("Properties", "properties")]);
        if (ArchiveOperation(tab, entries) is { } archive)
        {
            var section = Gio.Menu.New();
            section.Append(archive == ZipOperation.Extract ? "Extract" : "Compress",
                archive == ZipOperation.Extract ? "win.extract" : "win.compress");
            model.InsertSection(1, null, section);
        }
        var actions = Gio.SimpleActionGroup.New();
        if (!inTrash)
        {
            if (clicked is null && entries.Length == 0)
                AddBookmarkContext(model, actions, tab.Location, FileSystem.Label(tab.Location));
            else if (clicked is not null)
            {
                var folder = FileSystem.DestinationOf(clicked);
                if (FileSystem.IsDirectory(clicked) ||
                    (tab.Location.HasUriScheme("network") && FileSystem.IsServer(folder)))
                    AddBookmarkContext(model, actions, folder, clicked.GetDisplayName());
            }
        }
        ShowContext(relativeTo, x, y, model, actions);
    }

    internal void DriveFolderLoaded(string folder, GoogleDriveEntry[] entries) => tree.UpdateDriveFolder(folder, entries);

    private void ShowTreeContext(Gtk.Widget relativeTo, double x, double y, Gio.FileInfo entry, bool root, SidebarMount? mount,
        bool bookmark, BrowserLocation? driveLocation)
    {
        var file = mount?.Location ?? entry.GetAttributeObject(FileSystem.FileAttribute) as Gio.File;
        if (file?.HasUriScheme("trash") == true)
        {
            ShowContext(relativeTo, x, y, Widgets.Menu([("Empty Trash…", "empty-trash")]));
            return;
        }
        if (Active is not { } tab)
            return;

        var actions = Gio.SimpleActionGroup.New();
        var model = Gio.Menu.New();
        if (driveLocation is { } remote)
        {
            Add(model, "Open", "open", () => Navigate(remote));
            Add(model, "Open in New Tab", "open-tab", () => NewTab(remote));
            if (root && tab.IsGoogleDrive)
                model.AppendSection(null, DriveConnectionMenu(tab));
        }
        else if (mount?.UnmountedVolume is { } volume)
            Add(model, "Mount", "mount", () => OpenVolume(volume));
        else if (file is not null)
        {
            var canModify = !root && !file.Equal(FileSystem.Home);
            var editing = Gio.Menu.New();
            var name = entry.GetDisplayName();
            if (canModify)
                Add(editing, "Cut", "cut", () => Copy([file], cut: true));
            Add(editing, "Copy", "copy", () => Copy([file], cut: false));
            Add(editing, "Copy Full Path", "copy-path", () => CopyFullPath(file));
            if (canModify)
                Add(editing, "Rename…", "rename", () => _ = Rename(tab, file, name));
            model.AppendSection(null, editing);
            AddBookmarkContext(model, actions, file, name, bookmark);
            if (canModify && FileArchives.OperationFor(entry, file) == ZipOperation.Compress)
            {
                var archive = Gio.Menu.New();
                Add(archive, "Compress", "compress", () => _ = RunArchiveOperation(tab, file, ZipOperation.Compress));
                model.AppendSection(null, archive);
            }
            if (canModify)
            {
                var removal = Gio.Menu.New();
                Add(removal, "Move to Trash", "trash", () => _ = Trash(tab, [file]));
                Add(removal, "Delete Permanently…", "delete", () => _ = Delete(tab, [file]));
                model.AppendSection(null, removal);
            }
        }
        if (mount is { IsStorage: true, Remove: not null })
        {
            var storage = Gio.Menu.New();
            Add(storage, "Eject", "eject", () => RemoveMount(mount));
            model.AppendSection(null, storage);
        }
        ShowContext(relativeTo, x, y, model, actions);

        void Add(Gio.Menu section, string label, string actionName, Action invoke) =>
            AddContextAction(actions, section, label, actionName, invoke);
    }

    private void AddBookmarkContext(Gio.Menu model, Gio.SimpleActionGroup actions, Gio.File folder, string name,
        bool isShortcut = false)
    {
        if (!CanBookmark(folder))
            return;
        var section = Gio.Menu.New();
        var uri = folder.GetUri();
        if (HasBookmark(uri))
        {
            if (isShortcut)
                AddContextAction(actions, section, "Rename Bookmark…", "rename-bookmark", () => RenameBookmark(uri));
            AddContextAction(actions, section, "Remove Bookmark", "remove-bookmark", () => RemoveBookmark(uri));
        }
        else
            AddContextAction(actions, section, "Add Bookmark", "add-bookmark", () => AddBookmark(folder, name));
        model.InsertSection(1, null, section);
    }

    private static void AddContextAction(Gio.SimpleActionGroup actions, Gio.Menu section, string label,
        string actionName, Action invoke)
    {
        var action = Gio.SimpleAction.New(actionName, null);
        action.OnActivate += (_, _) => invoke();
        actions.AddAction(action);
        section.Append(label, $"folder.{actionName}");
    }

    private void ShowContext(Gtk.Widget relativeTo, double x, double y, Gio.Menu model, Gio.SimpleActionGroup? actions = null)
    {
        CloseContext();
        var popover = Gtk.PopoverMenu.NewFromModel(model);
        if (actions is not null)
            popover.InsertActionGroup("folder", actions);
        contextMenu = popover;
        popover.HasArrow = false;
        popover.SetParent(relativeTo);
        popover.SetPointingTo(new Gdk.Rectangle { X = (int)x, Y = (int)y, Width = 1, Height = 1 });
        popover.OnClosed += (_, _) =>
        {
            if (contextMenu == popover)
                contextMenu = null;
            // Let GTK dispatch the menu item action before removing it from the window's action scope.
            GLib.Functions.IdleAdd(200, () =>
            {
                if (popover.GetParent() is not null)
                    popover.Unparent();
                return false;
            });
        };
        popover.Popup();
    }

    private void SetupSidebar()
    {
        var toolbar = Adw.ToolbarView.New();
        toolbar.AddCssClass("files-toolbar");
        var header = Adw.HeaderBar.New();
        header.ShowEndTitleButtons = false;
        header.TitleWidget = Adw.WindowTitle.New("ATOMIC Files", "");

        mainMenu.IconName = "open-menu-symbolic";
        mainMenu.TooltipText = "Main Menu";
        var menu = Widgets.Menu(
            [("New Window", "new-window"), ("New Tab", "new-tab"), ("New Folder", "new-folder")],
            [("Connect to Server…", "connect")],
            [("Show Hidden Files", "hidden"), ("Sidebar", "sidebar"), ("Parent Folder", "up"), ("Reload", "refresh")],
            [("Close Tab", "close-tab")]);
        var locations = Gio.Menu.New();
        AddLocation(locations, "Recent", "recent:///");
        AddLocation(locations, "Starred", "atomic-starred:///");
        AddLocation(locations, "Network", "network:///");
        AddLocation(locations, BrowserLocation.GoogleDriveName, BrowserLocation.GoogleDriveUri);
        AddLocation(locations, "Trash", FileSystem.TrashUri);
        locations.AppendSection(null, savedLocations);
        menu.InsertSubmenu(1, "Go To", locations);
        menu.InsertSection(3, null, currentFolderBookmark);
        mainMenu.MenuModel = menu;
        header.PackEnd(mainMenu);
        toolbar.AddTopBar(header);

        toolbar.Content = tree.Widget;
        split.Sidebar = toolbar;
        split.MinSidebarWidth = 256;
        split.SidebarWidthFraction = 0.22;
    }

    private void SetupContent()
    {
        var toolbar = Adw.ToolbarView.New();
        toolbar.AddCssClass("files-toolbar");
        var header = Adw.HeaderBar.New();
        header.ShowStartTitleButtons = false;
        if (GtkWindowChrome.DecorationLayout is { } layout)
            header.DecorationLayout = layout;
        header.PackStart(sidebarButton);
        header.PackStart(back);
        header.PackStart(forward);
        var pathBar = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        pathBar.AddCssClass("path-bar");
        breadcrumbs.Hexpand = true;
        pathBar.Append(breadcrumbs);
        locationMenu.IconName = "view-more-symbolic";
        locationMenu.TooltipText = "Folder Actions";
        locationMenu.AddCssClass("flat");
        locationMenu.SetCreatePopupFunc(button => button.MenuModel = BuildLocationMenu());
        pathBar.Append(locationMenu);
        // Clicking the empty space after the crumbs switches to the text entry, as in GNOME Files.
        // Clicks on a crumb button keep their own behaviour (navigate, or edit for the current folder).
        var pathClick = Gtk.GestureClick.New();
        pathClick.Button = 1;
        pathClick.OnPressed += (_, args) =>
        {
            for (var widget = breadcrumbs.Pick(args.X, args.Y, Gtk.PickFlags.Default);
                 widget is not null && widget != breadcrumbs; widget = widget.GetParent())
            {
                if (widget is Gtk.Button)
                    return;
            }
            ShowAddress();
        };
        breadcrumbs.AddController(pathClick);
        path.AddNamed(pathBar, "path");
        address.PlaceholderText = "Enter a path or address";
        address.OnActivate += (_, _) =>
        {
            var text = address.GetText();
            if (!string.IsNullOrWhiteSpace(text))
                OpenAddress(text, serverOnly: false);
        };
        address.PlaceholderText = "Enter a path or address";
        path.AddNamed(address, "address");
        search.OnSearchStarted += (_, _) =>
        {
            if (path.VisibleChildName == "path" && Active is { } tab)
            {
                findFilters.SetFilters(tab.Filters);
                path.VisibleChildName = "search";
                search.GrabFocus();
                search.SetPosition(-1);
            }
        };
        search.OnSearchChanged += (_, _) => FindMatches();
        search.OnActivate += (_, _) => FindMatches();
        search.OnStopSearch += (_, _) => StopSearch();
        var findBar = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        search.Hexpand = true;
        findBar.Append(search);
        findBar.Append(findFilters.Button);
        path.AddNamed(findBar, "search");
        search.SetKeyCaptureWidget(split);
        var escape = Gdk.Functions.KeyvalFromName("Escape");
        var findKeys = Gtk.EventControllerKey.New();
        findKeys.PropagationPhase = Gtk.PropagationPhase.Capture;
        findKeys.OnKeyPressed += (_, args) =>
        {
            if (args.Keyval != escape || path.VisibleChildName != "search" || findFilters.IsOpen ||
                contextMenu is not null || Window.GetVisibleDialog() is not null ||
                Window.GetFocus()?.GetAncestor(Gtk.Popover.GetGType()) is not null)
                return false;
            StopSearch();
            return true;
        };
        Window.AddController(findKeys);
        // Paste keys are handled here rather than as a window accelerator, which
        // would be matched before the focused entry. Pasting a path that exists
        // into the location entry navigates straight away (selecting a pasted
        // file in its parent folder); pasting into any other entry is left to
        // that entry, and elsewhere the key pastes files into the folder.
        var pasteKey = Gdk.Functions.KeyvalFromName("v");
        var insertKey = Gdk.Functions.KeyvalFromName("Insert");
        var pasteKeys = Gtk.EventControllerKey.New();
        pasteKeys.PropagationPhase = Gtk.PropagationPhase.Capture;
        pasteKeys.OnKeyPressed += (_, args) =>
        {
            var key = Gdk.Functions.KeyvalToLower(args.Keyval);
            var control = (args.State & Gdk.ModifierType.ControlMask) != 0;
            var shift = (args.State & Gdk.ModifierType.ShiftMask) != 0;
            if (!((control && key == pasteKey) || (shift && key == insertKey)))
                return false;
            var focus = Window.GetFocus();
            if (path.VisibleChildName == "address" && FocusWithin(focus, address))
            {
                PasteAddress();
                return true;
            }
            if (FocusIsEditable(focus))
                return false;
            Paste();
            return true;
        };
        Window.AddController(pasteKeys);
        path.Hexpand = true;
        var locationControls = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        locationControls.Append(path);
        locationControls.Append(findButton);
        var locationWidth = Adw.Clamp.New();
        locationWidth.MaximumSize = 900;
        locationWidth.TighteningThreshold = 700;
        locationWidth.Hexpand = true;
        locationWidth.Child = locationControls;
        header.TitleWidget = locationWidth;

        viewOptions.IconName = "pan-down-symbolic";
        viewOptions.TooltipText = "View Options";
        var options = Widgets.Menu([("Grid View", "grid"), ("List View", "list")],
            [("Sort by Name", "sort-name"), ("Sort by Size", "sort-size"), ("Sort by Type", "sort-type"),
             ("Sort by Modified", "sort-modified"), ("Name, Descending", "sort-name-reverse")],
            [("Show Hidden Files", "hidden")]);
        options.InsertSubmenu(1, "Icon Size", iconSizeMenu);
        viewOptions.MenuModel = options;
        header.PackEnd(viewOptions);
        header.PackEnd(viewButton);
        header.PackEnd(Widgets.IconButton("tab-new-symbolic", "New Tab", NewTabHere));
        toolbar.AddTopBar(header);

        var tabBar = Adw.TabBar.New();
        tabBar.View = tabs;
        toolbar.AddTopBar(tabBar);
        tabs.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() != "selected-page" || Active is not { } tab)
                return;
            LocationChanged(tab);
            if (tab.HasSearch)
                ShowSearch();
        };
        tabs.OnPageDetached += (_, args) =>
        {
            if (browsers.Remove(args.Page, out var removed))
                removed.Detach();
        };
        toolbar.Content = tabs;

        server.PlaceholderText = "smb://server/share";
        server.Hexpand = true;
        server.OnActivate += (_, _) => OpenAddress(server.GetText(), serverOnly: true);
        var connect = Gtk.Button.NewWithLabel("Connect");
        connect.AddCssClass("suggested-action");
        connect.OnClicked += (_, _) => OpenAddress(server.GetText(), serverOnly: true);
        networkBar.Append(Gtk.Label.New("Connect to Server"));
        networkBar.Append(server);
        networkBar.Append(connect);
        var googleDrive = Gtk.Button.NewWithLabel(BrowserLocation.GoogleDriveName);
        googleDrive.OnClicked += (_, _) => Navigate(BrowserLocation.GoogleDriveRoot);
        networkBar.Append(googleDrive);
        Widgets.Margins(networkBar, 12, 8);
        networkBar.Visible = false;
        toolbar.AddBottomBar(networkBar);
        toolbar.AddBottomBar(transferPanel.Widget);
        selectionStatus.AddCssClass("dim-label");
        Widgets.Margins(selectionStatus, 14, 5);
        toolbar.AddBottomBar(selectionStatus);
        split.Content = toolbar;
    }

    private void SetupActions()
    {
        Action("new-window", () =>
        {
            var window = new FileWindow(application, preferences, transfers);
            window.NewTab(Active?.Current ?? new BrowserLocation(FileSystem.Home));
            window.Window.Present();
        }, "<Control>n");
        Action("new-tab", NewTabHere, "<Control>t");
        Action("close-tab", () =>
        {
            if (tabs.NPages <= 1)
                Window.Close();
            else if (tabs.SelectedPage is { } page)
                tabs.ClosePage(page);
        }, "<Control>w");
        Action("sidebar", () => split.ShowSidebar = !split.ShowSidebar, "F9");
        Action("back", () => Active?.Step(-1), "<Alt>Left");
        Action("forward", () => Active?.Step(1), "<Alt>Right");
        Action("up", GoUp, "<Alt>Up");
        Action("home", () => Navigate(FileSystem.Home), "<Alt>Home");
        var openLocation = Gio.SimpleAction.New("open-location", GLib.VariantType.New("s"));
        openLocation.OnActivate += (sender, args) =>
        {
            if (args.Parameter is { } uri)
                OpenAddress(uri.GetString(out _), serverOnly: false);
        };
        Window.AddAction(openLocation);
        Action("address", ShowAddress, "<Control>l");
        Action("search", ShowSearch, "<Control>f");
        Action("refresh", () => Active?.Refresh(), "F5", "<Control>r");
        Action("connect", ConnectToServer, "<Control>k");
        Action("grid", () => SetView(false), "<Control>1");
        Action("list", () => SetView(true), "<Control>2");
        var iconSize = Gio.SimpleAction.NewStateful("icon-size", GLib.VariantType.New("i"),
            GLib.Variant.NewInt32(preferences.GetIconSize(preferences.ListView)));
        iconSize.OnActivate += (_, args) =>
        {
            if (args.Parameter is { } value)
                SetIconSize(value.GetInt32());
        };
        Window.AddAction(iconSize);
        selectionActions.Add("icon-size", iconSize);
        Action("zoom-in", () => StepIconSize(1), "<Control>equal", "<Control>plus", "<Control>KP_Add");
        Action("zoom-out", () => StepIconSize(-1), "<Control>minus", "<Control>KP_Subtract");
        Action("zoom-reset", () => SetIconSize(Preferences.DefaultIconSize(preferences.ListView)), "<Control>0");
        Action("hidden", () =>
        {
            preferences.ShowHidden = !preferences.ShowHidden;
            preferences.Save();
        }, "<Control>h");
        selectionActions["hidden"].SetState(GLib.Variant.NewBoolean(preferences.ShowHidden));
        foreach (var mode in Enum.GetValues<BrowserTab.SortMode>())
        {
            var name = mode.ToString().ToLowerInvariant();
            Action($"sort-{name}", () => Active?.SetSort(mode));
            Action($"sort-{name}-reverse", () => Active?.SetSort(mode, reverse: true));
        }

        Action("open", () => Active?.OpenSelected());
        Action("open-with", () =>
        {
            if (Active is not { } tab || tab.Selected().FirstOrDefault() is not { } entry)
                return;
            if (tab.IsGoogleDrive)
                tab.Drive?.Open(entry, alwaysAsk: true);
            else
                OpenFile(FileSystem.DestinationOf(entry), alwaysAsk: true);
        });
        Action("open-tab", () => Active?.OpenSelectedInNewTab());
        Action("drive-account", () => Active?.Drive?.ChangeAccount());
        Action("drive-test", () => Active?.Drive?.TestConnection());
        Action("drive-upload", () => Active?.Drive?.UploadFromPicker());
        Action("drive-download", () => ActOnDriveFile((drive, entry) => drive.Download(entry)));
        Action("drive-replace", () => ActOnDriveFile((drive, entry) => drive.UploadFromPicker(entry)));
        Action("select-all", () => Active?.SelectAll(), "<Control>a");
        Action("copy", () => Copy(false), "<Control>c");
        Action("cut", () => Copy(true), "<Control>x");
        Action("paste", Paste);
        Action("new-folder", NewFolder, "<Control><Shift>n");
        Action("new-document", () => NewDocument(null));
        var fromTemplate = Gio.SimpleAction.New("new-from-template", GLib.VariantType.New("s"));
        fromTemplate.OnActivate += (sender, args) =>
        {
            if (args.Parameter is { } value && DocumentTemplates.Resolve(value.GetString(out _)) is { } template)
                NewDocument(template);
            else
                Notify("The document template is unavailable.");
        };
        Window.AddAction(fromTemplate);
        selectionActions.Add("new-from-template", fromTemplate);
        Action("folder-open-with", () =>
        {
            if (Active is { IsVirtual: false } tab)
                OpenFile(tab.Location, alwaysAsk: true);
        });
        Action("open-console", OpenConsole);
        Action("copy-path", CopyFullPaths);
        Action("copy-location", CopyLocation);
        Action("folder-properties", ShowFolderProperties);
        Action("star-folder", StarFolder);
        Action("rename", Rename, "F2");
        Action("extract", () => ArchiveSelection(ZipOperation.Extract));
        Action("compress", () => ArchiveSelection(ZipOperation.Compress));
        Action("trash", Trash, "Delete");
        Action("empty-trash", EmptyTrash);
        Action("delete", Delete, "<Shift>Delete");
        Action("restore", Restore);
        Action("properties", ShowProperties, "<Alt>Return");
        Action("toggle-bookmark", ToggleCurrentFolderBookmark, "<Control>d");
        Action("bookmark", () =>
        {
            if (Active is { } tab)
                AddBookmark(tab.Location, FileSystem.Label(tab.Location));
        });
        Action("remove-bookmark", () =>
        {
            if (Active is { } tab)
                RemoveBookmark(tab.Location.GetUri());
        });
        Action("star", ToggleStar);
    }

    private void Action(string name, Action invoke, params string[] keys)
    {
        var action = name == "hidden"
            ? Gio.SimpleAction.NewStateful(name, null, GLib.Variant.NewBoolean(preferences.ShowHidden))
            : Gio.SimpleAction.New(name, null);
        action.OnActivate += (_, _) =>
        {
            // Let text editing shortcuts reach entries when one owns the focus.
            if (Window.GetFocus() is Gtk.Text && name is "copy" or "cut" or "paste" or "select-all" or "trash")
                return;
            invoke();
        };
        Window.AddAction(action);
        selectionActions.Add(name, action);
        if (keys.Length > 0)
            application.SetAccelsForAction($"win.{name}", keys);
    }

    private void Enable(string name, bool enabled) => selectionActions[name].SetEnabled(enabled);

    private void ApplyPreferences()
    {
        if (closed)
            return;
        viewButton.IconName = preferences.ListView ? "view-grid-symbolic" : "view-list-symbolic";
        viewButton.TooltipText = preferences.ListView ? "Grid View" : "List View";
        UpdateIconSizeMenu();
        selectionActions["hidden"].SetState(GLib.Variant.NewBoolean(preferences.ShowHidden));
        tree.UpdateHidden();
        tree.UpdateBookmarks(preferences.Bookmarks);
        foreach (var tab in browsers.Values)
            tab.PreferencesChanged();
        UpdateSavedLocations();
    }

    private void UpdateIconSizeMenu()
    {
        var listView = preferences.ListView;
        var sizes = Preferences.IconSizes(listView);
        var size = preferences.GetIconSize(listView);
        selectionActions["icon-size"].SetState(GLib.Variant.NewInt32(size));
        Enable("zoom-in", size < sizes[^1]);
        Enable("zoom-out", size > sizes[0]);
        if (iconSizeMenuForList == listView)
            return;

        iconSizeMenuForList = listView;
        iconSizeMenu.RemoveAll();
        foreach (var option in sizes)
        {
            var row = Gio.MenuItem.New($"{option} px", null);
            row.SetActionAndTargetValue("win.icon-size", GLib.Variant.NewInt32(option));
            iconSizeMenu.AppendItem(row);
        }
    }

    private void OnDesktopInterfaceChanged(Gio.Settings sender, Gio.Settings.ChangedSignalArgs args)
    {
        if (args.Key == "clock-format")
        {
            foreach (var tab in browsers.Values)
                tab.ClockFormatChanged();
        }
    }

    private void UpdateSavedLocations()
    {
        savedLocations.RemoveAll();
        AddSavedLocationMenu("Bookmarks", preferences.Bookmarks);
        AddSavedLocationMenu("Recent Servers", preferences.Servers);
        UpdateCurrentFolderBookmark();
    }

    private void AddSavedLocationMenu(string title, List<Bookmark> locations)
    {
        if (locations.Count == 0)
            return;

        var menu = Gio.Menu.New();
        foreach (var location in locations)
            AddLocation(menu, location.Name, location.Uri);
        savedLocations.AppendSubmenu(title, menu);
    }

    private Gio.Menu BuildLocationMenu()
    {
        if (Active is { IsGoogleDrive: true } tab)
            return DriveLocationMenu(tab);
        var uri = Active?.Location.GetUri();
        var starred = preferences.Starred.Any(bookmark => bookmark.Uri == uri);
        var menu = Widgets.Menu(
            [("Reload", "refresh"),
                (starred ? "Unstar Folder" : "Star Folder", "star-folder"), ("Copy Full Path", "copy-location")],
            [("Paste", "paste"), ("Select All", "select-all")],
            [("Properties", "folder-properties")]);
        var creation = Gio.Menu.New();
        creation.Append("New Folder…", "win.new-folder");
        creation.AppendSubmenu("New Document", DocumentTemplates.Menu());
        creation.Append("Open With…", "win.folder-open-with");
        creation.Append("Open in Console", "win.open-console");
        menu.InsertSection(0, null, creation);
        menu.InsertSection(2, null, currentFolderBookmark);
        return menu;
    }

    private static Gio.Menu DriveLocationMenu(BrowserTab tab)
    {
        var menu = Widgets.Menu([("New Folder…", "new-folder"), ("Upload…", "drive-upload")],
            [("Reload", "refresh"), ("Paste", "paste"), ("Select All", "select-all")]);
        menu.AppendSection(null, DriveConnectionMenu(tab));
        return menu;
    }

    private static Gio.Menu DriveConnectionMenu(BrowserTab tab)
    {
        var menu = Gio.Menu.New();
        if (tab.Drive is { Connected: { } connected } drive)
        {
            menu.Append(connected ? "Disconnect Google Drive…" : drive.CanReuseClient ? "Reconnect Google Drive…" : "Connect Google Drive…", "win.drive-account");
            if (connected)
            {
                menu.Append("Test Connection…", "win.drive-test");
            }
        }
        return menu;
    }

    private void ActOnDriveFile(Action<GoogleDriveBrowser, Gio.FileInfo> action)
    {
        if (Active is { Drive: { Ready: true } drive } tab &&
            tab.Selected() is [var entry] && GoogleDriveItems.IsDownloadable(entry))
            action(drive, entry);
    }

    private static void AddLocation(Gio.Menu menu, string label, string uri)
    {
        var item = Gio.MenuItem.New(label, null);
        item.SetActionAndTargetValue("win.open-location", GLib.Variant.NewString(uri));
        menu.AppendItem(item);
    }

    private void RefreshMounts()
    {
        var snapshot = MountedStorage.Read();
        var legacyDrive = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            BrowserLocation.GoogleDriveName);
        // Keep the legacy folder accessible by path for Browser sync, but do not
        // duplicate the native Google Drive shortcut in the mounted-volume list.
        var hideLegacyDrive = snapshot.RcloneMounts.Contains(legacyDrive);
        var gioMounts = VolumeAccess.GetMounts(volumes).Where(mount => !mount.IsShadowed())
            .Select(mount => (Mount: mount, Root: mount.GetRoot()))
            .Where(entry => entry.Root.GetPath() is not { } path || !MountedStorage.HideTopLevelPath(path) &&
                !(hideLegacyDrive && path == legacyDrive))
            .GroupBy(entry => entry.Root.GetUri(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var storage = new List<SidebarMount>();
        foreach (var filesystem in snapshot.Filesystems)
        {
            var root = Gio.FileHelper.NewForPath(filesystem.Path);
            gioMounts.Remove(root.GetUri(), out var entry);
            var mount = entry.Mount;
            var name = mount?.GetVolume()?.GetIdentifier("label") ?? filesystem.Label ??
                mount?.GetName() ?? filesystem.DisplayName;
            var detachable = IsDetachable(filesystem.Removable, mount?.GetDrive(), mount?.CanEject() == true);
            storage.Add(new SidebarMount(root, name, mount?.GetSymbolicIcon(),
                detachable ? "drive-removable-media-symbolic" : "drive-harddisk-symbolic", true,
                mount is null ? null : VolumeAccess.EjectAction(mount, filesystem), Detachable: detachable));
        }
        var addedDevices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var volume in VolumeAccess.GetVolumes(volumes))
        {
            if (!volume.CanMount() || volume.GetMount() is not null ||
                volume.GetIdentifier("unix-device") is not { } path ||
                MountedStorage.InspectDevice(path) is not { } device ||
                snapshot.MountedDevices.Contains(device.Id) || snapshot.SystemDisks.Contains(device.DiskId))
                continue;
            if (!IsDetachable(device.Removable, volume.GetDrive(), volume.CanEject()) || !addedDevices.Add(device.Id))
                continue;
            var name = volume.GetIdentifier("label") ?? device.Label ?? volume.GetName();
            storage.Add(new SidebarMount(null, name, volume.GetSymbolicIcon(), "drive-removable-media-symbolic", true,
                VolumeAccess.EjectAction(volume), volume, Detachable: true));
        }
        var storageRows = SortMounts(storage);
        var otherRows = SortMounts(gioMounts.Values.Select(entry => new SidebarMount(entry.Root,
            entry.Mount.GetName(), null,
            FileSystem.IsServer(entry.Root) ? "folder-remote-symbolic" : "drive-harddisk-symbolic", false,
            entry.Mount.CanUnmount() ? window => VolumeAccess.Disconnect(entry.Mount, window) : null)));
        tree.UpdateMounts(storageRows, otherRows);

        static bool IsDetachable(bool removable, Gio.Drive? drive, bool canEject) => removable || canEject ||
            drive?.IsRemovable() == true || drive?.IsMediaRemovable() == true || drive?.CanEject() == true;

        static SidebarMount[] SortMounts(IEnumerable<SidebarMount> mounts) => mounts
            .OrderBy(mount => mount.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private void OnDriveChanged(Gio.VolumeMonitor monitor, Gio.VolumeMonitor.DriveChangedSignalArgs args) => RefreshMounts();

    private void OnVolumeAdded(Gio.VolumeMonitor monitor, Gio.VolumeMonitor.VolumeAddedSignalArgs args) => RefreshMounts();

    private void OnVolumeChanged(Gio.VolumeMonitor monitor, Gio.VolumeMonitor.VolumeChangedSignalArgs args) => RefreshMounts();

    private void OnVolumeRemoved(Gio.VolumeMonitor monitor, Gio.VolumeMonitor.VolumeRemovedSignalArgs args) => RefreshMounts();

    private void OnMountAdded(Gio.VolumeMonitor monitor, Gio.VolumeMonitor.MountAddedSignalArgs args) => RefreshMounts();

    private void OnMountChanged(Gio.VolumeMonitor monitor, Gio.VolumeMonitor.MountChangedSignalArgs args) => RefreshMounts();

    private void OnMountRemoved(Gio.VolumeMonitor monitor, Gio.VolumeMonitor.MountRemovedSignalArgs args)
    {
        var root = args.Mount.GetRoot();
        foreach (var browser in browsers.Values)
            if (FileSystem.IsWithin(browser.Location, root))
                browser.Navigate(FileSystem.Home);
        RefreshMounts();
    }

    private async void OpenVolume(Gio.Volume volume)
    {
        if (Active is not { } tab || volume.GetIdentifier("unix-device") is not { } device || !openingVolumes.Add(device))
            return;
        var originalLocation = tab.Location;
        try
        {
            if (volume.GetMount() is null)
                await VolumeAccess.Mount(volume, Window, volumeRequests);
            if (closed || Active != tab || !tab.Location.Equal(originalLocation))
                return;
            if (volume.GetMount()?.GetDefaultLocation() is not { } location)
                throw new IOException($"The mounted location for {volume.GetName()} is unavailable.");
            Navigate(location);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Notify(error.Message); }
        finally { openingVolumes.Remove(device); }
    }

    private async void RemoveMount(SidebarMount mount)
    {
        if (mount.Remove is not { } remove)
            return;
        try { await remove(Window); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Notify(error.Message); }
    }

    private void Navigate(Gio.File location, bool connect = false) => Navigate(new BrowserLocation(location), connect);

    private void Navigate(BrowserLocation location, bool connect = false)
    {
        Active?.Navigate(location, connect);
        if (split.Collapsed)
            split.ShowSidebar = false;
    }

    private void GoUp()
    {
        if (Active?.Current.Parent is { } parent)
            Navigate(parent);
    }

    private void UpdateBreadcrumbs(BrowserTab tab)
    {
        Widgets.Clear(breadcrumbs);
        var ancestors = new Stack<BrowserLocation>();
        for (BrowserLocation? current = tab.Current; current is { } folder && ancestors.Count < 4; current = folder.Parent)
        {
            ancestors.Push(folder);
            if (folder.File.Equal(FileSystem.Home))
                break;
        }
        if (ancestors.TryPeek(out var top) && !top.File.Equal(FileSystem.Home) && top.Parent is { } parent)
        {
            var more = Widgets.IconButton("view-more-symbolic", "Show Parent Location", () => Navigate(parent));
            more.AddCssClass("flat");
            breadcrumbs.Append(more);
        }

        while (ancestors.TryPop(out var folder))
        {
            var name = folder.Label;
            var crumb = Gtk.Button.New();
            var caption = Widgets.EllipsizedLabel(name);
            caption.MaxWidthChars = ancestors.Count == 0 ? 22 : 11;
            if (ancestors.Count == 0)
                caption.WidthChars = Math.Min(name.Length, 14);
            var iconName = folder.DriveFolder is null ? BreadcrumbIcon(folder.File) : null;
            if (iconName is not null)
            {
                var content = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
                content.Append(Gtk.Image.NewFromIconName(iconName));
                content.Append(caption);
                crumb.Child = content;
            }
            else
            {
                crumb.Child = caption;
            }
            crumb.TooltipText = name;
            crumb.AddCssClass("flat");
            if (ancestors.Count == 0)
            {
                crumb.AddCssClass("current-crumb");
                crumb.OnClicked += (_, _) => ShowAddress();
            }
            else
            {
                crumb.AddCssClass("dim-label");
                crumb.OnClicked += (_, _) => Navigate(folder);
            }
            if (!tab.IsVirtual || tab.IsGoogleDrive)
            {
                var destination = new FileDragDrop.Destination(folder, crumb);
                FileDragDrop.EnableDrop(crumb, (_, _) => !tab.IsGoogleDrive || tab.Drive?.CanWrite == true ? destination : null,
                    TransferDropped);
            }
            breadcrumbs.Append(crumb);
            if (ancestors.Count > 0)
            {
                var separator = Gtk.Label.New("/");
                separator.AddCssClass("dim-label");
                breadcrumbs.Append(separator);
            }
        }
    }

    private static string? BreadcrumbIcon(Gio.File location)
    {
        if (location.Equal(FileSystem.Home))
            return "user-home-symbolic";

        return location.GetUri() switch
        {
            "file:///" => "drive-harddisk-symbolic",
            "recent:///" => "document-open-recent-symbolic",
            "atomic-starred:///" => "starred-symbolic",
            FileSystem.TrashUri => "user-trash-symbolic",
            "network:///" or BrowserLocation.GoogleDriveUri => BrowserLocation.GoogleDriveIcon,
            _ => null
        };
    }

    private void ShowAddress()
    {
        if (Active is not { } tab)
            return;
        address.SetText(tab.Current.DriveFolder is null ? tab.Location.GetParseName() : "");
        path.VisibleChildName = "address";
        address.GrabFocus();
        address.SelectRegion(0, -1);
    }

    private void ShowSearch()
    {
        if (Active is not { } tab)
            return;
        if (path.VisibleChildName != "search")
        {
            search.SetText(tab.Query);
            findFilters.SetFilters(tab.Filters);
        }
        path.VisibleChildName = "search";
        search.GrabFocus();
    }

    private void FindMatches()
    {
        if (path.VisibleChildName != "search" || Active is not { } tab)
            return;
        var query = search.GetText().Trim();
        if (query != tab.Query)
            tab.Search(query, tab.Filters);
    }

    private void ApplyFindFilters(SearchFilters filters)
    {
        if (path.VisibleChildName == "search")
            Active?.Search(search.GetText(), filters);
    }

    private void StopSearch()
    {
        if (path.VisibleChildName != "search")
            return;
        path.VisibleChildName = "path";
        search.SetText("");
        if (Active is { } tab)
            tab.Search("", new SearchFilters(FilenamesOnly: tab.Filters.FilenamesOnly));
    }

    private async void OpenAddress(string input, bool serverOnly)
    {
        if (string.IsNullOrWhiteSpace(input))
            return;
        Gio.File location;
        try
        {
            location = FileSystem.FromAddress(FileSystem.FirstPastedLine(input) ?? input, Active?.Location);
        }
        catch (Exception error) when (error is ArgumentException or GLib.GException)
        {
            Notify(error.Message);
            return;
        }
        if (serverOnly && !FileSystem.IsServer(location))
        {
            Notify("Enter an SMB, SFTP, FTP, WebDAV, AFP or NFS server address.");
            return;
        }
        var request = ++addressRequests;
        var type = IsDirectLocation(location) ? null
            : await Task.Run(() => FileSystem.QueryType(location));
        if (closed || request != addressRequests)
            return;
        NavigateResolved(location, type, serverOnly);
    }

    private async void PasteAddress()
    {
        var request = ++addressRequests;
        try
        {
            var (pastedFiles, _) = await clipboard.Read();
            // Plain-text paths in the clipboard are parsed as URIs by the file
            // clipboard and come back without a scheme; the text read below
            // handles those, so only keep real URIs here.
            var target = pastedFiles.FirstOrDefault(file => file.GetUriScheme() is not null);
            string? fallbackText = target?.GetParseName();
            if (target is null)
            {
                // Plain text: a typed-out path or address rather than copied files.
                var clipText = await Window.GetClipboard().ReadTextAsync();
                var line = FileSystem.FirstPastedLine(clipText ?? "");
                fallbackText = line;
                if (line is not null)
                {
                    try { target = FileSystem.FromAddress(line, Active?.Location); }
                    catch (Exception error) when (error is ArgumentException or GLib.GException) { }
                }
            }
            if (closed || request != addressRequests)
                return;
            if (target is null)
            {
                InsertAddressText(fallbackText);
                return;
            }
            var direct = IsDirectLocation(target);
            var type = direct ? Gio.FileType.Directory
                : await Task.Run(() => FileSystem.QueryType(target));
            if (closed || request != addressRequests)
                return;
            if (!direct && type is null)
            {
                // Not an existing file or folder (yet): leave the pasted text in
                // the entry so it can be edited before pressing Enter.
                InsertAddressText(fallbackText);
                return;
            }
            NavigateResolved(target, type, connect: false);
        }
        catch (Exception error)
        {
            if (!closed)
                Notify(error.Message);
        }
    }

    private static bool FocusWithin(Gtk.Widget? widget, Gtk.Widget ancestor)
    {
        for (var current = widget; current is not null; current = current.GetParent())
            if (current == ancestor)
                return true;
        return false;
    }

    private static bool FocusIsEditable(Gtk.Widget? widget)
    {
        for (var current = widget; current is not null; current = current.GetParent())
            if (current is Gtk.Editable)
                return true;
        return false;
    }

    private void InsertAddressText(string? text)
    {
        if (string.IsNullOrEmpty(text) || closed)
            return;
        var value = text.Replace('\r', ' ').Replace('\n', ' ');
        var start = address.GetPosition();
        if (address.GetSelectionBounds(out var selectionStart, out var selectionEnd))
        {
            address.DeleteText(selectionStart, selectionEnd - selectionStart);
            start = selectionStart;
        }
        address.InsertText(value, value.Length, ref start);
        address.SetPosition(start);
        address.GrabFocus();
    }

    // Locations that are always opened as folders or views, without asking what
    // sits at the address first.
    private static bool IsDirectLocation(Gio.File location) =>
        FileSystem.IsServer(location) || BrowserLocation.IsGoogleDriveRoot(location) ||
        location.GetUriScheme() is "recent" or "network" or "trash" or "atomic-starred";

    private void NavigateResolved(Gio.File target, Gio.FileType? type, bool connect)
    {
        // A file (or anything else that is not a folder) opens its parent folder
        // with the file selected. An unreadable address keeps the previous
        // behaviour of showing the error for that location.
        if (!connect && !IsDirectLocation(target) && type is { } fileType &&
            !FileSystem.IsFolderType(fileType) && fileType != Gio.FileType.Unknown && Active is { } tab)
            tab.NavigateSelecting(target);
        else
            Navigate(target, connect);
    }

    private async void ConnectToServer()
    {
        var location = await Prompt("Connect to Server",
            "Enter a server address such as smb://server/share or sftp://server/folder.",
            "smb://server/share", "Connect");
        if (location is not null)
            OpenAddress(location, serverOnly: true);
    }

    private void StepIconSize(int step)
    {
        var sizes = Preferences.IconSizes(preferences.ListView);
        var index = sizes.IndexOf(preferences.GetIconSize(preferences.ListView));
        SetIconSize(sizes[Math.Clamp(index + step, 0, sizes.Length - 1)]);
    }

    private void SetIconSize(int size)
    {
        var listView = preferences.ListView;
        if (!Preferences.IconSizes(listView).Contains(size) || size == preferences.GetIconSize(listView))
            return;

        if (listView)
            preferences.ListIconSize = size;
        else
            preferences.GridIconSize = size;
        preferences.Save();
    }

    private void ToggleView() => SetView(!preferences.ListView);

    private void SetView(bool listView)
    {
        preferences.ListView = listView;
        preferences.Save();
    }

    internal void Notify(string message)
    {
        if (closed)
            return;
        var toast = Adw.Toast.New(message);
        toast.UseMarkup = false;
        toasts.AddToast(toast);
    }

    internal async void OpenFile(Gio.File location, bool alwaysAsk, bool allowExecution = true)
    {
        try
        {
            using var context = Window.GetDisplay().GetAppLaunchContext();
            using var info = await Task.Run(() => location.QueryInfo(
                "standard::display-name,standard::content-type,standard::type,access::can-execute",
                Gio.FileQueryInfoFlags.None, null));
            if (closed)
                return;

            // Double-clicking a binary executable runs the file itself. Such
            // files (AppImages included) usually have no registered handler,
            // so the default-application launch below would find nothing to
            // run them with. "Open With..." (alwaysAsk) is unaffected: it
            // still asks, and never runs the file directly.
            if (allowExecution && !alwaysAsk && location.IsNative() && FileApps.IsExecutableBinary(info))
            {
                FileApps.LaunchExecutable(location, context);
                return;
            }

            if (!alwaysAsk && await FileApps.LaunchDefault(location, context))
                return;
            if (closed)
                return;

            var type = info.GetContentType();
            var (choices, defaultApp) = type is not null
                ? FileApps.ForType(type, location, preferences.OpenWithLaunchers.GetValueOrDefault(type) ?? [])
                : ([], null);
            try
            {
                if (await OpenWithDialog.Choose(Window, location, info.GetDisplayName(), choices, defaultApp, canSetDefault: type is not null) is { } choice)
                {
                    // A newly browsed app is owned separately from the existing choices.
                    var isCustom = choice.LauncherPath is not null;
                    try
                    {
                        if (closed)
                            return;
                        if (choice.SetAsDefault)
                        {
                            var appName = choice.App.GetDisplayName();
                            if (!choice.App.SetAsDefaultForType(type!))
                                throw new IOException($"Could not set {appName} as the default application.");
                            Notify($"{appName} is now the default for {Gio.Functions.ContentTypeGetDescription(type!)} files.");
                        }
                        FileApps.Launch(choice.App, location, context);
                        if (type is not null && choice.LauncherPath is { } path && preferences.RememberLauncher(type, path))
                            preferences.Save();
                    }
                    finally
                    {
                        if (isCustom)
                            choice.App.Dispose();
                    }
                }
            }
            finally
            {
                foreach (var app in choices)
                    app.Dispose();
            }
        }
        catch (Exception error) { Notify(error.Message); }
    }

    private async void OpenShortcut(BrowserTab tab, Gio.File location)
    {
        try
        {
            var type = await Task.Run(() => location.QueryFileType(Gio.FileQueryInfoFlags.None, null));
            if (type == Gio.FileType.Directory || FileSystem.IsServer(location) || location.HasUriScheme("network"))
                tab.Navigate(location);
            else
                OpenFile(location, alwaysAsk: false);
        }
        catch (Exception error) { Notify(error.Message); }
    }

    private void Copy(bool cut) => Copy(Active?.Selected().Select(FileSystem.DestinationOf).ToArray() ?? [], cut);

    private void Copy(Gio.File[] files, bool cut)
    {
        if (files.Length == 0)
            return;
        clipboard.Write(files, cut);
        Notify(cut ? "Ready to move" : "Copied to clipboard");
    }

    public async void TransferDropped(BrowserLocation destination, FileDragDrop.Sources sources, bool move)
    {
        if (sources is FileDragDrop.FileSources(var files) && !destination.IsGoogleDrive)
        {
            if (Active is { } tab)
                await RunFileOperation(tab, () => transfers.Run(files, destination.File, move));
            return;
        }

        await TransferWithDriveAsync(destination, sources);
    }

    private async Task TransferWithDriveAsync(BrowserLocation destination, FileDragDrop.Sources sources)
    {
        using var cancellation = new CancellationTokenSource();
        void CancelOnAccountChange(GoogleDriveBrowser _) => cancellation.Cancel();
        GoogleDriveBrowser.AccountChanged += CancelOnAccountChange;
        application.Hold();
        try
        {
            using var client = new DesktopDriveClient();
            switch (sources)
            {
                case FileDragDrop.FileSources(var uploads) when destination.IsGoogleDrive:
                    var items = await GoogleDriveTransfers.PlanUploadAsync(uploads, cancellation.Token);
                    var folderId = destination.DriveFolder?.Id ?? "root";
                    var hasFolders = items.Any(item => item is GoogleDriveTransfers.UploadFolder);
                    Notify("Uploading to Google Drive…");
                    try
                    {
                        await GoogleDriveTransfers.UploadItemsAsync(client, folderId, items, cancellation.Token);
                        Notify(items is [GoogleDriveTransfers.UploadFolder] ? "Folder uploaded." :
                            items.Length == 1 ? "File uploaded." : $"{items.Length} items uploaded.");
                    }
                    finally
                    {
                        if (!closed && !cancellation.IsCancellationRequested)
                        {
                            if (hasFolders)
                                tree.RefreshDriveFolder(folderId);
                            foreach (var browser in browsers.Values.Where(tab => tab.IsGoogleDrive &&
                                (tab.Current.DriveFolder?.Id ?? "root") == folderId).ToArray())
                                browser.Drive?.RefreshAfterUpload();
                        }
                    }
                    break;
                case FileDragDrop.DriveSources(var downloads, var available) when available() && destination.File.GetPath() is { } path:
                    Notify("Downloading from Google Drive…");
                    await GoogleDriveTransfers.DownloadAsync(client, path, downloads, cancellation.Token);
                    Notify(downloads.Length == 1 ? "Download complete." : $"{downloads.Length} files downloaded.");
                    break;
            }
        }
        catch (OperationCanceledException) { Notify("The Google Drive transfer timed out or was cancelled."); }
        catch (GLib.GException error)
        {
            using (error)
                Notify(error.Message);
        }
        catch (Exception error) when (error is GoogleDriveException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Notify(error.Message);
        }
        finally
        {
            GoogleDriveBrowser.AccountChanged -= CancelOnAccountChange;
            application.Release();
        }
    }

    private async void Paste()
    {
        if (mutating || Active is not { } tab || tab.IsVirtual && tab.Drive?.CanWrite != true)
            return;
        var drive = tab.Drive;
        var connection = drive?.Connection;
        var destination = tab.Current;
        try
        {
            var (locations, move) = await clipboard.Read();
            if (closed)
                return;
            if (locations.Length == 0)
            {
                Notify("The clipboard does not contain files.");
                return;
            }
            if (drive is not null)
            {
                if (move)
                    Notify("Use Copy instead of Cut to upload to Google Drive.");
                else if (drive.CanWrite && ReferenceEquals(drive.Connection, connection))
                    await TransferWithDriveAsync(destination, new FileDragDrop.FileSources(locations));
                return;
            }
            await RunFileOperation(tab, () => transfers.Run(locations, destination.File, move,
                move ? () => clipboard.ClearMove(locations) : null));
        }
        catch (Exception error) { Notify(error.Message); }
    }

    private void OnTransferFinished(string message)
    {
        if (!closed && application.ActiveWindow == Window)
        {
            var toast = Adw.Toast.New(message);
            toast.UseMarkup = false;
            toasts.AddToast(toast);
        }
    }

    private async void NewFolder()
    {
        if (Active is not { } tab || tab.IsVirtual && tab.Drive?.CanWrite != true)
            return;
        var drive = tab.Drive;
        var parent = tab.Location;
        var name = await Prompt("New Folder", null, "Folder name", "Create");
        if (name is null)
            return;
        if (drive is not null)
            drive.CreateFolder(name);
        else
            await RunFileOperation(tab, () => parent.GetChildForDisplayName(FileSystem.ValidateName(name)).MakeDirectory(null));
    }

    private async void NewDocument(Gio.File? template)
    {
        if (Active is not { IsVirtual: false } tab)
            return;
        var parent = tab.Location;
        var name = await Prompt("New Document", null, "Document name", "Create",
            template?.GetBasename() ?? "Untitled Document.txt");
        if (name is not null)
            await RunFileOperation(tab, () => FileSystem.CreateDocument(parent, name, template));
    }

    private static string? FindTerminal()
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!Path.IsPathFullyQualified(dataHome ?? ""))
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/share");
        return GLib.Functions.FindProgramInPath("/usr/bin/atomic-terminal") ??
            GLib.Functions.FindProgramInPath("/usr/lib/atomic-suite/current/bin/atomic-terminal") ??
            GLib.Functions.FindProgramInPath(Path.Combine(dataHome!, "atomic/updater/current/terminal/bin/atomic-terminal")) ??
            GLib.Functions.FindProgramInPath("/usr/local/lib/atomic-suite/current/bin/atomic-terminal") ??
            GLib.Functions.FindProgramInPath(Path.Combine(dataHome!, "atomic/updater/current/terminal/bin/local.atomic.Terminal")) ??
            GLib.Functions.FindProgramInPath("/usr/local/lib/atomic-suite/current/bin/local.atomic.Terminal") ??
            GLib.Functions.FindProgramInPath("ptyxis") ?? GLib.Functions.FindProgramInPath("kgx") ??
            GLib.Functions.FindProgramInPath("gnome-terminal");
    }

    private void OpenConsole()
    {
        if (consoleProgram is null || Active is not { IsVirtual: false } tab || tab.Location.GetPath() is not { } location)
            return;

        try
        {
            var start = new ProcessStartInfo(consoleProgram) { WorkingDirectory = location, UseShellExecute = false };
            if (Path.GetFileName(consoleProgram) is "atomic-terminal" or "local.atomic.Terminal" or "ptyxis")
                start.ArgumentList.Add("--new-window");
            start.ArgumentList.Add($"--working-directory={location}");
            using var console = Process.Start(start);
        }
        catch (Exception error) { Notify(error.Message); }
    }

    private void CopyFullPaths()
    {
        var entries = Active?.Selected() ?? [];
        if (entries.Length == 0)
            return;
        Window.GetClipboard().SetText(FileSystem.FullPaths(entries));
        Notify(entries.Length == 1 ? "Full path copied" : $"{entries.Length:N0} full paths copied");
    }

    private void CopyFullPath(Gio.File file)
    {
        Window.GetClipboard().SetText(FileSystem.FullPath(file));
        Notify("Full path copied");
    }

    private void CopyLocation()
    {
        if (Active?.Location is not { } location)
            return;
        CopyFullPath(location);
    }

    private void Rename()
    {
        if (Active is { IsVirtual: false } tab && tab.Selected().FirstOrDefault() is { } entry)
            _ = Rename(tab, FileSystem.FileOf(entry), entry.GetDisplayName());
    }

    private async Task Rename(BrowserTab tab, Gio.File file, string originalName)
    {
        var name = await Prompt("Rename", null, "New name", "Rename", originalName);
        if (name is null || name == originalName)
            return;

        Gio.File? renamed = null;
        if (await RunFileOperation(tab, () => renamed = file.SetDisplayName(FileSystem.ValidateName(name), null)) && renamed is not null)
            FollowChangedLocation(file, renamed);
    }

    private static ZipOperation? ArchiveOperation(BrowserTab tab, Gio.FileInfo[] entries) =>
        !tab.IsVirtual && entries is [var entry] && entry.GetAttributeObject(FileSystem.FileAttribute) is Gio.File file
            ? FileArchives.OperationFor(entry, file) : null;

    private void ArchiveSelection(ZipOperation operation)
    {
        if (Active is not { } tab)
            return;
        var entries = tab.Selected();
        if (ArchiveOperation(tab, entries) == operation)
            _ = RunArchiveOperation(tab, FileSystem.FileOf(entries[0]), operation);
    }

    private async Task RunArchiveOperation(BrowserTab tab, Gio.File source, ZipOperation operation)
    {
        if (mutating || closed)
            return;

        var extracting = operation == ZipOperation.Extract;
        Notify(extracting ? "Extracting ZIP archive…" : "Compressing folder…");
        var result = "";
        application.Hold();
        try
        {
            if (await RunFileOperation(tab, () => result = FileArchives.Run(source, operation)))
                Notify(extracting ? $"Extracted to “{result}”" : $"Created “{result}”");
        }
        finally { application.Release(); }
    }

    private void Trash()
    {
        if (Active is { IsVirtual: false } tab)
            _ = Trash(tab, tab.Selected().Select(FileSystem.FileOf).ToArray());
    }

    private async Task Trash(BrowserTab tab, Gio.File[] files)
    {
        if (files.Length == 0)
            return;

        var withoutTrash = new List<Gio.File>();
        var trashed = new List<Gio.File>();
        var succeeded = await RunFileOperation(tab, () =>
        {
            foreach (var file in files)
            {
                if (FileSystem.TryTrash(file))
                    trashed.Add(file);
                else
                    withoutTrash.Add(file);
            }
        });
        foreach (var file in trashed)
            FollowChangedLocation(file);
        if (!succeeded || withoutTrash.Count == 0 || closed || !browsers.ContainsValue(tab))
            return;

        var message = withoutTrash.Count == 1
            ? $"The location of “{FileSystem.Label(withoutTrash[0])}” has no Trash. Permanently delete this item?"
            : $"{withoutTrash.Count:N0} selected items are in locations without Trash. Permanently delete these items?";
        if (await Confirm("Trash Unavailable", message, "Delete Permanently"))
            await DeleteFiles(tab, withoutTrash);
    }

    private async void EmptyTrash()
    {
        if (mutating || !await Confirm("Empty Trash?", "Permanently delete all items in Trash?", "Empty Trash") ||
            closed || Active is not { } tab)
            return;

        if (await RunFileOperation(tab, FileSystem.EmptyTrash))
            Notify("Trash emptied");
    }

    private void Delete()
    {
        if (Active is { } tab)
            _ = Delete(tab, tab.Selected().Select(FileSystem.FileOf).ToArray());
    }

    private async Task Delete(BrowserTab tab, Gio.File[] files)
    {
        if (files.Length == 0)
            return;

        var message = files.Length == 1
            ? $"Permanently delete “{FileSystem.Label(files[0])}”?"
            : $"Permanently delete {files.Length:N0} selected items?";
        if (await Confirm("Delete Permanently?", message, "Delete"))
            await DeleteFiles(tab, files);
    }

    private async Task DeleteFiles(BrowserTab tab, IReadOnlyList<Gio.File> files)
    {
        var deleted = new List<Gio.File>();
        await RunFileOperation(tab, () =>
        {
            foreach (var file in files)
            {
                FileSystem.Delete(file);
                deleted.Add(file);
            }
        });
        foreach (var file in deleted)
            FollowChangedLocation(file);
    }

    private void FollowChangedLocation(Gio.File original, Gio.File? renamed = null)
    {
        if (closed || (renamed ?? original.GetParent()) is not { } destination)
            return;
        foreach (var browser in browsers.Values)
        {
            var relativePath = original.GetRelativePath(browser.Location);
            if (browser.Location.Equal(original) || relativePath is not null)
                browser.Navigate(renamed is not null && relativePath is { Length: > 0 }
                    ? renamed.ResolveRelativePath(relativePath) : destination);
        }
    }

    private async void Restore()
    {
        if (Active is not { } tab)
            return;
        var entries = tab.Selected();
        await RunFileOperation(tab, () =>
        {
            foreach (var entry in entries)
                FileSystem.Restore(entry);
        });
    }

    private Task<bool> RunFileOperation(BrowserTab tab, Action operation) =>
        RunFileOperation(tab, () => Task.Run(operation));

    private async Task<bool> RunFileOperation(BrowserTab tab, Func<Task> operation)
    {
        if (mutating || closed)
            return false;
        mutating = true;
        var succeeded = false;
        UpdateSelection(tab);
        try
        {
            await operation();
            succeeded = true;
        }
        catch (Exception error)
        {
            Notify(error.Message);
        }
        finally
        {
            mutating = false;
            if (!closed && browsers.ContainsValue(tab))
            {
                tab.Refresh();
                if (Active is { } active)
                    UpdateSelection(active);
            }
        }
        return succeeded;
    }

    private void ShowProperties()
    {
        if (Active?.Selected().FirstOrDefault() is { } entry)
            ShowProperties(entry, FileSystem.DestinationOf(entry));
        else
            ShowFolderProperties();
    }

    private async void ShowFolderProperties()
    {
        if (Active is not { IsVirtual: false } tab)
            return;
        var location = tab.Location;
        try
        {
            using var entry = await Task.Run(() => location.QueryInfo(FileSystem.Attributes, Gio.FileQueryInfoFlags.None, null));
            if (!closed)
                ShowProperties(entry, location);
        }
        catch (GLib.GException error) { Notify(error.Message); }
    }

    private void ShowProperties(Gio.FileInfo entry, Gio.File location)
    {
        var size = FileSystem.IsDirectory(entry) || !entry.HasAttribute("standard::size")
            ? "" : $"\nSize: {GLib.Functions.FormatSizeForDisplay(FileSystem.Size(entry))}";
        var properties = Adw.AlertDialog.New(entry.GetDisplayName(),
            $"Location: {location.GetParseName()}\nModified: {FileSystem.FormatModified(entry, Uses24HourClock)}{size}");
        properties.AddResponse("close", "Close");
        properties.CloseResponse = properties.DefaultResponse = "close";
        properties.Present(Window);
    }

    private static bool CanBookmark(Gio.File folder) =>
        !BrowserLocation.IsGoogleDriveRoot(folder) &&
        Uri.TryCreate(folder.GetUri(), UriKind.Absolute, out var uri) && !uri.UserInfo.Contains(':') &&
        uri.Scheme is not ("network" or "recent" or "trash" or "atomic-starred");

    private bool HasBookmark(string uri) => preferences.Bookmarks.Any(bookmark => bookmark.Uri == uri);

    private void UpdateCurrentFolderBookmark()
    {
        currentFolderBookmark.RemoveAll();
        var location = Active?.Location;
        var canBookmark = location is not null && CanBookmark(location);
        Enable("toggle-bookmark", canBookmark);
        Enable("bookmark", canBookmark);
        Enable("remove-bookmark", canBookmark);
        if (!canBookmark || location is null)
            return;
        if (HasBookmark(location.GetUri()))
            currentFolderBookmark.Append("Remove Bookmark", "win.remove-bookmark");
        else
            currentFolderBookmark.Append("Add Bookmark", "win.bookmark");
    }

    private void ToggleCurrentFolderBookmark()
    {
        if (Active is not { } tab)
            return;
        if (HasBookmark(tab.Location.GetUri()))
            RemoveBookmark(tab.Location.GetUri());
        else
            AddBookmark(tab.Location, FileSystem.Label(tab.Location));
    }

    private void AddBookmark(Gio.File folder, string name)
    {
        var uri = folder.GetUri();
        if (!CanBookmark(folder) || HasBookmark(uri))
            return;
        preferences.Bookmarks.Add(new Bookmark(uri, name));
        preferences.Save();
        Notify("Bookmark added");
    }

    private void RemoveBookmark(string uri)
    {
        if (preferences.Bookmarks.RemoveAll(bookmark => bookmark.Uri == uri) == 0)
            return;
        preferences.Save();
        Notify("Bookmark removed");
    }

    private async void RenameBookmark(string uri)
    {
        if (preferences.Bookmarks.Find(bookmark => bookmark.Uri == uri) is not { } bookmark)
            return;
        var name = (await Prompt("Rename Bookmark", null, "Bookmark name", "Rename", bookmark.Name))?.Trim();
        if (closed || string.IsNullOrEmpty(name) || name == bookmark.Name)
            return;
        var index = preferences.Bookmarks.FindIndex(item => item.Uri == uri);
        if (index < 0)
            return;
        preferences.Bookmarks[index] = bookmark with { Name = name };
        preferences.Save();
    }

    private void ToggleStar()
    {
        foreach (var entry in Active?.Selected() ?? [])
            ToggleStar(FileSystem.DestinationOf(entry), entry.GetDisplayName());
        preferences.Save();
    }

    private void StarFolder()
    {
        if (Active is not { IsVirtual: false } tab)
            return;
        ToggleStar(tab.Location, FileSystem.Label(tab.Location));
        preferences.Save();
    }

    private void ToggleStar(Gio.File location, string label)
    {
        var uri = location.GetUri();
        var existing = preferences.Starred.FindIndex(star => star.Uri == uri);
        if (existing < 0)
            preferences.Starred.Add(new Bookmark(uri, label));
        else
            preferences.Starred.RemoveAt(existing);
    }

    private Task<string?> Prompt(string title, string? body, string placeholder, string action, string initial = "")
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = Adw.AlertDialog.New(title, body);
        var input = Gtk.Entry.New();
        input.PlaceholderText = placeholder;
        input.SetText(initial);
        input.ActivatesDefault = true;
        dialog.ExtraChild = input;
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("accept", action);
        dialog.SetResponseAppearance("accept", Adw.ResponseAppearance.Suggested);
        dialog.CloseResponse = "cancel";
        dialog.DefaultResponse = "accept";
        dialog.SetResponseEnabled("accept", initial.Length > 0);
        input.OnChanged += (_, _) => dialog.SetResponseEnabled("accept", input.GetText().Length > 0);
        dialog.OnResponse += (_, args) => result.TrySetResult(args.Response == "accept" ? input.GetText() : null);
        dialog.Present(Window);
        input.GrabFocus();
        input.SelectRegion(0, -1);
        return result.Task;
    }

    internal Task<string> PromptDriveConnection(bool canReuseClient)
    {
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = Adw.AlertDialog.New(canReuseClient ? "Reconnect Google Drive?" : "Connect Google Drive?",
            "Google will ask you to let ATOMIC read and change files in My Drive. Browser sync still only accesses its own files. Use the same Google account as before to keep syncing your existing data.");
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("choose-client", canReuseClient ? "Choose Another OAuth Client…" : "Choose OAuth Client…");
        const string useSaved = "continue";
        if (canReuseClient)
            dialog.AddResponse(useSaved, "Continue to Google");
        dialog.CloseResponse = "cancel";
        dialog.DefaultResponse = canReuseClient ? useSaved : "choose-client";
        dialog.SetResponseAppearance(dialog.DefaultResponse, Adw.ResponseAppearance.Suggested);
        dialog.OnResponse += (_, args) => result.TrySetResult(args.Response);
        dialog.Present(Window);
        return result.Task;
    }

    internal Task<bool> Confirm(string title, string body, string action)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = Adw.AlertDialog.New(title, body);
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("accept", action);
        dialog.SetResponseAppearance("accept", Adw.ResponseAppearance.Destructive);
        dialog.CloseResponse = dialog.DefaultResponse = "cancel";
        dialog.OnResponse += (_, args) => result.TrySetResult(args.Response == "accept");
        dialog.Present(Window);
        return result.Task;
    }

    private void CloseContext()
    {
        if (contextMenu is not { } popover)
            return;
        contextMenu = null;
        popover.Popdown();
        if (popover.GetParent() is not null)
            popover.Unparent();
    }
}
