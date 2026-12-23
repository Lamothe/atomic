namespace Atomic.Desktop.Compositor;

internal sealed record DashboardAppCatalog(DashboardApp[]? Apps, DashboardAppSection[] Sections);

internal sealed class DashboardAppGrid
{
    private const int HeadingHeight = 28;
    private readonly record struct Row(int Top, int Height, string? Heading, string? Section, DashboardApp[] Apps);
    private readonly List<Row> _rows = [];
    private readonly int _viewportHeight;

    internal DashboardAppGrid(DashboardLayout layout, DashboardAppCatalog catalog, string query = "")
    {
        Layout = layout;
        Catalog = catalog;
        Query = query;
        _viewportHeight = layout.GridHeight;
        if (layout.Rows == 0 || catalog.Apps is not { } apps)
        {
            return;
        }

        if (query.Length == 0)
        {
            AddSections(catalog, apps);
        }
        else
        {
            var results = DashboardApp.Search(apps, query);
            if (results.Length > 0)
            {
                AddGroup(results, null, null);
            }
        }

        MaximumFirstRow = Math.Max(0, _rows.Count - 1);
        while (MaximumFirstRow > 0 && Fits(MaximumFirstRow - 1, _rows.Count - 1))
        {
            MaximumFirstRow--;
        }
    }

    internal DashboardLayout Layout { get; }
    internal string Query { get; }
    internal bool HasRows => _rows.Count > 0;
    internal DashboardAppCatalog Catalog { get; }
    internal int MaximumFirstRow { get; }
    internal int ScrollOffset(int row) => _rows.Count > 0 ? _rows[row].Top : 0;
    internal int ViewportHeight => _viewportHeight;

    private void AddSections(DashboardAppCatalog catalog, DashboardApp[] apps)
    {
        var assignments = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var section in catalog.Sections)
        {
            foreach (var id in section.AppIds)
            {
                assignments.Add(id, section.Name);
            }
        }
        var grouped = apps.ToLookup(app => assignments.GetValueOrDefault(app.Id));
        foreach (var section in catalog.Sections)
        {
            AddGroup(grouped[section.Name], section.Name, section.Name);
        }
        if (grouped[null].Any())
        {
            AddGroup(grouped[null], catalog.Sections.Length > 0 ? "Other apps" : null, null);
        }
    }

    private void AddGroup(IEnumerable<DashboardApp> apps, string? heading, string? section)
    {
        foreach (var rowApps in apps.Chunk(Layout.Columns).DefaultIfEmpty([]))
        {
            var headingHeight = heading is null ? 0 : HeadingHeight;
            var height = rowApps.Length > 0 ? Math.Min(_viewportHeight, Layout.RowHeight + headingHeight) : headingHeight;
            var top = _rows.Count == 0 ? 0 : _rows[^1].Top + _rows[^1].Height;
            _rows.Add(new(top, height, heading, section, rowApps));
            heading = null;
            section = null;
        }
    }

    private bool Fits(int first, int last) => _rows[last].Top + _rows[last].Height - _rows[first].Top <= _viewportHeight;

    internal IEnumerable<int> VisibleRows(int first)
    {
        for (var row = first; row < _rows.Count && Fits(first, row); row++)
        {
            yield return row;
        }
    }

    internal (string Title, string? Section, Rect Bounds)? Heading(int row, int first)
    {
        var item = _rows[row];
        var panel = Layout.Applications;
        var padding = DashboardLayout.GridPadding;
        return item.Heading is { } title
            ? (title, item.Section, new Rect(panel.X + padding, Layout.GridTop + item.Top - _rows[first].Top,
                panel.W - 2 * padding - 12, HeadingHeight))
            : null;
    }

    internal static Rect HeadingMenuButton(Rect heading) => new(heading.X + heading.W - 29, heading.Y + 2, 29, 24);

    internal DashboardApp[] AppsInRow(int row) => _rows[row].Apps;

    internal Rect Tile(int row, int column, int first)
    {
        var item = _rows[row];
        var heading = item.Heading is null ? 0 : HeadingHeight;
        var tile = Layout.Tile(column);
        return tile with { Y = tile.Y + item.Top - _rows[first].Top + heading, H = item.Height - heading - 6 };
    }

    internal (DashboardApp App, Rect Bounds)? HitApp(int first, int x, int y)
    {
        foreach (var row in VisibleRows(first))
        {
            var apps = _rows[row].Apps;
            for (var column = 0; column < apps.Length; column++)
            {
                var tile = Tile(row, column, first);
                if (tile.Contains(x, y))
                {
                    return (apps[column], tile);
                }
            }
        }
        return null;
    }

    internal (string Section, Rect Bounds)? HitSection(int first, int x, int y)
    {
        foreach (var row in VisibleRows(first))
        {
            if (Heading(row, first) is { Section: { } section, Bounds: var bounds } && bounds.Contains(x, y))
            {
                return (section, bounds);
            }
        }
        return null;
    }

    internal int AppIndex(int row, int column) => row * Layout.Columns + column;

    internal DashboardApp? AppAt(int index)
    {
        var row = index / Layout.Columns;
        var column = index % Layout.Columns;
        return index >= 0 && row < _rows.Count && column < _rows[row].Apps.Length ? _rows[row].Apps[column] : null;
    }

    internal int MoveSelection(int current, int first, int horizontal, int vertical)
    {
        if (AppAt(current) is null)
        {
            var row = _rows.FindIndex(first, item => item.Apps.Length > 0);
            if (row < 0)
            {
                row = _rows.FindLastIndex(item => item.Apps.Length > 0);
            }
            return row < 0 ? -1 : AppIndex(row, 0);
        }

        if (vertical != 0)
        {
            var column = current % Layout.Columns;
            for (var row = current / Layout.Columns + vertical; row >= 0 && row < _rows.Count; row += vertical)
            {
                if (_rows[row].Apps.Length > 0)
                {
                    return AppIndex(row, Math.Min(column, _rows[row].Apps.Length - 1));
                }
            }
        }
        else
        {
            for (var index = current + horizontal; index >= 0 && index < _rows.Count * Layout.Columns; index += horizontal)
            {
                if (AppAt(index) is not null)
                {
                    return index;
                }
            }
        }
        return current;
    }

    internal int Reveal(int first, int selection)
    {
        var row = selection / Layout.Columns;
        first = Math.Min(first, row);
        while (first < MaximumFirstRow && !Fits(first, row))
        {
            first++;
        }
        return first;
    }
}
