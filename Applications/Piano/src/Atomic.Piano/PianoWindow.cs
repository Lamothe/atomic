using System.Diagnostics;
using Atomic.Shared.WindowChrome;

namespace Atomic.Piano;

internal sealed class PianoWindow
{
    public const string ApplicationId = "atomic.piano";
    private readonly Adw.Application app;
    private readonly Gtk.StringList exerciseNames = Gtk.StringList.New([.. Exercise.Presets.Select(e => e.Name), "Custom sequence"]);
    private readonly Gtk.DropDown exercises;
    private readonly Adw.WindowTitle title = Adw.WindowTitle.New("ATOMIC Piano", "");
    private readonly Gtk.Entry custom = Gtk.Entry.New();
    private readonly Gtk.Box customRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
    private readonly Gtk.Label customError = Label("", "piano-wrong");
    private readonly Gtk.Label feedback = Label("", "dim-label");
    private readonly Gtk.Label stepLabel = Label("", "numeric");
    private readonly PianoKeyboard keyboard = new();
    private readonly Gtk.Button play = Gtk.Button.NewWithLabel("Play");
    private readonly Gtk.Button listen = Gtk.Button.NewWithLabel("Start listening");
    private readonly Gtk.DrawingArea inputMeter = Gtk.DrawingArea.New();
    private readonly CancellationTokenSource lifetime = new();
    private readonly PianoPlayback playback;
    private Practice practice = new(Exercise.Presets[0]);
    private Exercise? customExercise;
    private Exercise? midiExercise;
    private Attempt? lastAttempt;
    private IReadOnlyList<PianoNote> active = [];
    private CancellationTokenSource? capture;
    private string? inputStatus;
    private string? playbackError;
    private uint screenAttemptTimer;
    private ExercisePreview? preview;
    private uint previewTimer;
    private long previewStarted;
    private int previewFrom;
    private int? seekStep;
    private uint auditionTimer;
    private IReadOnlyList<PianoNote> auditionNotes = [];
    private bool usingScreenKeys;
    private bool receivedAudio;
    private bool closed;
    private double inputLevel;

    public PianoWindow(Adw.Application app)
    {
        this.app = app;
        exercises = Gtk.DropDown.New(exerciseNames, null);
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
        header.TitleWidget = title;
        var import = Gtk.Button.NewWithLabel("Import MIDI…");
        import.OnClicked += async (_, _) =>
        {
            StopPreview();
            import.Sensitive = false;
            try { await ImportMidiAsync(); }
            finally { if (!closed) import.Sensitive = true; }
        };
        header.PackStart(import);
        if (GtkWindowChrome.DecorationLayout is { } layout)
            header.DecorationLayout = layout;
        var toolbar = Adw.ToolbarView.New();
        toolbar.AddTopBar(header);
        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        content.MarginTop = content.MarginBottom = content.MarginStart = content.MarginEnd = 10;
        content.Append(BuildControls());
        content.Append(customRow);
        content.Append(customError);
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
        footer.Append(stepLabel);
        content.Append(footer);
        toolbar.Content = content;
        Window.Content = toolbar;
        Window.OnCloseRequest += (_, _) =>
        {
            closed = true;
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
        exercises.Hexpand = true;
        exercises.TooltipText = "Choose a practice exercise";
        exercises.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() != "selected")
                return;
            StopPreview();
            var selected = (int)exercises.Selected;
            customRow.Visible = selected == Exercise.Presets.Count;
            customError.Visible = false;
            if (customRow.Visible)
            {
                if (customExercise is not null)
                    ChangeExercise(customExercise);
                custom.GrabFocus();
            }
            else if (selected >= 0 && selected < Exercise.Presets.Count)
            {
                ChangeExercise(Exercise.Presets[selected]);
            }
            else if (selected == Exercise.Presets.Count + 1 && midiExercise is not null)
            {
                ChangeExercise(midiExercise);
            }
        };
        row.Append(exercises);
        var restart = Gtk.Button.NewFromIconName("view-refresh-symbolic");
        restart.TooltipText = "Restart exercise";
        restart.OnClicked += (_, _) =>
        {
            practice.Restart();
            ClearFeedback();
        };
        row.Append(restart);

        play.WidthRequest = 64;
        play.AddCssClass("piano-play");
        play.TooltipText = "Hear the selected exercise or MIDI section";
        play.OnClicked += (_, _) =>
        {
            if (preview is null)
                StartPreview();
            else
                StopPreview();
        };
        row.Append(play);

        listen.AddCssClass("suggested-action");
        listen.TooltipText = "Listen to a piano through the system audio input";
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
        row.Append(listen);
        inputMeter.ContentWidth = 5;
        inputMeter.ContentHeight = 23;
        inputMeter.Valign = Gtk.Align.Center;
        inputMeter.TooltipText = "System audio input level";
        inputMeter.SetDrawFunc((_, cr, width, height) =>
        {
            cr.SetSourceRgb(0.24, 0.25, 0.30);
            cr.Paint();
            cr.SetSourceRgb(0.72, 0.58, 1.0);
            cr.Rectangle(0, (1 - inputLevel) * height, width, inputLevel * height);
            cr.Fill();
        });
        row.Append(inputMeter);

        custom.PlaceholderText = "Enter notes, e.g. C4 D4 [E4+G4]";
        custom.Hexpand = true;
        custom.MaxLength = 1_536;
        custom.OnActivate += (_, _) => ApplyCustom();
        var apply = Gtk.Button.NewWithLabel("Use notes");
        apply.OnClicked += (_, _) => ApplyCustom();
        customRow.Append(custom);
        customRow.Append(apply);
        customRow.Visible = false;
        customError.Visible = false;
        customError.Wrap = true;
        return row;
    }

    private void StartPreview()
    {
        if (playbackError is { } error)
        {
            inputStatus = error;
            UpdatePractice();
            return;
        }
        keyboard.ReleaseContacts();
        CancelScreenAttempt();
        active = [];
        preview = new ExercisePreview(practice.Exercise, previewFrom);
        inputStatus = null;
        capture?.Cancel(); // Do not count the app's own sound as a practice attempt.
        listen.Sensitive = false;
        play.Label = "Stop";
        play.TooltipText = "Stop playback and return to practice";
        UpdatePractice();
        previewStarted = Stopwatch.GetTimestamp();
        if (PreviewTick())
            previewTimer = GLib.Functions.TimeoutAdd(0, 12, PreviewTick);
    }

    private bool PreviewTick()
    {
        if (preview is { } playing && playing.Advance(Stopwatch.GetElapsedTime(previewStarted).TotalSeconds, playback.SetKey))
        {
            keyboard.ShowPreview(playing.StepPosition, playing.Sounding);
            return true;
        }
        previewTimer = 0;
        StopPreview();
        return false;
    }

    private void StopPreview()
    {
        if (preview is not { } playing)
            return;
        preview = null;
        if (previewTimer != 0)
        {
            GLib.Source.Remove(previewTimer);
            previewTimer = 0;
        }
        playing.Stop(playback.SetKey);
        if (!closed)
        {
            play.Label = "Play";
            play.TooltipText = "Hear the selected exercise or MIDI section";
            listen.Sensitive = capture?.IsCancellationRequested != true;
            keyboard.ShowPreview(null, []);
            UpdatePractice();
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
        inputStatus = "Opening the system audio input…";
        UpdatePractice();
        string? error = null;
        app.Hold();
        var frames = new Progress<AudioFrame>(frame =>
        {
            if (!closed && capture == token && !token.IsCancellationRequested)
                ApplyFrame(frame);
        });
        try
        {
            await Task.Run(() => PulseAudio.ListenAsync(frames, token.Token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            error = e is IOException ? e.Message : "The system audio input stopped responding. Try again.";
        }
        finally
        {
            capture = null;
            app.Release();
            if (!closed)
            {
                if (!usingScreenKeys)
                {
                    active = [];
                    inputStatus = error ?? "Listening paused";
                }
                inputLevel = 0;
                inputMeter.QueueDraw();
                listen.Label = "Start listening";
                listen.Sensitive = preview is null;
                listen.AddCssClass("suggested-action");
                UpdatePractice();
            }
        }
    }

    private void ApplyFrame(AudioFrame frame)
    {
        inputLevel = Math.Clamp((60 + 20 * Math.Log10(Math.Max(frame.Level, 0.001f))) / 60, 0, 1);
        inputMeter.QueueDraw();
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
            if (screenAttemptTimer == 0)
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
        StopPreview();
        CancelScreenAttempt();
        keyboard.ScreenKeys.ReleaseAll();
        active = [];
        PauseCaptureForRoll();
    }

    private void ShowSeekPosition(int? step)
    {
        seekStep = step;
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
        UpdatePractice(reset: true);
    }

    private void PauseCaptureForRoll()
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
        PauseCaptureForRoll();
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

    private async Task ImportMidiAsync()
    {
        string? path;
        try
        {
            var picker = Gtk.FileDialog.New();
            picker.Title = "Open MIDI file";
            picker.Modal = true;
            var filter = Gtk.FileFilter.New();
            filter.SetName("MIDI files (.mid, .midi)");
            filter.AddSuffix("mid");
            filter.AddSuffix("midi");
            picker.SetDefaultFilter(filter);
            using var file = await picker.OpenAsync(Window);
            if (file is null || closed)
                return;
            path = file.GetPath();
        }
        catch (GLib.GException)
        {
            // The file chooser was dismissed.
            return;
        }
        if (path is null)
        {
            ShowImportError("Choose a MIDI file available through the local file system.");
            return;
        }

        try
        {
            var token = lifetime.Token;
            var (midi, parts) = await Task.Run(async () =>
            {
                var file = await MidiReader.OpenAsync(path, token).ConfigureAwait(false);
                return (file, MidiPart.Choices(file));
            }, token);
            if (closed)
                return;
            if (parts.Count == 0)
            {
                ShowImportError("This file has no melodic notes on the A0–C8 keyboard.");
                return;
            }
            var name = Path.GetFileNameWithoutExtension(path);
            var lesson = await MidiImportDialog.ChooseAsync(Window, name, midi, parts, token);
            if (lesson is null || closed)
                return;
            if (midiExercise is null)
                exerciseNames.Append("Imported MIDI");
            midiExercise = lesson;
            var selected = (uint)Exercise.Presets.Count + 1;
            if (exercises.Selected == selected)
                ChangeExercise(lesson);
            else
                exercises.Selected = selected;
        }
        catch (OperationCanceledException) when (closed) { }
        catch (InvalidDataException error)
        {
            if (!closed)
                ShowImportError(error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!closed)
                ShowImportError("The file could not be read. Check that it is still available and try again.");
        }
    }

    private void ShowImportError(string body)
    {
        var dialog = Adw.AlertDialog.New("Could not import MIDI", body);
        dialog.AddResponse("close", "Close");
        dialog.DefaultResponse = dialog.CloseResponse = "close";
        dialog.Present(Window);
    }

    private void ApplyCustom()
    {
        customError.Visible = !Exercise.TryParse(custom.GetText(), out var exercise, out var error);
        customError.Label_ = error ?? "";
        if (exercise is not null)
        {
            customExercise = exercise;
            ChangeExercise(exercise);
        }
    }

    private void ChangeExercise(Exercise exercise)
    {
        practice = new(exercise);
        title.Subtitle = exercise.Roll is not null ? exercise.Name : "";
        ClearFeedback();
    }

    private void ClearFeedback()
    {
        StopPreview();
        keyboard.CancelScrub();
        previewFrom = 0;
        CancelScreenAttempt();
        lastAttempt = null;
        UpdatePractice(reset: true);
    }

    private void UpdatePractice(bool reset = false)
    {
        var total = practice.Exercise.Steps.Count;
        var expected = practice.ExpectedStep;
        stepLabel.Label_ = seekStep is { } selected ? $"{selected + 1} / {total}" : $"{practice.Completed} / {total}";
        feedback.RemoveCssClass("piano-wrong");
        if (seekStep is { } destination)
            feedback.Label_ = $"Seeking · Step {destination + 1} · {Exercise.FormatStep(practice.Exercise.Steps[destination])}";
        else if (preview is not null)
            feedback.Label_ = "Playing preview · Your practice progress is unchanged";
        else if (usingScreenKeys && playbackError is { } soundError)
            feedback.Label_ = soundError;
        else if (inputStatus is { } status)
            feedback.Label_ = status;
        else if (expected is null)
            feedback.Label_ = "Exercise complete";
        else if (lastAttempt is { Correct: false } wrong)
        {
            feedback.AddCssClass("piano-wrong");
            feedback.Label_ = wrong.Missing.Count > 0
                ? $"Heard {Exercise.FormatStep(wrong.Heard)} · Missing {Exercise.FormatStep(wrong.Missing)}"
                : $"Extra: {Exercise.FormatStep(wrong.Extra)}";
        }
        else if (capture is null && !usingScreenKeys)
            feedback.Label_ = "Play the keys below, or start listening to use a microphone";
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
