using Atomic.Shared.WindowChrome;

namespace Atomic.Piano;

internal sealed class PianoWindow
{
    public const string ApplicationId = "atomic.piano";
    private readonly Adw.Application app;
    private readonly Gtk.Stack pages = Gtk.Stack.New();
    private readonly Gtk.Button open = Gtk.Button.NewWithLabel("Open");
    private readonly Gtk.Label songTitle = Label("No song open", "heading");
    private readonly Gtk.Label composer = Label("", "dim-label");
    private readonly Gtk.Label feedback = Label("", "dim-label");
    private readonly Gtk.Label stepLabel = Label("", "numeric");
    private (int Current, int Total) displayedCounter;
    private readonly PianoKeyboard keyboard = new();
    private readonly Gtk.Button play = Gtk.Button.NewWithLabel("Play");
    private readonly Gtk.MenuButton speedMenu = Gtk.MenuButton.New();
    private readonly Gtk.Button listen = Gtk.Button.NewWithLabel("Start listening");
    private readonly Gtk.DrawingArea inputMeter = Gtk.DrawingArea.New();
    private readonly CancellationTokenSource lifetime = new();
    private readonly InputSeekGate seekInput = new();
    private readonly PianoPlayback playback;
    private Practice practice = new(new Exercise("", []));
    private bool HasSong => practice.Exercise.Steps.Count > 0;
    private Attempt? lastAttempt;
    private IReadOnlyList<PianoNote> active = [];
    private CancellationTokenSource? capture;
    private string? inputStatus;
    private string? connectedPiano;
    private string? playbackError;
    private uint screenAttemptTimer;
    private PreviewPlayback? preview;
    private string? previewDevice;
    private uint previewTick;
    private PlaybackSpeed playbackSpeed;
    private SongLibraryView? library;
    private int previewFrom;
    private int? seekStep;
    private uint auditionTimer;
    private IReadOnlyList<PianoNote> auditionNotes = [];
    private bool usingScreenKeys;
    private bool receivedAudio;
    private bool closed;
    private int fileOpenRequest;
    private double inputLevel;

    public PianoWindow(Adw.Application app)
    {
        this.app = app;
        playback = new(new Progress<string>(error =>
        {
            if (!closed)
            {
                playbackError = error;
                if (preview is not null)
                {
                    StopPreview();
                    inputStatus = error;
                }
                UpdatePractice();
            }
        }), lifetime.Token);
        keyboard.ScreenKeys.KeyChanged += ScreenKeyChanged;
        keyboard.SeekStarted += BeginRollSeek;
        keyboard.SeekPositionChanged += ShowSeekPosition;
        keyboard.SeekFinished += FinishRollSeek;
        keyboard.Audition += AuditionRoll;
        Window = Adw.ApplicationWindow.New(app);
        Window.Title = "ATOMIC Piano";
        Window.SetDefaultSize(1040, 630);
        Window.SetSizeRequest(450, 370);
        var header = Adw.HeaderBar.New();
        header.TitleWidget = Adw.WindowTitle.New("ATOMIC Piano", "");
        if (GtkWindowChrome.DecorationLayout is { } layout)
            header.DecorationLayout = layout;
        var toolbar = Adw.ToolbarView.New();
        toolbar.AddTopBar(header);
        Window.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "fullscreened")
                toolbar.RevealTopBars = !Window.IsFullscreen();
        };
        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        content.MarginTop = content.MarginBottom = content.MarginStart = content.MarginEnd = 10;
        content.Append(BuildControls());
        content.Append(keyboard.Widget);

        var footer = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        feedback.SetEllipsize(Pango.EllipsizeMode.End);
        // A sharp sign can use a fallback font with taller metrics. Draw the
        // feedback in a reserved line without letting it resize the keyboard.
        var feedbackLine = Gtk.Overlay.New();
        feedbackLine.Hexpand = true;
        feedbackLine.AddCssClass("piano-feedback-line");
        feedbackLine.AddOverlay(feedback);
        feedbackLine.SetMeasureOverlay(feedback, false);
        feedbackLine.SetClipOverlay(feedback, true);
        footer.Append(feedbackLine);
        stepLabel.TooltipText = "Current step / Total steps";
        footer.Append(stepLabel);
        content.Append(footer);
        pages.AddNamed(content, "piano");
        pages.VisibleChildName = "piano";
        toolbar.Content = pages;
        Window.Content = toolbar;
        Window.OnCloseRequest += (_, _) =>
        {
            closed = true;
            library?.Close();
            StopAudition();
            StopPreview();
            CancelScreenAttempt();
            lifetime.Cancel();
            lifetime.Dispose();
            return false;
        };
        UpdatePractice(reset: true);
    }

    public Adw.ApplicationWindow Window { get; }

    private Gtk.Box BuildControls()
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        var actions = Adw.WrapBox.New();
        actions.Align = 1;
        actions.ChildSpacing = actions.LineSpacing = 6;
        actions.Halign = Gtk.Align.End;
        var song = Gtk.Box.New(Gtk.Orientation.Vertical, 1);
        song.Hexpand = true;
        song.Valign = Gtk.Align.Center;
        songTitle.AddCssClass("piano-song-title");
        composer.AddCssClass("piano-composer");
        songTitle.SetEllipsize(Pango.EllipsizeMode.End);
        composer.SetEllipsize(Pango.EllipsizeMode.End);
        composer.Visible = false;
        song.Append(songTitle);
        song.Append(composer);
        row.Append(song);
        row.Append(actions);
        var compact = Adw.Breakpoint.New(Adw.BreakpointCondition.Parse("max-width: 680sp"));
        compact.OnApply += (_, _) => row.SetOrientation(Gtk.Orientation.Vertical);
        compact.OnUnapply += (_, _) => row.SetOrientation(Gtk.Orientation.Horizontal);
        Window.AddBreakpoint(compact);

        open.AddCssClass("piano-touch");
        open.TooltipText = "Open a song";
        open.OnClicked += async (_, _) => await OpenLibraryAsync();
        actions.Append(open);

        play.WidthRequest = 88;
        play.AddCssClass("piano-touch");
        play.AddCssClass("piano-play");
        play.TooltipText = "Hear the song from the selected step";
        play.OnClicked += (_, _) =>
        {
            if (preview is null)
                StartPreview();
            else
                StopPreview(keepPosition: true);
        };
        var playbackControls = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        playbackControls.AddCssClass("linked");
        playbackControls.Append(play);
        playbackControls.Append(BuildSpeedMenu());
        actions.Append(playbackControls);

        listen.AddCssClass("piano-touch");
        listen.AddCssClass("piano-listen");
        listen.AddCssClass("suggested-action");
        listen.TooltipText = "Listen to a connected piano or the system audio input";
        listen.OnClicked += async (_, _) =>
        {
            if (capture is { } current)
            {
                listen.Sensitive = false;
                current.Cancel();
            }
            else
            {
                await ListenAsync();
            }
        };
        var listeningControls = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        listeningControls.Append(listen);
        inputMeter.ContentWidth = 5;
        inputMeter.ContentHeight = 23;
        inputMeter.Valign = Gtk.Align.Center;
        inputMeter.TooltipText = "System audio input level";
        inputMeter.SetDrawFunc((_, cr, width, height) =>
        {
            using (cr)
            {
                cr.SetSourceRgb(0.24, 0.25, 0.30);
                cr.Paint();
                cr.SetSourceRgb(0.72, 0.58, 1.0);
                cr.Rectangle(0, (1 - inputLevel) * height, width, inputLevel * height);
                cr.Fill();
            }
        });
        listeningControls.Append(inputMeter);
        actions.Append(listeningControls);

        play.Sensitive = listen.Sensitive = HasSong;
        return row;
    }

    private Gtk.MenuButton BuildSpeedMenu()
    {
        speedMenu.AddCssClass("piano-touch");
        speedMenu.AddCssClass("piano-speed-button");
        speedMenu.Label = "1×";
        speedMenu.AlwaysShowArrow = true;
        speedMenu.TooltipText = "Playback speed: Full";
        var popover = Gtk.Popover.New();
        var choices = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        choices.MarginTop = choices.MarginBottom = choices.MarginStart = choices.MarginEnd = 8;
        Gtk.CheckButton? first = null;
        foreach (var speed in Enum.GetValues<PlaybackSpeed>())
        {
            var label = speed.ToString();
            var choice = Gtk.CheckButton.NewWithLabel(label);
            choice.AddCssClass("piano-speed-choice");
            if (first is null)
            {
                first = choice;
                choice.Active = true;
            }
            else
            {
                choice.SetGroup(first);
            }
            choice.OnToggled += (_, _) =>
            {
                if (!choice.Active)
                    return;
                playbackSpeed = speed;
                if (preview is { } playing)
                    playback.ChangeSpeed(playing, speed);
                speedMenu.Label = speed switch { PlaybackSpeed.Half => "½×", PlaybackSpeed.Quarter => "¼×", _ => "1×" };
                speedMenu.TooltipText = $"Playback speed: {label}";
                popover.Popdown();
            };
            choices.Append(choice);
        }
        popover.Child = choices;
        speedMenu.Popover = popover;
        return speedMenu;
    }

    private void StartPreview()
    {
        if (!HasSong)
            return;
        if (playbackError is { } error)
        {
            inputStatus = error;
            UpdatePractice();
            return;
        }
        keyboard.ReleaseContacts();
        CancelScreenAttempt();
        active = [];
        preview = playback.PlayPreview(practice.Exercise, previewFrom, playbackSpeed);
        inputStatus = null;
        capture?.Cancel(); // Do not count the app's own sound as a practice attempt.
        listen.Sensitive = false;
        play.Label = "Stop";
        play.TooltipText = "Stop playback here";
        UpdatePractice();
        if (PreviewTick())
            previewTick = keyboard.Widget.AddTickCallback((_, _) => PreviewTick());
    }

    private bool PreviewTick()
    {
        if (preview is { } playing && playing.Frame is { Playing: true } frame)
        {
            if (playing.OutputDevice != previewDevice)
            {
                previewDevice = playing.OutputDevice;
                UpdatePractice();
            }
            keyboard.ShowPreview(frame);
            UpdateStepCounter(frame.Step);
            return true;
        }
        previewTick = 0;
        StopPreview();
        return false;
    }

    private void StopPreview(bool keepPosition = false)
    {
        if (preview is not { } playing)
            return;
        preview = null;
        previewDevice = null;
        if (previewTick != 0)
        {
            keyboard.Widget.RemoveTickCallback(previewTick);
            previewTick = 0;
        }
        playback.StopPreview(playing);
        if (!closed)
        {
            play.Label = "Play";
            play.TooltipText = "Hear the song from the selected step";
            listen.Sensitive = capture?.IsCancellationRequested != true;
            keyboard.ShowPreview(null);
            if (keepPosition)
                FinishRollSeek(playing.Frame.Step);
            else
            {
                if (playing.Error is { } error)
                    inputStatus = error;
                UpdatePractice();
            }
        }
    }

    private async Task ListenAsync()
    {
        keyboard.ReleaseContacts();
        CancelScreenAttempt();
        usingScreenKeys = false;
        active = [];
        using var token = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        capture = token;
        receivedAudio = false;
        listen.Label = "Stop listening";
        listen.RemoveCssClass("suggested-action");
        inputStatus = "Checking for a connected piano…";
        UpdatePractice();
        string? error = null;
        app.Hold();
        var frames = new Progress<AudioFrame>(frame =>
        {
            if (!closed && capture == token && !token.IsCancellationRequested && seekInput.Accepts(frame.InputEpoch))
                ApplyFrame(frame);
        });
        try
        {
            using var midi = await Task.Run(AlsaMidi.TryOpen, token.Token);
            token.Token.ThrowIfCancellationRequested();
            if (midi is not null)
            {
                connectedPiano = midi.Name;
                inputMeter.Opacity = 0;
                listen.TooltipText = $"Listening to {midi.Name}";
                inputStatus = $"Listening to {midi.Name}";
                UpdatePractice();
                await Task.Run(() => midi.ListenAsync(frames, seekInput, token.Token));
            }
            else
            {
                inputStatus = "Opening the system audio input…";
                UpdatePractice();
                await Task.Run(() => PulseAudio.ListenAsync(frames, seekInput, token.Token));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            error = e is IOException ? e.Message : "The system audio input stopped responding. Try again.";
        }
        finally
        {
            capture = null;
            connectedPiano = null;
            app.Release();
            if (!closed)
            {
                if (!usingScreenKeys)
                {
                    active = [];
                    inputStatus = error ?? "Listening paused";
                }
                inputLevel = 0;
                inputMeter.Opacity = 1;
                inputMeter.QueueDraw();
                listen.TooltipText = "Listen to a connected piano or the system audio input";
                listen.Label = "Start listening";
                listen.Sensitive = HasSong && preview is null;
                listen.AddCssClass("suggested-action");
                UpdatePractice();
            }
        }
    }

    private void ApplyFrame(AudioFrame frame)
    {
        if (connectedPiano is null)
        {
            inputLevel = Math.Clamp((60 + 20 * Math.Log10(Math.Max(frame.Level, 0.001f))) / 60, 0, 1);
            inputMeter.QueueDraw();
        }
        var changed = !receivedAudio || !active.SequenceEqual(frame.Active) || frame.NewNotes.Count > 0;
        receivedAudio = true;
        inputStatus = null;
        active = frame.Active;
        if (frame.NewNotes.Count > 0 && practice.Play(frame.NewNotes) is { } attempt)
            lastAttempt = attempt;
        if (changed)
            UpdatePractice();
    }

    private void ScreenKeyChanged(PianoNote note, bool pressed)
    {
        if (closed)
            return;
        if (pressed)
        {
            StopPreview();
            keyboard.CancelScrub();
        }
        if (pressed || !auditionNotes.Contains(note))
            playback.SetKey(note, pressed);
        if (pressed)
        {
            // Switch explicitly instead of letting the microphone hear the speakers
            // and feeding the same note into the exercise a second time.
            usingScreenKeys = true;
            inputStatus = null;
            if (capture is { IsCancellationRequested: false } recording)
            {
                listen.Sensitive = false;
                recording.Cancel();
            }
            if (HasSong && screenAttemptTimer == 0)
                screenAttemptTimer = GLib.Functions.TimeoutAdd(0, 80, CommitScreenAttempt);
        }
        if (usingScreenKeys)
        {
            active = keyboard.ScreenKeys.Held;
            UpdatePractice();
        }
    }

    private void BeginRollSeek()
    {
        seekInput.Suspend();
        StopPreview();
        CancelScreenAttempt();
        keyboard.ScreenKeys.ReleaseAll();
        active = [];
    }

    private void ShowSeekPosition(int? step)
    {
        seekStep = step;
        if (step is null)
            seekInput.Resume();
        if (!closed)
            UpdatePractice();
    }

    private void FinishRollSeek(int step)
    {
        seekStep = null;
        practice.Seek(step);
        previewFrom = step;
        lastAttempt = null;
        inputStatus = null;
        seekInput.Resume();
        UpdatePractice(reset: true);
    }

    private void StopListeningForSongChange()
    {
        if (capture is { IsCancellationRequested: false } recording)
        {
            listen.Sensitive = false;
            recording.Cancel();
        }
    }

    private void AuditionRoll(IReadOnlyList<PianoNote> notes)
    {
        StopAudition();
        if (closed || notes.Count == 0)
            return;
        StopPreview();
        // Keep microphone listening active without feeding our own scrub sounds into it.
        if (capture is { IsCancellationRequested: false } && connectedPiano is null)
            return;
        if (playbackError is { } error)
        {
            inputStatus = error;
            UpdatePractice();
            return;
        }
        auditionNotes = notes;
        foreach (var note in notes)
            playback.SetKey(note, true);
        keyboard.ShowAudition(notes);
        auditionTimer = GLib.Functions.TimeoutAdd(0, 175, () =>
        {
            auditionTimer = 0;
            StopAudition();
            return false;
        });
    }

    private void StopAudition()
    {
        if (auditionTimer != 0)
        {
            GLib.Source.Remove(auditionTimer);
            auditionTimer = 0;
        }
        if (auditionNotes.Count == 0)
            return;
        foreach (var note in auditionNotes)
            if (!keyboard.ScreenKeys.IsHeld(note))
                playback.SetKey(note, false);
        auditionNotes = [];
        if (!closed)
            keyboard.ShowAudition([]);
    }

    private bool CommitScreenAttempt()
    {
        screenAttemptTimer = 0;
        var struck = keyboard.ScreenKeys.TakeStruck();
        if (struck.Length != 0 && practice.Play(struck) is { } attempt)
            lastAttempt = attempt;
        UpdatePractice();
        return false;
    }

    private void CancelScreenAttempt()
    {
        if (screenAttemptTimer != 0)
        {
            GLib.Source.Remove(screenAttemptTimer);
            screenAttemptTimer = 0;
        }
        keyboard.ScreenKeys.TakeStruck();
    }

    private async Task OpenLibraryAsync()
    {
        if (library is not null)
            return;
        StopPreview(keepPosition: true);
        keyboard.ReleaseContacts();
        CancelScreenAttempt();
        StopListeningForSongChange();
        var view = new SongLibraryView(playback, () => playbackError);
        library = view;
        view.Back += CloseLibrary;
        view.SongOpened += song =>
        {
            CloseLibrary();
            LoadSong(song);
        };
        pages.AddNamed(view.Widget, "songs");
        pages.VisibleChildName = "songs";
        await view.LoadAsync();
    }

    private void CloseLibrary()
    {
        if (library is not { } view)
            return;
        library = null;
        view.Close();
        pages.VisibleChildName = "piano";
        pages.Remove(view.Widget);
        open.GrabFocus();
    }

    public async Task OpenMidiFile(string? path)
    {
        var request = ++fileOpenRequest;
        var token = lifetime.Token;
        try
        {
            if (path is null)
                throw new IOException("Choose a local MIDI file.");
            var song = await Task.Run(async () => MidiSong.Open(
                await MidiReader.OpenAsync(path, token).ConfigureAwait(false), Path.GetFileNameWithoutExtension(path)), token);
            if (!closed && request == fileOpenRequest)
            {
                CloseLibrary();
                LoadSong(song);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (closed || request != fileOpenRequest)
                return;
            var alert = Adw.AlertDialog.New("Could not open MIDI file", error.Message);
            alert.AddResponse("close", "Close");
            alert.CloseResponse = "close";
            alert.Present(Window);
        }
    }

    private void LoadSong(MidiSong song)
    {
        StopPreview();
        keyboard.ReleaseContacts();
        StopListeningForSongChange();
        CancelScreenAttempt();
        practice = new(song.Exercise);
        keyboard.SetBars(song.Bars);
        previewFrom = 0;
        lastAttempt = null;
        active = [];
        inputStatus = null;
        songTitle.Label_ = song.Exercise.Name;
        songTitle.TooltipText = song.Exercise.Name;
        composer.Label_ = song.Metadata.Composer ?? "";
        composer.TooltipText = song.Metadata.Composer;
        composer.Visible = song.Metadata.Composer is not null;
        play.Sensitive = true;
        listen.Sensitive = capture?.IsCancellationRequested != true;
        UpdatePractice(reset: true);
    }

    private void UpdateStepCounter(int? playbackStep)
    {
        var position = practice.StepCounter(seekStep, playbackStep);
        if (position == displayedCounter)
            return;
        displayedCounter = position;
        stepLabel.Label_ = position.Total == 0 ? "" : $"{position.Current} / {position.Total}";
    }

    private void UpdatePractice(bool reset = false)
    {
        var expected = practice.ExpectedStep;
        UpdateStepCounter(preview?.Frame.Step);
        feedback.RemoveCssClass("piano-wrong");
        if (seekStep is { } destination)
            feedback.Label_ = $"Seeking · Step {destination + 1} · {Exercise.FormatStep(practice.Exercise.Steps[destination])}";
        else if (preview is not null)
            feedback.Label_ = previewDevice is { } device ? $"Playing through {device}" : "Playing preview · Your practice progress is unchanged";
        else if (usingScreenKeys && playbackError is { } soundError)
            feedback.Label_ = soundError;
        else if (inputStatus is { } status)
            feedback.Label_ = status;
        else if (!HasSong)
            feedback.Label_ = "Open a song, or play the keyboard below";
        else if (expected is null)
            feedback.Label_ = "Song complete";
        else if (lastAttempt is { Correct: false } wrong)
        {
            feedback.AddCssClass("piano-wrong");
            feedback.Label_ = wrong.Missing.Count > 0
                ? $"Heard {Exercise.FormatStep(wrong.Heard)} · Missing {Exercise.FormatStep(wrong.Missing)}"
                : $"Extra: {Exercise.FormatStep(wrong.Extra)}";
        }
        else if (capture is null && !usingScreenKeys)
            feedback.Label_ = "Play the keys below, or start listening to your piano";
        else if (lastAttempt is { Correct: true } right && expected.SequenceEqual(right.Heard))
            feedback.Label_ = $"Release and play {Exercise.FormatStep(expected)} again";
        else
            feedback.Label_ = $"At the line: {Exercise.FormatStep(expected)}";
        feedback.TooltipText = feedback.Label_;
        keyboard.Update(practice, active, lastAttempt, reset);
    }

    private static Gtk.Label Label(string text, string cssClass)
    {
        var label = Gtk.Label.New(text);
        label.Xalign = 0;
        label.AddCssClass(cssClass);
        return label;
    }
}
