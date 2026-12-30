using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using static Atomic.Desktop.Compositor.DashboardWidgetChrome;

namespace Atomic.Desktop.Compositor;

internal enum DashboardPage { Applications, Weather, Calendar, Display, Audio }

internal readonly record struct DashboardLayout(Rect Glass, Rect Applications, Rect Weather, Rect Calendar,
    Rect Display, Rect Audio, Rect Tabs)
{
    internal const int GridPadding = 8;
    private const int MinimumGridRowHeight = 102;
    internal const int TabCount = 5;
    private const int CalendarCardHeight = 232;
    internal const int WeatherCardHeight = 180;

    internal bool Compact => Tabs.W > 0;
    internal bool TightDisplay => Compact && Display.H > Audio.H;
    internal int Columns => Math.Max(1, (Applications.W - 2 * GridPadding - 12) / 108);
    internal const int SearchHeight = 40;
    internal const int SearchIdleWidth = 240;
    internal Rect SearchBox => new(Applications.X + GridPadding, Applications.Y + GridPadding,
        Math.Max(0, Applications.W - 2 * GridPadding - 12), SearchHeight);
    internal Rect SearchField(bool active) => active ? SearchBox :
        new(SearchBox.X + (SearchBox.W - Math.Min(SearchIdleWidth, SearchBox.W)) / 2, SearchBox.Y,
            Math.Min(SearchIdleWidth, SearchBox.W), SearchHeight);
    internal Rect ClearSearchButton(Rect field) => new(field.X + field.W - field.H, field.Y, field.H, field.H);
    internal int GridTop => SearchBox.Y + SearchBox.H + 6;
    internal int GridHeight => Math.Max(0, Applications.Y + Applications.H - GridPadding - GridTop);
    // Keep a row on short (including scaled) displays.
    internal int Rows => GridHeight < 78 ? 0 : Math.Max(1, GridHeight / MinimumGridRowHeight);
    internal int PageSize => Columns * Rows;
    private int ColumnWidth => (Applications.W - 2 * GridPadding - 12) / Columns;
    internal int RowHeight => Rows == 0 ? MinimumGridRowHeight : GridHeight / Rows;
    internal Rect Tile(int index) => new(Applications.X + GridPadding + index % Columns * ColumnWidth,
        GridTop + index / Columns * RowHeight, ColumnWidth - 6, RowHeight - 6);
    internal int TileAt(int x, int y)
    {
        var start = Tile(0);
        if (x < start.X || y < start.Y || ColumnWidth <= 0)
        {
            return -1;
        }
        var column = (x - start.X) / ColumnWidth;
        var row = (y - start.Y) / RowHeight;
        var index = row * Columns + column;
        return row < Rows && column < Columns && Tile(index).Contains(x, y) ? index : -1;
    }

    internal Rect Tab(DashboardPage page) =>
        new(Tabs.X + (int)page * (Tabs.W / TabCount), Tabs.Y, Tabs.W / TabCount - 4, Tabs.H);

    internal static DashboardLayout Create(int width, int height)
    {
        var margin = width >= 1000 && height >= 660 ? 24 : 10;
        var available = height - Shell.BarHeight - 16 - margin;
        // Keep the wide layout while its cards fit. On a shorter workspace
        // (such as 1080p at 125%), trade extra spacing for room before using tabs.
        const int cardsHeight = WeatherCardHeight + CalendarCardHeight + DashboardDisplay.HomeHeight +
            SettingsPanel.DashboardHeight + DashboardPower.Height;
        const int roomyPadding = 24;
        const int roomyGap = 12;
        const int minimumPadding = 10;
        const int minimumGap = 8;
        var roomy = available >= cardsHeight + 2 * roomyPadding + 4 * roomyGap;
        var verticalPadding = roomy ? roomyPadding : minimumPadding;
        var sectionGap = roomy ? roomyGap : Math.Clamp((available - cardsHeight - 2 * verticalPadding) / 4, minimumGap, roomyGap);
        var compact = width < 850 || available < cardsHeight + 2 * verticalPadding + 4 * sectionGap;
        var glass = new Rect(margin, margin, Math.Max(0, width - 2 * margin),
            Math.Max(0, available - (compact ? 38 : 0)));

        if (compact)
        {
            var veryShort = height < 220;
            var tabs = veryShort ? new Rect(4, 6, Math.Max(0, width - 8), 26) :
                new Rect(glass.X + 12, glass.Y + 12, Math.Max(0, glass.W - 24), 36);
            var body = new Rect(tabs.X, tabs.Y + (veryShort ? 30 : 46), tabs.W, Math.Max(0, glass.H - 72));
            // At high zoom, use the footer space on the Display tab so the
            // scale picker remains accessible even on small touchscreens.
            var displayArea = body.H < DashboardDisplay.HomeHeight
                ? body with { H = Math.Max(body.H, height - Shell.BarHeight - (veryShort ? 2 : 8) - body.Y) } : body;
            return new(glass, body, body, body, displayArea, body, tabs);
        }

        const int sidebar = 350;
        var contentWidth = Math.Min(1340, glass.W - 64);
        var left = (width - contentWidth) / 2;
        var top = glass.Y + verticalPadding;
        var apps = new Rect(left, top, contentWidth - sidebar - 24, glass.H - 2 * verticalPadding);
        var weather = new Rect(apps.X + apps.W + 24, top, sidebar, WeatherCardHeight);
        var calendar = new Rect(weather.X, weather.Y + weather.H + sectionGap, sidebar, CalendarCardHeight);
        var displayY = calendar.Y + calendar.H + sectionGap;
        var sidebarBottom = apps.Y + apps.H - DashboardPower.Height - sectionGap;
        var display = new Rect(weather.X, displayY, sidebar, DashboardDisplay.HomeHeight);
        var audioY = displayY + display.H + sectionGap;
        var audio = new Rect(weather.X, audioY, sidebar, sidebarBottom - audioY);
        return new(glass, apps, weather, calendar, display, audio, default);
    }

    internal int DisplayHeightLimit => Compact ? Display.H : Display.H + Audio.H - SettingsPanel.DashboardHeight;

    internal DashboardLayout WithDisplayHeight(int height)
    {
        if (Compact) return this;
        height = Math.Min(height, DisplayHeightLimit);
        var change = height - Display.H;
        return this with { Display = Display with { H = height }, Audio = Audio with { Y = Audio.Y + change, H = Audio.H - change } };
    }
}

internal sealed class Dashboard
{
    private byte[] _backdrop = [];
    private readonly Func<DashboardApp[]> _installed;
    private readonly Func<string, int, IconImage?> _icon;
    internal DashboardWidgetModules Widgets { get; } = new();
    private readonly ConcurrentDictionary<(string Icon, int Size), Lazy<Task<IconImage?>>> _icons = [];
    private readonly SemaphoreSlim _iconLoads = new(4);
    private readonly string _appSectionsPath;
    private volatile DashboardAppCatalog _appCatalog = new(null, []);
    private volatile DashboardAppGrid? _appGrid;
    private volatile bool _open;
    private int _opening;
    // A negative value reserves the modal slot while the helper starts.
    private int _dialogProcess;
    private volatile DashboardPage _page;
    private volatile int _firstRow;
    private volatile int _keyboardIndex = -1;
    private volatile string _query = string.Empty;
    private volatile bool _searchFocused;
    private volatile DashboardAppMenu? _menu;
    private int _audioScroll;
    private int _displayScroll;
    private int _scrollRemainder;
    private readonly object _appLoadLock = new();
    private (string Text, Rect Anchor)? _hoverTitle;
    private int _hoverGeneration;
    private long _hoverStarted;

    internal Dashboard(Func<DashboardApp[]>? installed = null, DashboardWeather? weather = null,
        string? appSectionsPath = null)
    {
        _icon = Icon;
        _installed = installed ?? (() => DashboardApp.Installed(DesktopLocator.DefaultSearchDirs()));
        _appSectionsPath = appSectionsPath ?? DashboardAppSections.DefaultPath();
        Weather = weather ?? new DashboardWeather();
        Weather.Dirty = Notify;
    }

    internal DashboardWeather Weather { get; }
    internal DashboardCalendar Calendar { get; } = new();
    internal DashboardDisplay Display { get; } = new();
    internal DashboardLayout Layout(int width, int height) => DashboardLayout.Create(width, height).WithDisplayHeight(Display.Height);
    internal bool ShowsPower(DashboardLayout layout) => !layout.TightDisplay || Page != DashboardPage.Display;
    internal Action? Dirty { get; set; }
    internal bool IsOpen => _open;
    internal int Opening => Volatile.Read(ref _opening);
    internal int DialogProcess => Volatile.Read(ref _dialogProcess);
    internal bool TryBeginDialog() => Interlocked.CompareExchange(ref _dialogProcess, -1, 0) == 0;
    internal void SetDialogProcess(int pid)
    {
        Volatile.Write(ref _dialogProcess, pid);
        Notify();
    }

    internal bool MenuOpen => _menu is not null;
    internal Rect MenuBounds => _menu?.Bounds ?? default;
    internal DashboardAppMenu? Menu { get => _menu; set => _menu = value; }
    internal int HitMenu((int X, int Y) pointer) => _menu?.Hit(pointer.X, pointer.Y) ?? -1;
    internal DashboardPage Page => _page;
    internal IReadOnlyList<DashboardAppSection> AppSections => _appCatalog.Sections;

    internal void Open(DashboardPage page = DashboardPage.Applications)
    {
        _firstRow = 0;
        _query = string.Empty;
        _searchFocused = false;
        Calendar.Reset();
        _keyboardIndex = -1;
        _scrollRemainder = 0;
        _audioScroll = _displayScroll = 0;
        _menu = null;
        _page = page;
        if (!_open)
        {
            Interlocked.Increment(ref _opening);
            _open = true;
        }
        Weather.Refresh();
        RefreshApps();
    }

    internal void RefreshApps()
    {
        _ = Task.Run(() =>
        {
            lock (_appLoadLock)
            {
                var sections = _appCatalog.Sections;
                try
                {
                    sections = DashboardAppSections.Read(_appSectionsPath);
                }
                catch (Exception error) when (IsAppSectionError(error))
                {
                    Console.Error.WriteLine($"dashboard: cannot load app sections: {error.Message}");
                }
                _appCatalog = new(_installed(), sections);
            }
            Notify();
        });
    }

    internal static bool IsAppSectionError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    internal void MoveAppToSection(string appId, string? name, bool create = false) =>
        EditAppSections(sections => DashboardAppSections.Move(sections, appId, name, create));

    internal void RenameAppSection(string currentName, string newName) =>
        EditAppSections(sections => DashboardAppSections.Rename(sections, currentName, newName));

    internal void MoveAppSection(string name, int direction) => EditAppSections(sections =>
    {
        var index = Array.FindIndex(sections, section => section.Name == name);
        var destination = index + direction;
        if (index < 0 || destination < 0 || destination >= sections.Length)
        {
            return sections;
        }
        var reordered = sections.ToArray();
        (reordered[index], reordered[destination]) = (sections[destination], sections[index]);
        return reordered;
    });

    internal void RemoveAppSection(string name) =>
        EditAppSections(sections => [.. sections.Where(section => section.Name != name)]);

    private void EditAppSections(Func<DashboardAppSection[], DashboardAppSection[]> edit)
    {
        lock (_appLoadLock)
        {
            var sections = DashboardAppSections.Read(_appSectionsPath);
            var updated = edit(sections);
            if (ReferenceEquals(updated, sections))
            {
                return;
            }
            DashboardAppSections.Save(_appSectionsPath, updated);
            _keyboardIndex = -1;
            _appCatalog = _appCatalog with { Sections = updated };
        }
        Notify();
    }

    private DashboardAppGrid AppGrid(DashboardLayout layout)
    {
        var catalog = _appCatalog;
        var grid = _appGrid;
        var query = _query;
        return grid is not null && ReferenceEquals(grid.Catalog, catalog) && grid.Layout == layout && grid.Query == query
            ? grid : _appGrid = new(layout, catalog, query);
    }

    private int FirstAppRow(DashboardAppGrid grid) => Math.Clamp(_firstRow, 0, grid.MaximumFirstRow);

    internal void Close()
    {
        _open = false;
        Display.Back();
        _hoverTitle = null;
        Interlocked.Increment(ref _hoverGeneration);
        _menu = null;
    }

    private void Notify()
    {
        if (_open)
        {
            Dirty?.Invoke();
        }
    }

    internal bool Searching => _query.Length > 0;
    internal bool SearchFocused => _searchFocused || Searching;
    internal void FocusSearch() { _searchFocused = true; Notify(); }
    internal void UnfocusSearch() { _searchFocused = false; Notify(); }

    internal void AppendSearch(char character)
    {
        var query = _query;
        if (query.Length < 128 && (query.Length > 0 || !char.IsWhiteSpace(character)))
        {
            SetSearch(query + character);
        }
    }

    internal void BackspaceSearch()
    {
        if (Searching)
        {
            SetSearch(_query[..^1]);
        }
    }

    internal void ClearSearch() => SetSearch(string.Empty);

    private void SetSearch(string query)
    {
        _searchFocused = query.Length > 0;
        SelectPage(DashboardPage.Applications);
        _firstRow = 0;
        _scrollRemainder = 0;
        _keyboardIndex = -1;
        _query = query;
        Notify();
    }

    internal void SelectPage(DashboardPage page)
    {
        if (page != DashboardPage.Display) Display.Back();
        _audioScroll = _displayScroll = 0;
        _page = page;
        _menu = null;
    }

    internal bool TrySelectTab(DashboardLayout layout, int x, int y)
    {
        if (!layout.Compact || !layout.Tabs.Contains(x, y))
        {
            return false;
        }

        var tab = (x - layout.Tabs.X) / Math.Max(1, layout.Tabs.W / DashboardLayout.TabCount);
        SelectPage((DashboardPage)Math.Min(tab, (int)DashboardPage.Audio));
        return true;
    }

    internal bool Scroll(DashboardLayout layout, int x, int y, int value)
    {
        if ((layout.Compact && Page != DashboardPage.Applications) || !layout.Applications.Contains(x, y) || value == 0)
        {
            return false;
        }

        _scrollRemainder += value;
        var rows = _scrollRemainder / 10;
        _scrollRemainder %= 10;
        var previous = _firstRow;
        var menuWasOpen = _menu is not null;
        var hadSelection = _keyboardIndex >= 0;
        var grid = AppGrid(layout);
        _firstRow = Math.Clamp(FirstAppRow(grid) + rows, 0, grid.MaximumFirstRow);
        _menu = null;
        _keyboardIndex = -1;
        return _firstRow != previous || menuWasOpen || hadSelection;
    }

    private (DashboardApp App, Rect Bounds)? HitApp(DashboardLayout layout, int x, int y)
    {
        if ((layout.Compact && Page != DashboardPage.Applications) || !layout.Applications.Contains(x, y))
        {
            return null;
        }

        var grid = AppGrid(layout);
        return grid.HitApp(FirstAppRow(grid), x, y);
    }

    internal DashboardApp? AppAt(DashboardLayout layout, int x, int y) => HitApp(layout, x, y)?.App;

    internal (string Section, Rect Bounds)? AppSectionAt(DashboardLayout layout, int x, int y)
    {
        if ((layout.Compact && Page != DashboardPage.Applications) || !layout.Applications.Contains(x, y))
        {
            return null;
        }
        var grid = AppGrid(layout);
        return grid.HitSection(FirstAppRow(grid), x, y);
    }

    internal Rect HoverTile(DashboardLayout layout, (int X, int Y) pointer) =>
        HitApp(layout, pointer.X, pointer.Y)?.Bounds ?? default;

    // Keep the hit testing in step with the two-line app label drawing.
    internal (string Text, Rect Anchor)? TitleAt(DashboardLayout layout, (int X, int Y) point)
    {
        if (_menu is not null) return null;
        if (HitApp(layout, point.X, point.Y) is { } hit)
        {
            var (app, tile) = hit;
            var width = tile.W - 10;
            var name = app.Name;
            if (ShellText.Measure(name, 14).Width <= width) return null;
            for (var split = name.LastIndexOf(' '); split > 0; split = name.LastIndexOf(' ', split - 1))
            {
                if (ShellText.Measure(name[..split], 14).Width <= width)
                    return ShellText.Measure(name[(split + 1)..], 14).Width > width ? (name, tile) : null;
            }
            return (name, tile);
        }
        return null;
    }

    internal void UpdateTitleHover(DashboardLayout layout, (int X, int Y) point)
    {
        var title = TitleAt(layout, point);
        if (_hoverTitle == title) return;
        _hoverTitle = title;
        _hoverStarted = Environment.TickCount64;
        var generation = Interlocked.Increment(ref _hoverGeneration);
        Dirty?.Invoke();
        if (title is null) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(650);
            if (_open && Volatile.Read(ref _hoverGeneration) == generation) Dirty?.Invoke();
        });
    }

    private void DrawTitlePopup(Span<byte> pixels, int stride, int scale, in DamageRect damage,
        DashboardLayout layout, (int X, int Y)? pointer)
    {
        if (pointer is not { } point || _hoverTitle is not { } title || TitleAt(layout, point) != title ||
            Environment.TickCount64 - _hoverStarted < 650) return;
        var outputWidth = stride / 4 / scale;
        var outputHeight = pixels.Length / stride / scale;
        const int padding = 12;
        var text = ShellText.Fit(title.Text, 14, Math.Max(0, outputWidth - 2 * (padding + 8)));
        var width = ShellText.Measure(text, 14).Width + 2 * padding;
        var x = Math.Clamp(title.Anchor.X + (title.Anchor.W - width) / 2, 8, Math.Max(8, outputWidth - width - 8));
        var y = title.Anchor.Y >= 36 ? title.Anchor.Y - 36 : Math.Min(outputHeight - 28, title.Anchor.Y + title.Anchor.H + 8);
        new DockLabel(text, new Rect(x, y, width, 28)).Draw(pixels, stride, scale, damage);
    }

    internal void MoveSelection(DashboardLayout layout, int horizontal, int vertical)
    {
        if (layout.Compact && Page != DashboardPage.Applications)
        {
            return;
        }

        _menu = null;
        var grid = AppGrid(layout);
        var first = FirstAppRow(grid);
        var selected = grid.MoveSelection(SelectedIndex(grid, first), first, horizontal, vertical);
        _keyboardIndex = selected;
        if (selected >= 0)
        {
            _firstRow = grid.Reveal(first, selected);
        }
    }

    private int SelectedIndex(DashboardAppGrid grid, int first) => _keyboardIndex >= 0 || grid.Query.Length == 0
        ? _keyboardIndex : grid.AppIndex(first, 0);

    internal DashboardApp? SelectedApp(DashboardLayout layout)
    {
        var grid = AppGrid(layout);
        return grid.AppAt(SelectedIndex(grid, FirstAppRow(grid)));
    }

    internal string? WeatherLinkAt(DashboardLayout layout, int x, int y)
    {
        if (layout.Compact && Page != DashboardPage.Weather)
        {
            return null;
        }
        var view = Weather.View;
        if (view.BomUrl is not null && WeatherLink(layout.Weather, right: true).Contains(x, y))
        {
            return view.BomUrl;
        }
        return view.Forecast is not null && WeatherLink(layout.Weather, right: false).Contains(x, y)
            ? "https://open-meteo.com/" : null;
    }

    internal Rect AudioPanel(DashboardLayout layout, ISettingsPanel settings) =>
        ScrollPanel(layout.Audio, settings.PanelRect(default, layout.Audio.W, layout.Audio.H).H, Volatile.Read(ref _audioScroll));

    internal Rect DisplayPanel(DashboardLayout layout) => ScrollPanel(layout.Display, Display.HeightFor(layout.TightDisplay), Volatile.Read(ref _displayScroll));

    private static Rect ScrollPanel(Rect viewport, int height, int scroll) =>
        viewport with { Y = viewport.Y - Math.Clamp(scroll, 0, Math.Max(0, height - viewport.H)), H = height };

    internal void PressDisplay(DashboardLayout layout, Rect panel, int x, int y)
    {
        var height = Display.HeightFor(layout.TightDisplay);
        Display.Press(panel, x, y, layout.TightDisplay);
        if (height != Display.HeightFor(layout.TightDisplay)) _displayScroll = 0;
        Notify();
    }

    internal void OutputScaleChanged(int width, int height)
    {
        if (IsOpen) _page = DashboardPage.Display;
        _audioScroll = _displayScroll = 0;
        _firstRow = _scrollRemainder = 0;
        _keyboardIndex = -1;
        _menu = null;
        _hoverTitle = null;
        Interlocked.Increment(ref _hoverGeneration);
        Display.Resolution?.Resize(DashboardLayout.Create(width, height).DisplayHeightLimit);
        Notify();
    }

    internal bool BackFromDisplay(DashboardLayout layout)
    {
        if ((layout.Compact && Page != DashboardPage.Display) || !Display.Back()) return false;
        _displayScroll = 0;
        Notify();
        return true;
    }

    internal Rect ScrollSettings(DashboardLayout layout, ISettingsPanel settings, int x, int y, int value)
    {
        if ((!layout.Compact || Page == DashboardPage.Audio) && layout.Audio.Contains(x, y))
        {
            return ScrollCard(layout.Audio, AudioPanel(layout, settings), ref _audioScroll, value);
        }
        if ((!layout.Compact || Page == DashboardPage.Display) && layout.Display.Contains(x, y))
        {
            return ScrollCard(layout.Display, DisplayPanel(layout), ref _displayScroll, value);
        }
        return default;
    }

    private static Rect ScrollCard(Rect viewport, Rect panel, ref int scroll, int value)
    {
        var previous = viewport.Y - panel.Y;
        var next = Math.Clamp(previous + value * 4, 0, Math.Max(0, panel.H - viewport.H));
        Volatile.Write(ref scroll, next);
        return previous != next ? viewport : default;
    }

    internal void CaptureBackdrop(ReadOnlySpan<byte> pixels, int width, int height, int stride, int scale)
    {
        var length = checked(width * height * 4);
        if (_backdrop.Length != length)
        {
            _backdrop = GC.AllocateUninitializedArray<byte>(length);
        }

        // Blur below logical resolution to keep the opening frame quick at 4K.
        var factor = 2 * scale;
        var smallWidth = (width + factor - 1) / factor;
        var smallHeight = (height + factor - 1) / factor;
        var samples = new uint[smallWidth * smallHeight];
        var source = MemoryMarshal.Cast<byte, uint>(pixels);
        var rowStride = stride / 4;
        for (var y = 0; y < smallHeight; y++)
        {
            var top = y * factor * rowStride;
            var bottom = Math.Min(y * factor + factor - 1, height - 1) * rowStride;
            for (var x = 0; x < smallWidth; x++)
            {
                var left = x * factor;
                var right = Math.Min(left + factor - 1, width - 1);
                var topSample = Blitter.MixOpaque(source[top + left], source[top + right], 128);
                var bottomSample = Blitter.MixOpaque(source[bottom + left], source[bottom + right], 128);
                samples[y * smallWidth + x] = Blitter.MixOpaque(topSample, bottomSample, 128);
            }
        }

        var small = MemoryMarshal.AsBytes(samples.AsSpan());
        new FrostedGlass(tinted: false).BlurBackdrop(small, smallWidth, smallHeight, radius: 5, dimming: 102);
        Blitter.Blit(_backdrop, width, height, width * 4, small, smallWidth, smallHeight, smallWidth * 4,
            ShmFormats.Xrgb8888, 0, 0, width, height);
    }

    internal void DrawBackdrop(Span<byte> pixels, int width, int height, int stride, in DamageRect damage) =>
        Blitter.Copy(pixels, width, height, stride, _backdrop, width, height, 0, 0, damage);

    internal void Draw(Span<byte> pixels, int width, int height, int stride, int scale, in DamageRect damage,
        ISettingsPanel settings, (int X, int Y)? pointer)
    {
        DrawBackdrop(pixels, width, height, stride, damage);
        var layout = Layout(width / scale, height / scale);
        if (ShowsPower(layout)) DashboardPower.Draw(pixels, stride, scale, layout, height / scale, damage, pointer);
        if (!damage.Intersects(layout.Glass.ToDamage(scale)) &&
            !(layout.TightDisplay && Page == DashboardPage.Display && damage.Intersects(layout.Display.ToDamage(scale))))
        {
            return;
        }
        Weather.Refresh();

        var page = Page;
        if (layout.Compact && damage.Intersects(layout.Tabs.ToDamage(scale)))
        {
            foreach (var item in Enum.GetValues<DashboardPage>())
            {
                var tab = layout.Tab(item);
                DrawGlass(pixels, stride, scale, tab, damage, radius: 10);
                if (item == page)
                {
                    Chrome.BlendRoundedRect(pixels, stride, tab, 10, 0x19FFFFFF, scale, damage);
                }
                var name = item == DashboardPage.Applications ? "Apps" : item.ToString();
                var em = tab.W < 95 ? 12 : 14;
                CenteredLabel(pixels, stride, scale, name, tab with { X = tab.X + 4, W = Math.Max(0, tab.W - 8) }, em);
            }
        }
        var active = Widgets.Active;
        settings = active.Settings ?? settings;
        var appGrid = AppGrid(layout);
        var firstAppRow = FirstAppRow(appGrid);
        var frame = new DashboardWidgetFrame(width, height, stride, scale, damage, layout, pointer,
            new(appGrid, firstAppRow, SelectedIndex(appGrid, firstAppRow), _menu, _icon, _searchFocused), Weather.View, Calendar,
            settings, AudioPanel(layout, settings), Display, DisplayPanel(layout));
        Paint(active, DashboardPage.Applications, layout.Applications, pixels, frame, page);
        Paint(active, DashboardPage.Weather, layout.Weather, pixels, frame, page);
        Paint(active, DashboardPage.Calendar, layout.Calendar, pixels, frame, page);
        Paint(active, DashboardPage.Display, layout.Display, pixels, frame, page);
        if (settings.IsOpen)
        {
            Paint(active, DashboardPage.Audio, layout.Audio, pixels, frame, page);
        }
        DrawTitlePopup(pixels, stride, scale, damage, layout, pointer);
    }

    private static void Paint(DashboardWidgetSet active, DashboardPage widget, Rect bounds, Span<byte> pixels,
        in DashboardWidgetFrame frame, DashboardPage page)
    {
        if ((!frame.Layout.Compact || page == widget) && frame.Damage.Intersects(bounds.ToDamage(frame.Scale)))
        {
            active[widget].Draw(pixels, frame);
        }
    }

    internal bool CalendarVisible(DashboardLayout layout) => !layout.Compact || Page == DashboardPage.Calendar;

    internal static Rect CalendarPanel(Rect bounds) => bounds with { H = Math.Min(232, bounds.H) };

    internal int CalendarHover(DashboardLayout layout, (int X, int Y) pointer) =>
        CalendarVisible(layout) ? DashboardCalendar.Hover(CalendarPanel(layout.Calendar), pointer) : 0;

    internal bool PressCalendar(DashboardLayout layout, int x, int y) =>
        CalendarVisible(layout) && Calendar.Click(CalendarPanel(layout.Calendar), x, y);

    internal static Rect WeatherCard(Rect bounds) => bounds with { H = Math.Min(bounds.H, DashboardLayout.WeatherCardHeight) };

    internal static Rect WeatherLink(Rect box, bool right)
    {
        var card = WeatherCard(box);
        if (card.H < 140) return default;
        var width = Math.Max(0, card.W - 48) / 2;
        return new(card.X + 24 + (right ? width : 0), card.Y + card.H - 32, width, 22);
    }

    private IconImage? Icon(string icon, int size)
    {
        if (string.IsNullOrWhiteSpace(icon))
        {
            return null;
        }

        var task = _icons.GetOrAdd((icon, size), key => new Lazy<Task<IconImage?>>(() =>
        {
            var load = Task.Run<IconImage?>(async () =>
            {
                await _iconLoads.WaitAsync().ConfigureAwait(false);
                try
                {
                    var path = IconResolver.Resolve(key.Icon, DesktopLocator.DefaultDataRoots());
                    return path is null ? null : IconLoader.Load(path, key.Size);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    return null;
                }
                finally
                {
                    _iconLoads.Release();
                }
            });
            _ = load.ContinueWith(completed =>
            {
                if (completed.IsCompletedSuccessfully && completed.Result is not null)
                {
                    Notify();
                }
            }, TaskScheduler.Default);
            return load;
        })).Value;
        if (!task.IsCompleted)
        {
            return null;
        }

        return task.IsCompletedSuccessfully ? task.Result : null;
    }

}
