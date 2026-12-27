namespace Atomic.Piano;

internal static class SongDetails
{
    public static Gtk.Popover Create(MidiSong song)
    {
        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        content.MarginTop = content.MarginBottom = content.MarginStart = content.MarginEnd = 12;
        Add("Title", song.Exercise.Name);
        Add("Composer", song.Metadata.Composer);
        Add("Notes", song.Metadata.Notes);
        Add("Copyright", song.Metadata.Copyright);
        Add("File", song.FileName);
        if (song.Skipped > 0)
            Add("Outside the keyboard", $"{song.Skipped} notes outside A0–C8 were skipped.");
        if (song.Exercise.Steps.Any(step => step.Count > Exercise.MaxNotesPerStep))
            Add("Wide chords", "Some chords have more than four notes. Use on-screen multi-touch; microphone detection supports up to four.");
        if (song.Metadata.Source is { } source)
        {
            var link = Gtk.LinkButton.NewWithLabel(source.AbsoluteUri, "Open source page");
            link.Halign = Gtk.Align.Start;
            link.TooltipText = source.AbsoluteUri;
            content.Append(link);
        }
        var scroll = Gtk.ScrolledWindow.New();
        scroll.HscrollbarPolicy = Gtk.PolicyType.Never;
        scroll.PropagateNaturalHeight = true;
        scroll.MinContentWidth = 270;
        scroll.MaxContentHeight = 300;
        scroll.Child = content;
        var popover = Gtk.Popover.New();
        popover.Child = scroll;
        return popover;

        void Add(string heading, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;
            var row = Gtk.Box.New(Gtk.Orientation.Vertical, 2);
            var caption = Gtk.Label.New(heading);
            caption.Xalign = 0;
            caption.AddCssClass("heading");
            row.Append(caption);
            var text = Gtk.Label.New(value);
            text.Xalign = 0;
            text.Wrap = true;
            text.SetWrapMode(Pango.WrapMode.WordChar);
            text.MaxWidthChars = 36;
            text.Selectable = true;
            row.Append(text);
            content.Append(row);
        }
    }
}
