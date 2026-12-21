using System.Globalization;

namespace Atomic.Files;

internal sealed class FindFiltersPopover
{
    private readonly Dictionary<SearchFileType, Gtk.ToggleButton> types = [];
    private readonly Dictionary<DatePreset, Gtk.ToggleButton> dates = [];
    private readonly Gtk.Entry mime = Gtk.Entry.New();
    private readonly Gtk.Entry from = Gtk.Entry.New();
    private readonly Gtk.Entry through = Gtk.Entry.New();
    private readonly Gtk.Label error = Gtk.Label.New(null);
    private readonly Gtk.ToggleButton contents = Gtk.ToggleButton.NewWithLabel("Content & Filename");
    private readonly Gtk.ToggleButton filenames = Gtk.ToggleButton.NewWithLabel("Only Filename");
    private readonly Action<SearchFilters> changed;
    private SearchFilters current;
    private bool syncing;

    public FindFiltersPopover(Action<SearchFilters> changed)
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

        var extraTypes = Gtk.Expander.New("More File Types");
        var typeBox = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        var supplementalTypes = Options();
        AddType(supplementalTypes, SearchFileType.Archives, "Archives");
        AddType(supplementalTypes, SearchFileType.Presentations, "Presentations");
        typeBox.Append(supplementalTypes);
        mime.PlaceholderText = "MIME type, e.g. image/*";
        mime.OnActivate += (_, _) => ApplyMime();
        typeBox.Append(WithApply(mime, ApplyMime));
        extraTypes.Child = typeBox;
        panel.Append(extraTypes);

        panel.Append(Heading("Date Modified"));
        var presets = Options();
        AddDate(presets, DatePreset.Today, "Today");
        AddDate(presets, DatePreset.Yesterday, "Yesterday");
        AddDate(presets, DatePreset.Week, "Past Week");
        AddDate(presets, DatePreset.Month, "Past Month");
        AddDate(presets, DatePreset.Year, "Past Year");
        panel.Append(presets);

        var customDates = Gtk.Expander.New("Custom Date Range");
        var dateBox = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        from.PlaceholderText = "From (YYYY-MM-DD)";
        through.PlaceholderText = "Through (YYYY-MM-DD)";
        from.OnActivate += (_, _) => ApplyDates();
        through.OnActivate += (_, _) => ApplyDates();
        dateBox.Append(from);
        dateBox.Append(WithApply(through, ApplyDates));
        customDates.Child = dateBox;
        panel.Append(customDates);

        panel.Append(Heading("Text Matching"));
        var modes = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
        modes.Homogeneous = true;
        modes.Append(contents);
        modes.Append(filenames);
        contents.OnToggled += (_, _) => SetMatchingMode(false);
        filenames.OnToggled += (_, _) => SetMatchingMode(true);
        panel.Append(modes);

        error.Visible = false;
        error.Wrap = true;
        error.Xalign = 0;
        error.AddCssClass("error");
        panel.Append(error);
        var clear = Gtk.Button.NewWithLabel("Clear Filters");
        clear.Halign = Gtk.Align.Start;
        clear.OnClicked += (_, _) => Change(new SearchFilters(FilenamesOnly: current.FilenamesOnly));
        panel.Append(clear);
        SetFilters(default);
    }

    public Gtk.MenuButton Button { get; }
    public bool IsOpen => Button.Popover?.GetMapped() == true;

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
        mime.SetText(filters.MimeType ?? "");
        from.SetText(filters.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "");
        through.SetText(filters.Through?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "");
        error.Visible = false;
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

    private static Gtk.Box WithApply(Gtk.Entry entry, Action apply)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        var applyButton = Gtk.Button.NewWithLabel("Apply");
        applyButton.OnClicked += (_, _) => apply();
        entry.Hexpand = true;
        row.Append(entry);
        row.Append(applyButton);
        return row;
    }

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

    private void ApplyMime()
    {
        var value = mime.GetText().Trim();
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1 || value.LastIndexOf('/') != slash || value.Any(char.IsWhiteSpace))
        {
            ShowError("Enter a MIME type such as application/zip or image/*.");
            return;
        }
        Change(current with { Type = SearchFileType.Custom, MimeType = value });
    }

    private void ApplyDates()
    {
        if (!TryDate(from.GetText().Trim(), out var first) || !TryDate(through.GetText().Trim(), out var last) ||
            first.HasValue && last.HasValue && first > last)
        {
            ShowError("Use YYYY-MM-DD and put the earlier date first.");
            return;
        }
        Change(current with { From = first, Through = last });
    }

    private void ShowError(string message)
    {
        error.SetText(message);
        error.Visible = true;
    }

    private void Change(SearchFilters filters)
    {
        var previous = current;
        SetFilters(filters);
        if (filters != previous)
            changed(filters);
    }

    private static bool TryDate(string input, out DateOnly? value)
    {
        value = null;
        if (input.Length == 0)
            return true;
        if (!DateOnly.TryParseExact(input, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return false;
        value = date;
        return true;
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
