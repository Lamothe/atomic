namespace Atomic.Files;

internal sealed class FindFiltersPopover
{
    private readonly Dictionary<SearchFileType, Gtk.ToggleButton> types = [];
    private readonly Dictionary<DatePreset, Gtk.ToggleButton> dates = [];
    private readonly Gtk.Label moreTypes = Widgets.EllipsizedLabel();
    private readonly Gtk.Label customDates = Widgets.EllipsizedLabel();
    private readonly Gtk.Button clearType;
    private readonly Gtk.Button clearDate;
    private readonly Gtk.Box matching = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
    private readonly Gtk.ToggleButton contents = Gtk.ToggleButton.NewWithLabel("Content & Filename");
    private readonly Gtk.ToggleButton filenames = Gtk.ToggleButton.NewWithLabel("Only Filename");
    private readonly Action<SearchFilters> changed;
    private SearchFilters current;
    private bool syncing;

    public FindFiltersPopover(Gtk.Widget parent, Action<SearchFilters> changed)
    {
        this.changed = changed;
        Button = Gtk.MenuButton.New();
        Button.Label = "Filters";
        Button.TooltipText = "Find Filters";
        var popover = Gtk.Popover.New();
        Button.Popover = popover;

        var panel = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        panel.WidthRequest = 340;
        Widgets.Margins(panel, 14, 12);
        popover.Child = panel;
        panel.Append(Heading("File Types"));
        var primaryTypes = Options();
        AddType(primaryTypes, SearchFileType.Audio, "Audio");
        AddType(primaryTypes, SearchFileType.Documents, "Documents");
        AddType(primaryTypes, SearchFileType.Folders, "Folders");
        AddType(primaryTypes, SearchFileType.Images, "Images");
        AddType(primaryTypes, SearchFileType.Pdf, "PDF");
        AddType(primaryTypes, SearchFileType.Spreadsheets, "Spreadsheets");
        AddType(primaryTypes, SearchFileType.Text, "Text");
        AddType(primaryTypes, SearchFileType.Videos, "Videos");
        panel.Append(primaryTypes);

        clearType = Widgets.IconButton("edit-clear-symbolic", "Clear File Type Filter", () =>
            Change(current with { Type = SearchFileType.Any, MimeType = null }));
        panel.Append(DialogChoice(moreTypes, clearType, () =>
        {
            popover.Popdown();
            FindFileTypeDialog.Show(parent, (type, mime) => Change(current with { Type = type, MimeType = mime }));
        }));

        panel.Append(Heading("Date Modified"));
        var presets = Options();
        AddDate(presets, DatePreset.Today, "Today");
        AddDate(presets, DatePreset.Yesterday, "Yesterday");
        AddDate(presets, DatePreset.Week, "Past Week");
        AddDate(presets, DatePreset.Month, "Past Month");
        AddDate(presets, DatePreset.Year, "Past Year");
        panel.Append(presets);

        clearDate = Widgets.IconButton("edit-clear-symbolic", "Clear Date Filter", () =>
            Change(current with { From = null, Through = null }));
        panel.Append(DialogChoice(customDates, clearDate, () =>
        {
            popover.Popdown();
            FindDateDialog.Show(parent, current.From, current.Through, (from, through) =>
                Change(current with { From = from, Through = through }));
        }));

        matching.Append(Heading("Text Matching"));
        var modes = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
        modes.Homogeneous = true;
        modes.Append(contents);
        modes.Append(filenames);
        contents.OnToggled += (_, _) => SetMatchingMode(false);
        filenames.OnToggled += (_, _) => SetMatchingMode(true);
        matching.Append(modes);
        panel.Append(matching);

        var clear = Gtk.Button.NewWithLabel("Clear Filters");
        clear.Halign = Gtk.Align.Start;
        clear.OnClicked += (_, _) => Change(new SearchFilters(FilenamesOnly: current.FilenamesOnly));
        panel.Append(clear);
        SetFilters(default);
    }

    public Gtk.MenuButton Button { get; }
    public bool IsOpen => Button.Popover?.GetMapped() == true;
    public bool ContentMatching { set => matching.Visible = value; }

    public void SetFilters(SearchFilters filters)
    {
        current = filters;
        syncing = true;
        foreach (var (type, chip) in types)
            chip.Active = type == filters.Type;
        foreach (var (preset, chip) in dates)
        {
            var range = Range(preset);
            chip.Active = filters.From == range.From && filters.Through == range.Through;
        }
        contents.Active = !filters.FilenamesOnly;
        filenames.Active = filters.FilenamesOnly;
        var typeLabel = filters.Type switch
        {
            SearchFileType.Archives => "Archives",
            SearchFileType.Presentations => "Presentations",
            SearchFileType.Custom when filters.MimeType is { } mime => Gio.Functions.ContentTypeGetDescription(mime),
            _ => null
        };
        moreTypes.SetText(typeLabel is not null ? $"{typeLabel}…" : "More File Types…");
        clearType.Visible = typeLabel is not null;
        clearDate.Visible = (filters.From.HasValue || filters.Through.HasValue) && !dates.Values.Any(chip => chip.Active);
        customDates.SetText(clearDate.Visible ? DateLabel(filters) : "Custom Date Range…");
        if (filters.HasRestrictions)
            Button.AddCssClass("suggested-action");
        else
            Button.RemoveCssClass("suggested-action");
        syncing = false;
    }

    private static Gtk.Label Heading(string text)
    {
        var label = Gtk.Label.New(text);
        label.Xalign = 0;
        label.AddCssClass("heading");
        return label;
    }

    private static Gtk.FlowBox Options()
    {
        var choices = Gtk.FlowBox.New();
        choices.SelectionMode = Gtk.SelectionMode.None;
        choices.MaxChildrenPerLine = 3;
        choices.ColumnSpacing = 4;
        choices.RowSpacing = 4;
        return choices;
    }

    private static Gtk.Box DialogChoice(Gtk.Label label, Gtk.Button clear, Action open)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        var button = Gtk.Button.New();
        label.MaxWidthChars = 32;
        button.Child = label;
        button.OnClicked += (_, _) => open();
        clear.AddCssClass("flat");
        row.Append(button);
        row.Append(clear);
        return row;
    }

    private static string DateLabel(SearchFilters filters) => (filters.From, filters.Through) switch
    {
        ({ } from, { } through) when from == through => $"{from:d}…",
        ({ } from, { } through) => $"{from:d} – {through:d}…",
        ({ } from, null) => $"From {from:d}…",
        (null, { } through) => $"Through {through:d}…",
        _ => "Custom Date Range…"
    };

    private void AddType(Gtk.FlowBox choices, SearchFileType type, string label)
    {
        var chip = Gtk.ToggleButton.NewWithLabel(label);
        types.Add(type, chip);
        chip.OnToggled += (_, _) =>
        {
            if (!syncing)
                Change(current with { Type = chip.Active ? type : SearchFileType.Any, MimeType = null });
        };
        choices.Append(chip);
    }

    private void AddDate(Gtk.FlowBox choices, DatePreset preset, string label)
    {
        var chip = Gtk.ToggleButton.NewWithLabel(label);
        dates.Add(preset, chip);
        chip.OnToggled += (_, _) =>
        {
            if (syncing)
                return;
            var range = Range(preset);
            Change(current with { From = chip.Active ? range.From : null, Through = chip.Active ? range.Through : null });
        };
        choices.Append(chip);
    }

    private void SetMatchingMode(bool namesOnly)
    {
        if (!syncing)
            Change(current with { FilenamesOnly = namesOnly });
    }

    private void Change(SearchFilters filters)
    {
        var previous = current;
        SetFilters(filters);
        if (filters != previous)
            changed(filters);
    }

    private static (DateOnly From, DateOnly Through) Range(DatePreset preset)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        return preset switch
        {
            DatePreset.Yesterday => (today.AddDays(-1), today.AddDays(-1)),
            DatePreset.Week => (today.AddDays(-6), today),
            DatePreset.Month => (today.AddMonths(-1), today),
            DatePreset.Year => (today.AddYears(-1), today),
            _ => (today, today)
        };
    }

    private enum DatePreset { Today, Yesterday, Week, Month, Year }
}
