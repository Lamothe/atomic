using System.Globalization;

namespace Atomic.Files;

internal static class FindDateDialog
{
    private static readonly int[] DayOffsets = [0, 1, 3, 7, 14];

    public static void Show(Gtk.Widget parent, DateOnly? from, DateOnly? through, Action<DateOnly, DateOnly> apply)
    {
        var dialog = Adw.Dialog.New();
        dialog.Title = "Filter by Date";
        dialog.ContentWidth = 450;
        dialog.ContentHeight = 362;

        var toolbar = Adw.ToolbarView.New();
        toolbar.AddTopBar(Adw.HeaderBar.New());
        dialog.Child = toolbar;
        var body = Gtk.Box.New(Gtk.Orientation.Vertical, 20);
        Widgets.Margins(body, 14, 16);
        toolbar.Content = Widgets.Scroll(body);

        var range = Adw.ComboRow.New();
        range.Title = "Date Range";
        range.Model = Gtk.StringList.New(["Single Day", "± 1 day", "± 3 days", "± 7 days", "± 14 days", "Specify Range"]);
        range.Selected = from is not null && through is not null && from != through ? (uint)DayOffsets.Length : 0;
        var rangeGroup = Adw.PreferencesGroup.New();
        rangeGroup.Add(range);
        body.Append(rangeGroup);

        var today = DateOnly.FromDateTime(DateTime.Today);
        var date = DateField("Date", from ?? through ?? today);
        var first = DateField("From", from ?? today);
        var last = DateField("Through", through ?? today);
        var dateGroup = Adw.PreferencesGroup.New();
        dateGroup.Add(date);
        dateGroup.Add(first);
        dateGroup.Add(last);
        body.Append(dateGroup);

        var error = Gtk.Label.New("Enter valid dates with the earlier date first.");
        error.Wrap = true;
        error.AddCssClass("error");
        body.Append(error);
        var confirm = Gtk.Button.NewWithMnemonic("_Filter");
        confirm.Halign = Gtk.Align.Center;
        confirm.WidthRequest = 100;
        confirm.AddCssClass("suggested-action");
        confirm.AddCssClass("pill");
        body.Append(confirm);
        dialog.DefaultWidget = confirm;

        range.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "selected")
                Update();
        };
        date.OnChanged += (_, _) => Update();
        first.OnChanged += (_, _) => Update();
        last.OnChanged += (_, _) => Update();
        first.OnEntryActivated += (_, _) => last.GrabFocus();
        confirm.OnClicked += (_, _) =>
        {
            if (SelectedRange() is not { } selection)
                return;
            dialog.Close();
            apply(selection.From, selection.Through);
        };
        date.ActivatesDefault = true;
        last.ActivatesDefault = true;
        Update();
        dialog.Present(parent);
        var focus = IsRange() ? first : date;
        focus.GrabFocus();
        focus.SelectRegion(0, -1);

        bool IsRange() => range.Selected >= DayOffsets.Length;

        void Update()
        {
            var explicitRange = IsRange();
            date.Visible = !explicitRange;
            first.Visible = last.Visible = explicitRange;
            confirm.Sensitive = SelectedRange() is not null;
            error.Visible = !confirm.Sensitive;
        }

        (DateOnly From, DateOnly Through)? SelectedRange()
        {
            if (IsRange())
                return Parse(first) is { } start && Parse(last) is { } end && start <= end ? (start, end) : null;
            if (Parse(date) is not { } day)
                return null;
            var offset = DayOffsets[range.Selected];
            return (Offset(day, -offset), Offset(day, offset));
        }
    }

    private static Adw.EntryRow DateField(string title, DateOnly initial)
    {
        var entry = Adw.EntryRow.New();
        entry.Title = title;
        entry.SetText(initial.ToString("d", CultureInfo.CurrentCulture));
        var button = Gtk.MenuButton.New();
        button.IconName = "x-office-calendar-symbolic";
        button.TooltipText = $"Pick {title} from Calendar";
        button.Valign = Gtk.Align.Center;
        button.AddCssClass("flat");
        var popover = Gtk.Popover.New();
        var calendar = Gtk.Calendar.New();
        popover.Child = calendar;
        button.Popover = popover;
        entry.AddSuffix(button);

        var settingDate = false;
        popover.OnShow += (_, _) =>
        {
            var value = Parse(entry) ?? initial;
            using var selected = GLib.DateTime.NewLocal(value.Year, value.Month, value.Day, 12, 0, 0);
            if (selected is null)
                return;
            settingDate = true;
            calendar.SelectDay(selected);
            settingDate = false;
        };
        calendar.OnDaySelected += (_, _) =>
        {
            if (settingDate)
                return;
            using var selected = calendar.GetDate();
            var value = new DateOnly(selected.GetYear(), selected.GetMonth(), selected.GetDayOfMonth());
            entry.SetText(value.ToString("d", CultureInfo.CurrentCulture));
            popover.Popdown();
        };
        return entry;
    }

    private static DateOnly? Parse(Adw.EntryRow entry)
    {
        var text = entry.GetText().Trim();
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            DateOnly.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.None, out date) ? date : null;
    }

    private static DateOnly Offset(DateOnly day, int offset) =>
        DateOnly.FromDayNumber(Math.Clamp(day.DayNumber + offset, DateOnly.MinValue.DayNumber, DateOnly.MaxValue.DayNumber));
}
