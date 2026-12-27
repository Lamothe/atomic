namespace Atomic.Piano;

internal static class MidiImportDialog
{
    public static async Task<Exercise?> ChooseAsync(Gtk.Window parent, string name, MidiDocument midi, IReadOnlyList<MidiPart> parts, CancellationToken token)
    {
        var dialog = Adw.AlertDialog.New("Import MIDI", name);
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("practise", "Practise");
        dialog.DefaultResponse = "practise";
        dialog.CloseResponse = "cancel";
        dialog.SetResponseAppearance("practise", Adw.ResponseAppearance.Suggested);

        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        var tracks = Gtk.DropDown.NewFromStrings([.. parts.Select(part => part.Label)]);
        tracks.EnableSearch = parts.Count > 6;
        tracks.Hexpand = true;
        content.Append(Row("Part", tracks));

        var first = Gtk.SpinButton.NewWithRange(1, 1, 1);
        var last = Gtk.SpinButton.NewWithRange(1, 1, 1);
        first.Numeric = last.Numeric = true;
        var section = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        section.Append(Text("Steps"));
        section.Append(first);
        section.Append(Text("to"));
        section.Append(last);
        content.Append(section);

        var preview = Text("");
        preview.MaxWidthChars = 48;
        preview.Wrap = true;
        content.Append(preview);
        var warning = Text("");
        warning.MaxWidthChars = 48;
        warning.Wrap = true;
        warning.AddCssClass("dim-label");
        content.Append(warning);
        dialog.ExtraChild = content;

        var selection = MidiPractice.Build(parts[0], midi.Clock);
        int[] wide = [];
        var changing = false;
        ResetRange();
        tracks.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "selected" && tracks.Selected < parts.Count)
            {
                selection = MidiPractice.Build(parts[(int)tracks.Selected], midi.Clock);
                ResetRange();
            }
        };
        first.OnValueChanged += (_, _) => Refresh();
        last.OnValueChanged += (_, _) => Refresh();

        var done = new TaskCompletionSource<Exercise?>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.OnResponse += (_, args) =>
        {
            var start = first.GetValueAsInt();
            var end = last.GetValueAsInt();
            done.TrySetResult(args.Response == "practise" && end >= start ? selection.ExerciseFor(name, start, end) : null);
        };
        dialog.Present(parent);
        return await done.Task.WaitAsync(token);

        void ResetRange()
        {
            changing = true;
            var count = selection.Steps.Count;
            first.SetRange(1, count);
            last.SetRange(1, count);
            first.SetValue(1);
            last.SetValue(count);
            wide = new int[count + 1];
            for (var i = 0; i < count; i++)
                wide[i + 1] = wide[i] + (selection.Steps[i].Keys.Length > Exercise.MaxNotesPerStep ? 1 : 0);
            changing = false;
            Refresh();
        }

        void Refresh()
        {
            if (changing)
                return;
            var start = first.GetValueAsInt();
            var end = last.GetValueAsInt();
            dialog.SetResponseEnabled("practise", end >= start);
            if (end < start)
            {
                preview.Label_ = "The last step must be at or after the first step.";
                warning.Visible = false;
                return;
            }
            var count = end - start + 1;
            var examples = selection.Steps.Skip(start - 1).Take(Math.Min(count, 5)).Select(step =>
                Exercise.FormatStep(step.Keys.Take(6).ToArray()) + (step.Keys.Length > 6 ? " + …" : ""));
            preview.Label_ = $"{count} of {selection.Steps.Count} steps · {string.Join("  /  ", examples)}{(count > 5 ? "  …" : "")}";
            var hints = new List<string>();
            if (selection.Skipped > 0)
                hints.Add($"{selection.Skipped} notes outside A0–C8 were left out of this part.");
            if (wide[end] > wide[start - 1])
                hints.Add("Some chords have more than four notes. Use on-screen multi-touch or select a smaller part; microphone detection supports up to four notes.");
            warning.Label_ = string.Join(" ", hints);
            warning.Visible = hints.Count != 0;
        }
    }

    private static Gtk.Box Row(string name, Gtk.Widget control)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        row.Append(Text(name));
        row.Append(control);
        return row;
    }

    private static Gtk.Label Text(string text)
    {
        var label = Gtk.Label.New(text);
        label.Xalign = 0;
        return label;
    }
}
