namespace Atomic.Piano;

internal sealed class SongLibraryView
{
    private readonly Gtk.SearchEntry search = Gtk.SearchEntry.New();
    private readonly Gtk.ListBox list = Gtk.ListBox.New();
    private readonly Gtk.Stack stack = Gtk.Stack.New();
    private readonly Adw.StatusPage status = Adw.StatusPage.New();
    private readonly Gtk.Label message = Gtk.Label.New("");
    private readonly CancellationTokenSource lifetime = new();
    private readonly PianoPlayback playback;
    private readonly Func<string?> playbackError;
    private readonly List<(LibrarySong Song, Adw.ActionRow Row)> rows = [];
    private Gtk.Button? playingButton;
    private LibrarySong? playingEntry;
    private PreviewPlayback? preview;
    private LibrarySong? cachedEntry;
    private MidiSong? cachedSong;
    private uint timer;
    private int request;
    private int skipped;
    private bool opening;
    private bool closed;

    public event Action? Back;
    public event Action<MidiSong>? SongOpened;
    public Gtk.Widget Widget { get; }

    public SongLibraryView(PianoPlayback playback, Func<string?> playbackError)
    {
        this.playback = playback;
        this.playbackError = playbackError;
        var page = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        Widget = page;

        var controls = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        var back = Gtk.Button.NewWithLabel("Back to piano");
        back.AddCssClass("piano-touch");
        back.OnClicked += (_, _) => Back?.Invoke();
        controls.Append(back);
        search.Hexpand = true;
        search.PlaceholderText = "Search songs and composers";
        search.OnSearchChanged += (_, _) => Filter();
        search.Sensitive = false;
        controls.Append(search);
        page.Append(Centre(controls));

        var keys = Gtk.EventControllerKey.New();
        keys.PropagationPhase = Gtk.PropagationPhase.Capture;
        keys.OnKeyPressed += (_, args) =>
        {
            if (args.Keyval != Gdk.Constants.KEY_Escape)
                return false;
            if (search.GetText().Length > 0)
                search.SetText("");
            else
                Back?.Invoke();
            return true;
        };
        page.AddController(keys);

        list.SelectionMode = Gtk.SelectionMode.None;
        list.AddCssClass("boxed-list");
        list.Valign = Gtk.Align.Start;
        var scroll = Gtk.ScrolledWindow.New();
        scroll.HscrollbarPolicy = Gtk.PolicyType.Never;
        scroll.Child = Centre(list);
        stack.Vexpand = true;
        stack.AddNamed(scroll, "list");
        stack.AddNamed(status, "status");
        ShowStatus("Loading songs…", "Reading your Piano folder");
        page.Append(stack);
        message.Wrap = true;
        message.MarginBottom = 2;
        message.AddCssClass("dim-label");
        message.Visible = false;
        page.Append(message);
    }

    private static Adw.Clamp Centre(Gtk.Widget child)
    {
        var clamp = Adw.Clamp.New();
        clamp.MaximumSize = 720;
        clamp.TighteningThreshold = 510;
        clamp.Child = child;
        return clamp;
    }

    public async Task LoadAsync()
    {
        try
        {
            var token = lifetime.Token;
            var found = await Task.Run(() => SongLibrary.ScanAsync(SongLibrary.Folder, token), token);
            if (!closed)
            {
                skipped = found.Skipped;
                foreach (var song in found.Songs)
                    AddRow(song);
                search.Sensitive = rows.Count > 0;
                ResetMessage();
                Filter();
            }
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!closed)
                ShowStatus("Could not read the Piano folder", "Check that ~/Documents/Piano is available and try again.");
        }
    }

    public void Close()
    {
        if (closed)
            return;
        closed = true;
        StopPreview();
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private void AddRow(LibrarySong song)
    {
        var row = Adw.ActionRow.New();
        row.AddCssClass("piano-library-song");
        row.UseMarkup = false;
        row.Title = song.Title;
        row.Subtitle = song.Credit;
        row.TitleLines = row.SubtitleLines = 1;
        row.Activatable = true;
        row.Selectable = false;
        var listen = Gtk.Button.NewFromIconName("media-playback-start-symbolic");
        listen.Valign = Gtk.Align.Center;
        listen.AddCssClass("flat");
        listen.AddCssClass("piano-touch");
        listen.AddCssClass("piano-icon");
        listen.TooltipText = "Preview song";
        listen.OnClicked += async (_, _) => await TogglePreviewAsync(song, listen);
        row.AddSuffix(listen);
        row.OnActivated += async (_, _) => await OpenAsync(song);
        list.Append(row);
        rows.Add((song, row));
    }

    private void Filter()
    {
        var query = search.GetText().Trim();
        if (playingEntry is { } playing && !playing.Matches(query))
        {
            ++request;
            StopPreview();
        }
        var any = false;
        foreach (var (song, row) in rows)
        {
            row.Visible = song.Matches(query);
            any |= row.Visible;
        }
        if (any)
            stack.VisibleChildName = "list";
        else if (rows.Count == 0)
            ShowStatus("No songs found", "Add songs to ~/Documents/Piano, then open the song list again.");
        else
            ShowStatus("No matching songs", "Try a different title or composer.");
    }

    private void ShowStatus(string title, string description)
    {
        status.IconName = "folder-music-symbolic";
        status.Title = title;
        status.Description = description;
        stack.VisibleChildName = "status";
    }

    private async Task<MidiSong?> ReadAsync(LibrarySong entry, int version)
    {
        if (cachedEntry == entry && cachedSong is { } cached)
            return cached;
        try
        {
            var token = lifetime.Token;
            var song = await Task.Run(async () => MidiSong.Open(await MidiReader.OpenAsync(entry.Path, token).ConfigureAwait(false)), token);
            if (closed || version != request)
                return null;
            cachedEntry = entry;
            return cachedSong = song;
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (!closed && version == request)
                SetMessage("Could not read this song. It may have been moved or changed.");
        }
        return null;
    }

    private async Task OpenAsync(LibrarySong entry)
    {
        if (opening || closed)
            return;
        opening = true;
        StopPreview();
        ResetMessage();
        var song = await ReadAsync(entry, ++request);
        opening = false;
        if (!closed && song is not null)
            SongOpened?.Invoke(song);
    }

    private async Task TogglePreviewAsync(LibrarySong entry, Gtk.Button button)
    {
        if (opening || closed)
            return;
        var wasPlaying = playingButton == button;
        StopPreview();
        var version = ++request;
        ResetMessage();
        if (wasPlaying)
            return;
        if (playbackError() is { } error)
        {
            SetMessage(error);
            return;
        }
        playingEntry = entry;
        playingButton = button;
        button.IconName = "media-playback-stop-symbolic";
        button.TooltipText = "Stop preview";
        var song = await ReadAsync(entry, version);
        if (closed || version != request)
            return;
        if (song is null)
        {
            StopPreview();
            return;
        }
        var playing = playback.PlayPreview(song.Exercise);
        preview = playing;
        var announcedOutput = false;
        timer = GLib.Functions.TimeoutAdd(0, 60, () =>
        {
            if (playbackError() is { } problem)
                SetMessage(problem);
            else if (playing.Frame.Playing)
            {
                if (!announcedOutput && playing.OutputDevice is { } output)
                {
                    button.TooltipText = $"Stop preview through {output}";
                    announcedOutput = true;
                }
                return true;
            }
            else if (playing.Error is { } outputError)
                SetMessage(outputError);
            timer = 0;
            StopPreview();
            return false;
        });
    }

    private void StopPreview()
    {
        if (timer != 0)
        {
            GLib.Source.Remove(timer);
            timer = 0;
        }
        if (preview is { } playing)
        {
            playback.StopPreview(playing);
            preview = null;
        }
        playingEntry = null;
        if (playingButton is { } button)
        {
            button.IconName = "media-playback-start-symbolic";
            button.TooltipText = "Preview song";
            playingButton = null;
        }
    }

    private void ResetMessage() => SetMessage(skipped switch
    {
        0 => "",
        1 => "One file could not be opened as a song.",
        _ => $"{skipped} files could not be opened as songs.",
    });

    private void SetMessage(string text)
    {
        message.Label_ = text;
        message.Visible = text.Length > 0;
    }
}
