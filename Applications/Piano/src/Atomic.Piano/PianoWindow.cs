using Gtk;
using System.Text.Json;
using Atomic.Shared.WindowChrome;

namespace Atomic.Piano;

internal sealed class PianoWindow
{
    public const string ApplicationId = "atomic.piano";
    private readonly Adw.Application app;
    private readonly Gtk.DropDown exercises = Gtk.DropDown.NewFromStrings([.. Exercise.Presets.Select(e => e.Name), "Custom sequence"]);
    private readonly Gtk.Entry custom = Gtk.Entry.New();
    private readonly Gtk.Box customRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
    private readonly Gtk.Label customError = Label("", "piano-wrong");
    private readonly Gtk.Label stage = Label("", "piano-eyebrow", "dim-label");
    private readonly Gtk.Label target = Label("", "piano-target");
    private readonly Gtk.Label feedback = Label("");
    private readonly Gtk.Label upcoming = Label("", "dim-label");
    private readonly Gtk.ProgressBar progress = Gtk.ProgressBar.New();
    private readonly PianoKeyboard keyboard = new();
    private readonly Gtk.DropDown microphones = Gtk.DropDown.NewFromStrings([]);
    private readonly Gtk.Button refresh = Gtk.Button.NewFromIconName("view-refresh-symbolic");
    private readonly Gtk.Button listen = Gtk.Button.NewWithLabel("Start listening");
    private readonly Gtk.Label inputStatus = Label("", "dim-label");
    private readonly Gtk.LevelBar inputLevel = Gtk.LevelBar.NewForInterval(0, 1);
    private readonly Gtk.Scale sensitivity = Gtk.Scale.NewWithRange(Gtk.Orientation.Horizontal, 1, 10, 1);
    private readonly CancellationTokenSource lifetime = new();
    private AudioInput[] inputs = [];
    private Practice practice = new(Exercise.Presets[0]);
    private Exercise? customExercise;
    private Attempt? lastAttempt;
    private IReadOnlyList<PianoNote> active = [];
    private CancellationTokenSource? capture;
    private bool refreshing;
    private bool receivedAudio;
    private bool closed;
    private float gate;

    public PianoWindow(Adw.Application app)
    {
        this.app = app;
        Window = Adw.ApplicationWindow.New(app);
        Window.Title = "ATOMIC Piano";
        Window.SetDefaultSize(850, 730);
        Window.SetSizeRequest(440, 440);
        var header = Adw.HeaderBar.New();
        header.TitleWidget = Adw.WindowTitle.New("ATOMIC Piano", "Note practice");
        if (GtkWindowChrome.DecorationLayout is { } layout)
            header.DecorationLayout = layout;
        var toolbar = Adw.ToolbarView.New();
        toolbar.AddTopBar(header);
        var scroller = Gtk.ScrolledWindow.New();
        scroller.HscrollbarPolicy = Gtk.PolicyType.Never;
        var clamp = Adw.Clamp.New();
        clamp.MaximumSize = 980;
        clamp.TighteningThreshold = 740;
        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 18);
        content.MarginTop = 20;
        content.MarginBottom = 20;
        content.MarginStart = content.MarginEnd = 20;

        content.Append(BuildExercises());
        content.Append(BuildPractice());
        content.Append(BuildKeyboard());
        content.Append(BuildMicrophone());
        clamp.Child = content;
        scroller.Child = clamp;
        toolbar.Content = scroller;
        Window.Content = toolbar;
        Window.OnCloseRequest += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            lifetime.Dispose();
            return false;
        };
        UpdatePractice(resetRange: true);
        _ = RefreshAsync();
    }

    public Adw.ApplicationWindow Window { get; }

    private Gtk.Box BuildExercises()
    {
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        row.Append(Label("Exercise", "heading"));
        exercises.Hexpand = true;
        exercises.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() != "selected")
                return;
            var selected = (int)exercises.Selected;
            var isCustom = selected == Exercise.Presets.Count;
            customRow.Visible = isCustom;
            customError.Visible = false;
            if (isCustom)
            {
                if (customExercise is not null)
                    ChangeExercise(customExercise);
                else
                    custom.GrabFocus();
            }
            else if (selected >= 0 && selected < Exercise.Presets.Count)
            {
                ChangeExercise(Exercise.Presets[selected]);
            }
        };
        row.Append(exercises);
        var restart = Gtk.Button.NewWithLabel("Restart");
        restart.OnClicked += (_, _) =>
        {
            practice.Restart();
            ClearFeedback();
        };
        row.Append(restart);
        box.Append(row);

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
        box.Append(customRow);
        box.Append(customError);
        return box;
    }

    private Gtk.Box BuildPractice()
    {
        var panel = Gtk.Box.New(Gtk.Orientation.Vertical, 5);
        panel.AddCssClass("piano-panel");
        panel.Append(stage);
        panel.Append(target);
        panel.Append(feedback);
        panel.Append(upcoming);
        progress.MarginTop = 6;
        panel.Append(progress);
        return panel;
    }

    private Gtk.Box BuildKeyboard()
    {
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 7);
        var legend = Gtk.Box.New(Gtk.Orientation.Horizontal, 16);
        legend.Append(LegendItem("Play", "piano-blue"));
        legend.Append(LegendItem("Correct", "piano-green"));
        legend.Append(LegendItem("Wrong", "piano-red"));
        box.Append(legend);
        box.Append(keyboard.Detail);
        box.Append(Label("FULL KEYBOARD · A0–C8", "piano-eyebrow", "dim-label"));
        box.Append(keyboard.Overview);
        return box;
    }

    private Gtk.Box BuildMicrophone()
    {
        var panel = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        panel.AddCssClass("piano-panel");
        panel.Append(Label("Microphone", "heading"));
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        microphones.Hexpand = true;
        microphones.EnableSearch = true;
        microphones.TooltipText = "Choose the microphone or audio interface connected to your piano";
        refresh.TooltipText = "Refresh microphones";
        refresh.OnClicked += async (_, _) => await RefreshAsync();
        listen.AddCssClass("suggested-action");
        listen.OnClicked += async (_, _) =>
        {
            if (capture is { } current)
            {
                listen.Label = "Stopping…";
                listen.Sensitive = false;
                current.Cancel();
            }
            else if (microphones.Selected < inputs.Length)
            {
                await ListenAsync(inputs[microphones.Selected]);
            }
        };
        row.Append(microphones);
        row.Append(refresh);
        row.Append(listen);
        panel.Append(row);

        var meters = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        meters.Append(Label("Input level", "dim-label"));
        inputLevel.Hexpand = true;
        inputLevel.Valign = Gtk.Align.Center;
        meters.Append(inputLevel);
        var caption = Label("Sensitivity", "dim-label");
        caption.MarginStart = 8;
        meters.Append(caption);
        sensitivity.WidthRequest = 90;
        sensitivity.TooltipText = "Increase sensitivity for quiet notes; reduce it if background noise triggers notes";
        sensitivity.SetValue(7);
        sensitivity.OnValueChanged += (_, _) => SetGate();
        SetGate();
        meters.Append(sensitivity);
        panel.Append(meters);
        panel.Append(inputStatus);
        return panel;
    }

    private void SetGate() => Volatile.Write(ref gate, MathF.Pow(10, (-24 - 3 * (float)sensitivity.GetValue()) / 20));

    private async Task RefreshAsync()
    {
        if (refreshing || capture is not null)
            return;
        refreshing = true;
        UpdateInputControls("Looking for microphones…");
        var selected = microphones.Selected < inputs.Length ? inputs[microphones.Selected].Id : null;
        string status;
        try
        {
            var found = await PulseAudio.ListInputsAsync(lifetime.Token);
            if (closed)
                return;
            inputs = found.Sources;
            var index = Array.FindIndex(inputs, source => source.Id == selected);
            if (index == -1)
                index = Array.FindIndex(inputs, source => source.Id == found.DefaultId);
            microphones.Model = Gtk.StringList.New(inputs.Length > 0 ? [.. inputs.Select(i => i.Name)] : ["No microphones found"]);
            microphones.Selected = (uint)Math.Max(0, index);
            status = inputs.Length > 0
                ? "Microphone off. Audio is processed locally and is not saved."
                : "No microphone found. Connect or enable an audio input, then refresh.";
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or JsonException)
        {
            if (closed)
                return;
            inputs = [];
            microphones.Model = Gtk.StringList.New(["Microphones unavailable"]);
            status = e is IOException ? e.Message : "Could not list microphones. Check that PipeWire is running, then refresh.";
        }
        refreshing = false;
        UpdateInputControls(status);
    }

    private async Task ListenAsync(AudioInput input)
    {
        using var token = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        capture = token;
        receivedAudio = false;
        UpdateInputControls("Opening microphone…");
        string status = "Microphone off. Your place in the exercise is kept.";
        app.Hold();
        var frames = new Progress<AudioFrame>(frame =>
        {
            if (!closed && capture == token && !token.IsCancellationRequested)
                ApplyFrame(frame);
        });
        try
        {
            await Task.Run(() => PulseAudio.ListenAsync(input, () => Volatile.Read(ref gate), frames, token.Token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            status = e is IOException ? e.Message : "The microphone stopped responding. Refresh the list and try again.";
        }
        finally
        {
            capture = null;
            app.Release();
            if (!closed)
            {
                active = [];
                inputLevel.Value = 0;
                UpdatePractice();
                UpdateInputControls(status);
            }
        }
    }

    private void UpdateInputControls(string status)
    {
        var running = capture is not null;
        refresh.Sensitive = !running && !refreshing;
        microphones.Sensitive = !running && !refreshing && inputs.Length > 0;
        listen.Sensitive = !refreshing && inputs.Length > 0;
        listen.Label = running ? "Stop listening" : "Start listening";
        if (running)
            listen.RemoveCssClass("suggested-action");
        else
            listen.AddCssClass("suggested-action");
        inputStatus.Label_ = status;
    }

    private void ApplyFrame(AudioFrame frame)
    {
        if (!receivedAudio)
        {
            receivedAudio = true;
            inputStatus.Label_ = "Listening · Play the blue note or chord together, without the sustain pedal.";
        }
        inputLevel.Value = Math.Clamp((60 + 20 * Math.Log10(Math.Max(frame.Level, 0.001f))) / 60, 0, 1);
        var changed = !active.SequenceEqual(frame.Active) || frame.NewNotes.Count > 0;
        active = frame.Active;
        if (frame.NewNotes.Count > 0 && practice.Play(frame.NewNotes) is { } attempt)
            lastAttempt = attempt;
        if (changed)
            UpdatePractice();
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
        ClearFeedback();
    }

    private void ClearFeedback()
    {
        lastAttempt = null;
        UpdatePractice(resetRange: true);
    }

    private void UpdatePractice(bool resetRange = false)
    {
        var total = practice.Exercise.Steps.Count;
        var expected = practice.ExpectedStep;
        stage.Label_ = expected is not null
            ? $"{practice.Exercise.Name.ToUpperInvariant()}  ·  STEP {practice.Completed + 1} OF {total}"
            : $"{practice.Exercise.Name.ToUpperInvariant()}  ·  {total} OF {total} STEPS";
        target.Label_ = expected is { } step ? $"Play {Exercise.FormatStep(step)}" : "Exercise complete";
        if (expected is not null)
            target.RemoveCssClass("piano-complete");
        else
            target.AddCssClass("piano-complete");
        progress.Fraction = (double)practice.Completed / total;
        feedback.RemoveCssClass("piano-good");
        feedback.RemoveCssClass("piano-wrong");
        if (lastAttempt is { } attempt)
        {
            feedback.AddCssClass(attempt.Correct ? "piano-good" : "piano-wrong");
            if (attempt.Correct)
            {
                feedback.Label_ = expected is { } next && next.SequenceEqual(attempt.Heard)
                    ? $"Correct · Release and play {Exercise.FormatStep(attempt.Heard)} again."
                    : $"Correct · {Exercise.FormatStep(attempt.Heard)}";
            }
            else if (attempt.Missing.Count > 0)
            {
                feedback.Label_ = $"Heard {Exercise.FormatStep(attempt.Heard)} · Missing {Exercise.FormatStep(attempt.Missing)} · Try {Exercise.FormatStep(attempt.Expected)} again.";
            }
            else
            {
                feedback.Label_ = $"Heard {Exercise.FormatStep(attempt.Heard)} · Extra notes · Try {Exercise.FormatStep(attempt.Expected)} again.";
            }
        }
        else
        {
            feedback.Label_ = "Take your time. The exercise waits for the right note.";
        }

        const int preview = 5;
        var remaining = practice.Exercise.Steps.Skip(practice.Completed + 1).Take(preview).ToArray();
        upcoming.Label_ = remaining.Length > 0
            ? $"Next: {string.Join("  ·  ", remaining.Select(Exercise.FormatStep))}{(total > practice.Completed + preview + 1 ? "  …" : "")}"
            : expected is not null ? "Last step" : "Restart or choose another exercise to keep practising.";
        keyboard.Update(expected, lastAttempt is { } sounding && sounding.Heard.Any(active.Contains) ? sounding : null, resetRange);
    }

    private static Gtk.Label Label(string text, params string[] classes)
    {
        var label = Gtk.Label.New(text);
        label.Xalign = 0;
        label.Wrap = true;
        foreach (var css in classes)
            label.AddCssClass(css);
        return label;
    }

    private static Gtk.Widget LegendItem(string text, string colour)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 5);
        var dot = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        dot.Valign = Gtk.Align.Center;
        dot.AddCssClass("piano-dot");
        dot.AddCssClass(colour);
        row.Append(dot);
        row.Append(Label(text, "dim-label"));
        return row;
    }
}
