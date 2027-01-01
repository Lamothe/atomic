using System.Runtime.CompilerServices;

namespace Atomic.Files;

internal sealed class BrowserTab
{
    private readonly FileWindow owner;
    private readonly Preferences preferences;
    private readonly Gtk.Stack view = Gtk.Stack.New();
    private readonly Gtk.CustomFilter visibility;
    private readonly Gtk.FilterListModel filtered;
    private readonly Gio.ListStore empty = Gio.ListStore.New(Gio.FileInfo.GetGType());
    private readonly Gtk.SortListModel sorted;
    private readonly Gtk.MultiSelection selection;
    private readonly Gtk.GridView grid;
    private readonly Gtk.ColumnView list;
    private readonly Gtk.ColumnViewColumn nameColumn;
    private readonly Gtk.ColumnViewColumn modifiedColumn;
    private readonly Gtk.ColumnViewColumn sizeColumn;
    private readonly Gtk.ColumnViewColumn typeColumn;
    private readonly ConditionalWeakTable<Gtk.Widget, Gtk.ListItem> itemWidgets = new();
    private readonly ConditionalWeakTable<Gtk.Widget, FileThumbnailCell> thumbnailCells = new();
    private readonly Adw.StatusPage status = Adw.StatusPage.New();
    private readonly Gtk.Spinner loading = Gtk.Spinner.New();
    private readonly Gtk.Label loadingMessage = Gtk.Label.New(null);
    private readonly List<BrowserLocation> history = [];
    private GoogleDriveBrowser? driveBrowser;
    private bool emptyDropTarget;
    private Gtk.Widget? connectDrive;
    private Gtk.DirectoryList? directory;
    private Gio.Cancellable? mountCancellation;
    private Gio.Cancellable? searchCancellation;
    private Gio.ListStore? searchResults;
    private int historyIndex = -1;
    private int gridIconSize;
    private int listIconSize;
    private bool countHiddenItems;
    private Gio.File? pendingSelection;

    public BrowserTab(FileWindow owner, Preferences preferences)
    {
        this.owner = owner;
        this.preferences = preferences;
        visibility = Gtk.CustomFilter.New(item => preferences.ShowHidden || !FileSystem.IsHidden((Gio.FileInfo)item));
        filtered = Gtk.FilterListModel.New(empty, visibility);
        sorted = Gtk.SortListModel.New(filtered, null);
        selection = Gtk.MultiSelection.New(sorted);

        gridIconSize = preferences.GetIconSize(listView: false);
        listIconSize = preferences.GetIconSize(listView: true);
        countHiddenItems = preferences.ShowHidden;
        grid = Gtk.GridView.New(selection, EntryFactory(gridMode: true, gridIconSize));
        grid.MaxColumns = 20;
        grid.MinColumns = 1;
        grid.EnableRubberband = true;
        grid.AddCssClass("files-grid");
        grid.OnActivate += (_, args) => Activate(args.Position);
        EnableItemDrop(grid);

        list = Gtk.ColumnView.New(selection);
        list.EnableRubberband = true;
        list.OnActivate += (_, args) => Activate(args.Position);
        EnableItemDrop(list);
        nameColumn = AddColumn("Name", EntryFactory(gridMode: false, listIconSize), SortMode.Name, expand: true);
        sizeColumn = AddColumn("Size", SizeFactory(), SortMode.Size);
        typeColumn = AddColumn("Type", TextFactory(info => info.GetContentType() is { } type
            ? Gio.Functions.ContentTypeGetDescription(type) : "—"), SortMode.Type);
        modifiedColumn = AddColumn("Modified", ModifiedFactory(), SortMode.Modified);
        // Keep folders first even when GTK reverses the selected column's sort order.
        var ordering = Gtk.MultiSorter.New();
        ordering.Append(Gtk.CustomSorter.New<Gio.FileInfo>((left, right) =>
            FileSystem.IsDirectory(right).CompareTo(FileSystem.IsDirectory(left))));
        ordering.Append(list.GetSorter()!);
        SetSort(SortMode.Name);
        sorted.Sorter = ordering;
        list.AddCssClass("files-list");

        view.AddNamed(ScrollWithSelection(grid, enabled => grid.EnableRubberband = enabled), "grid");
        view.AddNamed(ScrollWithSelection(list, enabled => list.EnableRubberband = enabled), "list");
        view.AddNamed(status, "status");
        FileDragDrop.EnableDrop(status, (_, _) => emptyDropTarget ? CurrentDropDestination(status) : null,
            owner.TransferDropped);
        var loadingBox = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        loadingBox.Halign = loadingBox.Valign = Gtk.Align.Center;
        loadingBox.Append(loading);
        loadingBox.Append(loadingMessage);
        view.AddNamed(loadingBox, "loading");

        sorted.OnItemsChanged += (_, _) => UpdateView();
        selection.OnSelectionChanged += (_, _) => owner.UpdateSelection(this);
        var backgroundClick = Gtk.GestureClick.New();
        backgroundClick.Button = 3;
        backgroundClick.OnPressed += (_, args) =>
        {
            if (Selected().Length == 0)
                owner.ShowContext(view, args.X, args.Y);
        };
        view.AddController(backgroundClick);
    }

    public Gtk.Widget Widget => view;
    public BrowserLocation Current => historyIndex < 0 ? new BrowserLocation(FileSystem.Home) : history[historyIndex];
    public Gio.File Location => Current.File;
    public bool IsGoogleDrive => Current.IsGoogleDrive;
    public GoogleDriveBrowser? Drive => driveBrowser;
    public bool CanBack => historyIndex > 0;
    public bool CanForward => historyIndex >= 0 && historyIndex + 1 < history.Count;
    public string Query { get; private set; } = "";
    public SearchFilters Filters { get; private set; }
    public bool HasSearch => Query.Length > 0 || Filters.HasRestrictions;
    public bool SearchInProgress => searchCancellation is not null;
    public bool IsVirtual => IsGoogleDrive || Location.GetUriScheme() is "recent" or "network" or "trash" or "atomic-starred";
    public uint Count => sorted.GetNItems();

    public void Navigate(Gio.File target, bool connect = false) => Navigate(new BrowserLocation(target), connect);

    public void Navigate(BrowserLocation target, bool connect = false)
    {
        if (historyIndex < 0 || !Current.SameAs(target))
        {
            history.RemoveRange(historyIndex + 1, history.Count - historyIndex - 1);
            history.Add(target);
            historyIndex = history.Count - 1;
        }
        OpenLocation(connect);
    }

    public void Step(int direction)
    {
        if (historyIndex + direction < 0 || historyIndex + direction >= history.Count)
            return;
        historyIndex += direction;
        OpenLocation(connect: false);
    }

    public void Refresh()
    {
        if (driveBrowser is not null)
            driveBrowser.Refresh();
        else
            OpenLocation(connect: false);
    }

    // Navigate to the file's parent folder and select the file there.
    public void NavigateSelecting(Gio.File file)
    {
        var parent = file.GetParent() ?? FileSystem.Home;
        if (Location.Equal(parent) && !HasSearch)
        {
            pendingSelection = file;
            TrySelectPendingFile();
            return;
        }
        Navigate(parent);
        pendingSelection = file;
        TrySelectPendingFile();
    }

    private bool TrySelectPendingFile()
    {
        if (pendingSelection is not { } target)
            return false;
        for (uint position = 0; position < Count; position++)
        {
            if (sorted.GetObject(position) is not Gio.FileInfo info ||
                info.GetAttributeObject(FileSystem.FileAttribute) is not Gio.File file ||
                !file.Equal(target))
                continue;
            SelectOnly(position);
            if (preferences.ListView)
                list.ScrollTo(position, null, Gtk.ListScrollFlags.None, null);
            else
                grid.ScrollTo(position, Gtk.ListScrollFlags.None, null);
            return true;
        }
        return false;
    }

    public void Detach()
    {
        driveBrowser?.Dispose();
        driveBrowser = null;
        connectDrive = null;
        var previousMount = mountCancellation;
        var previousSearch = searchCancellation;
        mountCancellation = null;
        searchCancellation = null;
        previousMount?.Cancel();
        previousSearch?.Cancel();
        if (directory is not null)
            directory.Monitored = false;
        directory = null;
        filtered.Model = empty;
    }

    public void PreferencesChanged()
    {
        var gridSize = preferences.GetIconSize(listView: false);
        var listSize = preferences.GetIconSize(listView: true);
        if (gridIconSize != gridSize)
        {
            gridIconSize = gridSize;
            grid.Factory = EntryFactory(gridMode: true, gridSize);
        }
        if (listIconSize != listSize)
        {
            listIconSize = listSize;
            nameColumn.Factory = EntryFactory(gridMode: false, listSize);
        }
        var hiddenChanged = countHiddenItems != preferences.ShowHidden;
        if (hiddenChanged)
        {
            countHiddenItems = preferences.ShowHidden;
            sizeColumn.Factory = SizeFactory();
        }
        visibility.Changed(Gtk.FilterChange.Different);
        if (Location.GetUriScheme() == "atomic-starred")
            ShowStarred();
        else if (hiddenChanged && !IsVirtual && HasSearch)
            Search(Query, Filters);
        else
            UpdateView();
    }

    public Gio.FileInfo[] Selected()
    {
        using var positions = selection.GetSelection();
        var items = new List<Gio.FileInfo>();
        for (uint index = 0; index < positions.GetSize(); index++)
            if (sorted.GetObject(positions.GetNth(index)) is Gio.FileInfo info)
                items.Add(info);
        return items.ToArray();
    }

    public void SelectAll() => selection.SelectAll();

    public void SelectOnly(uint position) => selection.SelectItem(position, true);

    public void OpenSelected()
    {
        if (Selected().FirstOrDefault() is { } info)
            owner.OpenEntry(this, info);
    }

    public void OpenSelectedInNewTab()
    {
        if (Selected().FirstOrDefault() is not { } info || !FileSystem.IsDirectory(info))
            return;
        if (IsGoogleDrive)
            owner.NewTab(DriveFolder(info));
        else
            owner.NewTab(FileSystem.DestinationOf(info));
    }

    public BrowserLocation DriveFolder(Gio.FileInfo info) =>
        Current with { DriveFolder = new DriveFolderLocation(GoogleDriveItems.Id(info), info.GetDisplayName(), Current.DriveFolder) };

    public void SetSort(SortMode mode, bool reverse = false)
    {
        var column = mode switch
        {
            SortMode.Size => sizeColumn,
            SortMode.Type => typeColumn,
            SortMode.Modified => modifiedColumn,
            _ => nameColumn
        };
        list.SortByColumn(column, reverse ? Gtk.SortType.Descending : Gtk.SortType.Ascending);
    }

    public async void Search(string query, SearchFilters filters)
    {
        var text = query.Trim();
        Query = text;
        Filters = filters;
        searchCancellation?.Cancel();
        searchCancellation = null;
        // Virtual views already describe a collection. Filter the entries themselves.
        if (IsVirtual)
        {
            visibility.SetFilterFunc(item =>
            {
                var info = (Gio.FileInfo)item;
                return (preferences.ShowHidden || !FileSystem.IsHidden(info)) &&
                    filters.Matches(info) && FolderSearch.NameMatches(info, text);
            });
            UpdateView();
            return;
        }
        if (!HasSearch)
        {
            filtered.Model = (Gio.ListModel?)directory ?? empty;
            UpdateView();
            return;
        }

        var cancellation = Gio.Cancellable.New();
        searchCancellation = cancellation;
        var location = Location;
        var hidden = preferences.ShowHidden;
        var entries = Gio.ListStore.New(Gio.FileInfo.GetGType());
        SetLoading("Searching…");
        filtered.Model = entries;
        owner.UpdateSelection(this);
        try
        {
            await FolderSearch.Read(location, text, filters, hidden, cancellation, batch =>
            {
                if (searchCancellation == cancellation && !cancellation.IsCancelled())
                    entries.Splice(entries.GetNItems(), 0, batch, (uint)batch.Length);
                else
                    foreach (var info in batch)
                        info.Dispose();
            });
            if (searchCancellation != cancellation || cancellation.IsCancelled())
                return;
            searchCancellation = null;
            UpdateView();
        }
        catch (Exception error) when (error is GLib.GException or IOException)
        {
            if (searchCancellation == cancellation && !cancellation.IsCancelled())
            {
                searchCancellation = null;
                if (Count == 0)
                    SetStatus("Search failed", error.Message, "dialog-error-symbolic");
                else
                    UpdateView();
            }
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private void OpenLocation(bool connect)
    {
        Detach();
        Query = "";
        Filters = new SearchFilters(FilenamesOnly: Filters.FilenamesOnly);
        searchResults = null;
        visibility.SetFilterFunc(item => preferences.ShowHidden || !FileSystem.IsHidden((Gio.FileInfo)item));
        pendingSelection = null;
        selection.UnselectAll();
        owner.LocationChanged(this);
        if (IsGoogleDrive)
        {
            var remote = new GoogleDriveBrowser(owner, Current.DriveFolder?.Id ?? "root", UpdateView,
                () => Navigate(BrowserLocation.GoogleDriveRoot));
            driveBrowser = remote;
            var connection = Gtk.Button.NewWithLabel("Connect Google Drive…");
            connection.Halign = Gtk.Align.Center;
            connection.AddCssClass("suggested-action");
            connection.OnClicked += (_, _) => remote.ChangeAccount();
            connectDrive = connection;
            filtered.Model = remote.Model;
            remote.Start();
            return;
        }
        if (Location.GetUriScheme() == "atomic-starred")
        {
            ShowStarred();
            return;
        }
        if (connect && FileSystem.IsServer(Location))
        {
            MountAndOpen(Location, remember: true);
            return;
        }
        ReadLocation(tryMount: true);
    }

    private void ShowStarred()
    {
        searchResults = Gio.ListStore.New(Gio.FileInfo.GetGType());
        foreach (var favorite in preferences.Starred)
        {
            var file = Gio.FileHelper.NewForUri(favorite.Uri);
            var entry = FileSystem.MakeEntry(file, favorite.Name, "starred-symbolic", Gio.FileType.Shortcut);
            entry.SetAttributeString("standard::target-uri", favorite.Uri);
            searchResults.Append(entry);
        }
        filtered.Model = searchResults;
        UpdateView();
    }

    private void ReadLocation(bool tryMount)
    {
        SetLoading();
        var location = Location;
        var trashRoot = location.GetUri() == FileSystem.TrashUri;
        var source = Gtk.DirectoryList.New(FileSystem.Attributes, trashRoot ? null : location);
        directory = source;
        source.Monitored = !trashRoot;
        void Finish()
        {
            if (source != directory || source.IsLoading())
                return;
            if (source.GetError() is { } error && tryMount && FileSystem.IsServer(Location) &&
                error.Matches(Gio.Functions.IoErrorQuark(), (int)Gio.IOErrorEnum.NotMounted))
            {
                MountAndOpen(Location, remember: false);
                return;
            }
            if (trashRoot && !source.Monitored && source.GetError() is null)
            {
                // GVfs can emit an initial creation event for every item while listing Trash.
                // Enabling the monitor now reloads the model after those events.
                source.Monitored = true;
                filtered.Model = source;
            }
            UpdateView();
        }

        source.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "loading")
                Finish();
        };
        if (trashRoot)
            source.SetFile(location);
        else
            filtered.Model = source;
        Finish();
    }

    private async void MountAndOpen(Gio.File location, bool remember)
    {
        mountCancellation?.Cancel();
        var cancellation = Gio.Cancellable.New();
        mountCancellation = cancellation;
        SetLoading();
        try
        {
            await VolumeAccess.Mount(location, owner.Window, cancellation);
            if (mountCancellation != cancellation)
                return;

            mountCancellation = null;
            ReadLocation(tryMount: false);
            if (remember)
                preferences.RememberServer(location);
        }
        catch (OperationCanceledException)
        {
            if (mountCancellation == cancellation)
            {
                mountCancellation = null;
                SetStatus("Connection stopped", "Use Connect to Server to try again.", "network-server-symbolic");
            }
        }
        catch (Exception error)
        {
            if (mountCancellation == cancellation)
            {
                mountCancellation = null;
                SetStatus("Could not connect", error.Message, "network-error-symbolic");
            }
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private void Activate(uint position)
    {
        if (sorted.GetObject(position) is Gio.FileInfo entry)
            owner.OpenEntry(this, entry);
    }

    private void SetLoading(string message = "Loading…")
    {
        loadingMessage.SetText(message);
        loading.Start();
        view.VisibleChildName = "loading";
    }

    private void SetStatus(string title, string? description, string icon, Gtk.Widget? child = null, bool acceptDrops = false)
    {
        emptyDropTarget = acceptDrops;
        loading.Stop();
        status.Title = title;
        status.Description = description;
        status.IconName = icon;
        status.Child = child;
        view.VisibleChildName = "status";
        owner.UpdateSelection(this);
    }

    private void UpdateView()
    {
        if (IsGoogleDrive)
        {
            if (driveBrowser is not { } remote)
                return;
            if (remote.Loading)
            {
                SetLoading("Loading Google Drive…");
                owner.UpdateSelection(this);
                return;
            }
            if (remote.Error is { } error)
            {
                SetStatus("Could not open Google Drive", error, "dialog-error-symbolic");
                return;
            }
            if (remote.Connected == false)
            {
                if (connectDrive is Gtk.Button connection)
                {
                    connection.Sensitive = !remote.Busy;
                    connection.SetLabel(remote.CanReuseClient ? "Reconnect Google Drive…" : "Connect Google Drive…");
                }
                SetStatus("Google Drive", "Connect your Google account to read and write files in My Drive.",
                    BrowserLocation.GoogleDriveIcon, connectDrive);
                return;
            }
        }
        if (mountCancellation is not null || searchCancellation is not null && Count == 0)
            return;
        if (directory is { } source && !HasSearch)
        {
            if (source.IsLoading() && Count == 0)
                return;
            if (source.GetError() is { } error && Count == 0)
            {
                pendingSelection = null;
                SetStatus("Could not open folder", error.Message, "dialog-error-symbolic");
                return;
            }
        }
        if (Count == 0)
        {
            pendingSelection = null;
            SetStatus(HasSearch ? "No Results Found" : "Folder is Empty",
                null, HasSearch ? "edit-find-symbolic" : "folder-symbolic", acceptDrops: true);
            return;
        }
        if (pendingSelection is not null)
        {
            if (TrySelectPendingFile())
                pendingSelection = null;
            else if (!HasSearch && (directory is null || !directory.IsLoading()))
                // The folder has finished loading without the file (for example it is
                // hidden while hidden files are not shown), so there is nothing to select.
                pendingSelection = null;
        }
        loading.Stop();
        view.VisibleChildName = preferences.ListView ? "list" : "grid";
        owner.UpdateSelection(this);
    }

    public void ClockFormatChanged() => modifiedColumn.Factory = ModifiedFactory();

    private Gtk.ColumnViewColumn AddColumn(string label, Gtk.ListItemFactory factory, SortMode mode, bool expand = false)
    {
        var column = Gtk.ColumnViewColumn.New(label, factory);
        column.Expand = expand;
        column.Resizable = true;
        column.Sorter = Gtk.CustomSorter.New<Gio.FileInfo>((left, right) => Compare(left, right, mode));
        var sortMenu = Widgets.Menu([("Sort Ascending", $"sort-{mode.ToString().ToLowerInvariant()}"),
            ("Sort Descending", $"sort-{mode.ToString().ToLowerInvariant()}-reverse")]);
        column.HeaderMenu = sortMenu;
        list.AppendColumn(column);
        return column;
    }

    private static int Compare(Gio.FileInfo left, Gio.FileInfo right, SortMode mode)
    {
        var order = mode switch
        {
            SortMode.Size => FileSystem.Size(left).CompareTo(FileSystem.Size(right)),
            SortMode.Type => string.Compare(left.GetContentType(), right.GetContentType(), StringComparison.Ordinal),
            SortMode.Modified => left.GetAttributeUint64("time::modified").CompareTo(right.GetAttributeUint64("time::modified")),
            _ => 0
        };
        return order == 0 ? FileSystem.CompareNames(left, right) : order;
    }

    private void EnableItemDrop(Gtk.Widget widget)
    {
        FileDragDrop.EnableDrop(widget, (x, y) =>
        {
            if (CurrentDropDestination() is not { } destination)
                return null;
            if (ItemAt(widget, x, y) is not { Item: Gio.FileInfo info, Child: { } cell } || !FileSystem.IsDirectory(info))
                return destination;

            var folder = IsGoogleDrive ? DriveFolder(info) : new BrowserLocation(FileSystem.DestinationOf(info));
            for (var ancestor = cell.GetParent(); ancestor is not null && ancestor != widget; ancestor = ancestor.GetParent())
            {
                if (ancestor.GetCssName() is "row" or "child")
                    return new FileDragDrop.Destination(folder, ancestor);
            }
            return new FileDragDrop.Destination(folder, cell);
        }, owner.TransferDropped);
    }

    private FileDragDrop.Destination? CurrentDropDestination(Gtk.Widget? highlight = null) =>
        !IsVirtual || Drive?.CanWrite == true ? new FileDragDrop.Destination(Current, highlight) : null;

    private Gtk.ScrolledWindow ScrollWithSelection(Gtk.Widget widget, Action<bool> setRubberband)
    {
        var scroll = Widgets.Scroll(widget);
        var press = Gtk.GestureClick.New();
        press.Button = 1;
        press.PropagationPhase = Gtk.PropagationPhase.Capture;
        press.OnPressed += (_, args) =>
        {
            if (scroll.TranslateCoordinates(widget, args.X, args.Y, out var x, out var y))
                setRubberband(Location.HasUriScheme("trash") || ItemAt(widget, x, y)?.Item is not Gio.FileInfo);
        };
        scroll.AddController(press);
        return scroll;
    }

    private Gtk.ListItem? ItemAt(Gtk.Widget view, double x, double y)
    {
        for (var widget = view.Pick(x, y, Gtk.PickFlags.Default); widget is not null && widget != view; widget = widget.GetParent())
        {
            if (itemWidgets.TryGetValue(widget, out var item) ||
                widget.GetFirstChild() is { } cell && itemWidgets.TryGetValue(cell, out item))
                return item;
        }
        return null;
    }

    private Gtk.Widget TrackItem(Gtk.ListItem item, Gtk.Widget widget)
    {
        itemWidgets.Add(widget, item);
        widget.CanTarget = true;
        FileDragDrop.EnableDrag(widget, () =>
        {
            if (Location.HasUriScheme("trash") || item.Item is not Gio.FileInfo)
                return null;
            if (!selection.IsSelected(item.Position))
                SelectOnly(item.Position);
            var entries = Selected();
            if (!IsGoogleDrive)
                return new FileDragDrop.FileSources(entries.Select(FileSystem.DestinationOf).ToArray());
            if (Drive is not { Ready: true, Connection: { } connection } drive ||
                GoogleDriveTransfers.SelectDownloads(entries) is not { Length: > 0 } files)
                return null;
            return new FileDragDrop.DriveSources(files, () => drive.Ready && ReferenceEquals(drive.Connection, connection));
        });
        return widget;
    }

    private Gtk.SignalListItemFactory EntryFactory(bool gridMode, int iconSize) => Widgets.Factory(
        item =>
        {
            var cell = Gtk.Box.New(gridMode ? Gtk.Orientation.Vertical : Gtk.Orientation.Horizontal, gridMode ? 8 : 6);
            var image = Gtk.Image.New();
            image.PixelSize = iconSize;
            thumbnailCells.Add(cell, new FileThumbnailCell(image, iconSize));
            cell.Append(image);
            var label = Widgets.EllipsizedLabel();
            label.Hexpand = true;
            if (gridMode)
            {
                cell.WidthRequest = Math.Max(110, iconSize);
                label.Xalign = 0.5f;
                label.Justify = Gtk.Justification.Center;
                label.Wrap = true;
                label.WrapMode = Pango.WrapMode.WordChar;
                label.Lines = 3;
                label.Ellipsize = Pango.EllipsizeMode.Middle;
                label.MaxWidthChars = 16;
                Widgets.Margins(cell, 8, 12);
                cell.Append(label);
            }
            else
            {
                var text = Gtk.Box.New(Gtk.Orientation.Vertical, 2);
                text.Hexpand = true;
                text.Valign = Gtk.Align.Center;
                var folder = Widgets.EllipsizedLabel();
                folder.AddCssClass("caption");
                folder.AddCssClass("dim-label");
                folder.Visible = false;
                text.Append(label);
                text.Append(folder);
                cell.Append(text);
            }
            var rightClick = Gtk.GestureClick.New();
            rightClick.Button = 3;
            rightClick.OnPressed += (_, args) =>
            {
                var position = item.Position;
                if (item.Item is not Gio.FileInfo entry)
                    return;
                if (!selection.IsSelected(position))
                    SelectOnly(position);
                owner.ShowContext(cell, args.X, args.Y, entry);
            };
            cell.AddController(rightClick);
            return TrackItem(item, cell);
        },
        (item, widget) =>
        {
            var content = widget.GetLastChild();
            var text = content as Gtk.Box;
            if (item.Item is not Gio.FileInfo entry || !thumbnailCells.TryGetValue(widget, out var thumbnail) ||
                (text?.GetFirstChild() ?? content) is not Gtk.Label label)
                return;
            thumbnail.Bind(entry);

            label.SetText(entry.GetDisplayName());
            var match = HasSearch ? entry.GetAttributeObject(FileSystem.FileAttribute) as Gio.File : null;
            widget.TooltipText = match?.GetParseName() ?? entry.GetDisplayName();
            if (text?.GetLastChild() is Gtk.Label folder)
            {
                var parent = match is not null && !IsVirtual ? match.GetParent() : null;
                folder.Visible = parent is not null;
                if (parent is not null)
                {
                    var relative = Location.GetRelativePath(parent);
                    folder.SetText(string.IsNullOrEmpty(relative) ? FileSystem.Label(parent) : relative);
                }
            }
        }, widget =>
        {
            if (thumbnailCells.TryGetValue(widget, out var thumbnail))
                thumbnail.Unbind();
        });

    private Gtk.SignalListItemFactory SizeFactory()
    {
        var cells = new ConditionalWeakTable<Gtk.Widget, FolderSizeCell>();
        return Widgets.Factory(item =>
        {
            var label = Widgets.EllipsizedLabel();
            cells.Add(label, new FolderSizeCell(label));
            return TrackItem(item, label);
        }, (item, widget) =>
        {
            if (item.Item is Gio.FileInfo info && cells.TryGetValue(widget, out var cell))
                cell.Bind(info, countHiddenItems);
        }, widget =>
        {
            if (cells.TryGetValue(widget, out var cell))
                cell.Unbind();
        });
    }

    private Gtk.SignalListItemFactory ModifiedFactory() =>
        Widgets.Factory(item =>
        {
            var label = Widgets.EllipsizedLabel();
            label.Xalign = 1;
            label.AddCssClass("dim-label");
            return TrackItem(item, label);
        }, (item, widget) =>
        {
            if (item.Item is Gio.FileInfo info && widget is Gtk.Label label)
            {
                label.SetText(FileSystem.FormatModifiedRelative(info, owner.Uses24HourClock));
                label.TooltipText = FileSystem.FormatModified(info, owner.Uses24HourClock);
            }
        });

    private Gtk.SignalListItemFactory TextFactory(Func<Gio.FileInfo, string> format) =>
        Widgets.Factory(item => TrackItem(item, Widgets.EllipsizedLabel()),
            (item, widget) =>
            {
                if (item.Item is Gio.FileInfo info)
                    ((Gtk.Label)widget).SetText(format(info));
            });

    public enum SortMode { Name, Size, Type, Modified }
}
