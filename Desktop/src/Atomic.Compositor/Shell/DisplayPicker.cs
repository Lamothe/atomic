namespace Atomic.Desktop.Compositor;

/// <summary>A touch-sized list that keeps its navigation visible on short displays.</summary>
internal abstract class DisplayPicker(string title, string[] choices, int viewportHeight, bool compactColumns = false, bool nextLogin = true)
{
    internal const int RowHeight = 36;
    internal const int Padding = 6;
    private const int MaxChoices = 7;
    private sealed record Geometry(int Columns, int PageSize, int RowHeight);
    private volatile Geometry _geometry = Fit(choices.Length, viewportHeight, compactColumns);
    private volatile int _page;
    private bool _open;

    internal bool IsOpen
    {
        get => _open;
        set
        {
            _open = value;
            if (!value) _page = 0;
        }
    }

    private bool HasMore(Geometry geometry) => choices.Length > geometry.PageSize;
    private int Count(Geometry geometry, int first) => Math.Min(geometry.PageSize, choices.Length - first);

    // Keep the panel and the paging control stationary on the last page.
    internal int Height
    {
        get
        {
            var geometry = _geometry;
            var rows = (Count(geometry, 0) + geometry.Columns - 1) / geometry.Columns;
            return (rows + (HasMore(geometry) ? 2 : 1)) * geometry.RowHeight + 2 * Padding;
        }
    }

    internal void Resize(int height)
    {
        IsOpen = false;
        _geometry = Fit(choices.Length, height, compactColumns);
    }
    protected int SelectedIndex { get; set; } = -1;
    internal string Summary { get; private protected set; } = "";

    private static Geometry Fit(int choices, int height, bool wrap)
    {
        if (!wrap) return new(1, PageSize(choices, height), RowHeight);
        var available = Math.Max(0, height - 2 * Padding);
        var rows = Math.Max(1, available / RowHeight - 1);
        var columns = available < 78 ? choices : Math.Clamp((choices + rows - 1) / rows, 1, 3);
        var required = (choices + columns - 1) / columns + 1;
        return new(columns, choices, Math.Clamp(available / required, 22, RowHeight));
    }

    private static int PageSize(int choices, int height)
    {
        var rows = (height - 2 * Padding) / RowHeight;
        return choices <= Math.Min(MaxChoices, rows - 1) ? choices : Math.Clamp(rows - 2, 1, MaxChoices);
    }

    internal void Press(Rect panel, int x, int y)
    {
        if (x < panel.X + 12 || x >= panel.X + panel.W - 12) return;
        var offset = y - panel.Y - Padding;
        if (offset < 0) return;
        var geometry = _geometry;
        var row = offset / geometry.RowHeight;
        var page = _page;
        var first = page * geometry.PageSize;
        if (row == 0)
        {
            IsOpen = false;
        }
        else if (HasMore(geometry) && row == geometry.PageSize + 1)
        {
            _page = first + geometry.PageSize >= choices.Length ? 0 : page + 1;
        }
        else
        {
            var innerWidth = panel.W - 24;
            var column = Math.Min(geometry.Columns - 1, (x - (panel.X + 12)) * geometry.Columns / innerWidth);
            var index = (row - 1) * geometry.Columns + column;
            if (index < Count(geometry, first) && ChoiceBounds(panel, index, geometry).Contains(x, y))
            {
                Select(first + index);
                IsOpen = false;
            }
        }
    }

    protected abstract void Select(int index);

    internal void Draw(Span<byte> pixels, int width, int height, int stride, int scale, Rect panel,
        (int X, int Y)? pointer, SettingsPalette palette)
    {
        var geometry = _geometry;
        DrawRow(pixels, width, height, stride, scale, RowBounds(panel, 0, geometry.RowHeight),
            nextLogin ? $"‹  {title} at next login" : $"‹  {title}", pointer, palette);
        var first = Math.Min(_page * geometry.PageSize, choices.Length - 1);
        var count = Count(geometry, first);
        for (var index = 0; index < count; index++)
        {
            DrawRow(pixels, width, height, stride, scale, ChoiceBounds(panel, index, geometry), choices[first + index], pointer,
                palette, first + index == SelectedIndex);
        }
        if (HasMore(geometry))
        {
            DrawRow(pixels, width, height, stride, scale, RowBounds(panel, geometry.PageSize + 1, geometry.RowHeight),
                first + count < choices.Length ? "More choices ›" : "‹  First choices", pointer, palette);
        }
    }

    private static Rect RowBounds(Rect panel, int row, int rowHeight) =>
        new(panel.X + 12, panel.Y + Padding + row * rowHeight, panel.W - 24, rowHeight);

    internal Rect ChoiceBounds(Rect panel, int index) => ChoiceBounds(panel, index, _geometry);

    private static Rect ChoiceBounds(Rect panel, int index, Geometry geometry)
    {
        var row = RowBounds(panel, 1 + index / geometry.Columns, geometry.RowHeight);
        if (geometry.Columns == 1) return row;
        var column = index % geometry.Columns;
        var inset = row.W / geometry.Columns < 45 ? 1 : 3;
        var left = row.W * column / geometry.Columns + (column == 0 ? 0 : inset);
        var right = row.W * (column + 1) / geometry.Columns - (column == geometry.Columns - 1 ? 0 : inset);
        return row with { X = row.X + left, W = right - left };
    }

    private static void DrawRow(Span<byte> pixels, int width, int height, int stride, int scale, Rect row,
        string label, (int X, int Y)? pointer, SettingsPalette palette, bool selected = false)
    {
        var hovered = pointer is { } point && row.Contains(point.X, point.Y);
        SettingsPalette.Fill(pixels, width, height, stride, row with { H = row.H - 2 }, 8,
            selected ? palette.Selected : hovered ? palette.Hover : palette.Control, scale);
        var (em, inset) = row.W < 48 ? (10, 2) : row.W < 75 ? (12, 5) : (14, 12);
        var text = ShellText.Fit(selected && row.W >= 62 ? $"✓  {label}" : label, em, Math.Max(0, row.W - 2 * inset));
        ShellText.DrawText(pixels, width, height, stride, text, (row.X + inset) * scale,
            (row.Y + (row.H - ShellText.LineHeight(em)) / 2) * scale, palette.Text, em, scale);
    }
}
