using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Atomic.Desktop.Compositor.Greeter;
using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor.Tests;

/// <summary>
/// greetd-ipc(7) framing. The protocol is length-prefixed, not
/// line-delimited, and a socket read can end anywhere: inside the prefix,
/// inside a payload, or after several whole messages. Each of those is a test
/// because each one is a way a naive reader loses or corrupts the stream.
/// </summary>
public class GreeterFramingTests
{
    [Fact]
    public void Encode_PrefixesTheUtf8PayloadWithALittleEndianLength()
    {
        const string json = "{\"type\":\"create_session\",\"username\":\"michael\"}";
        var frame = GreeterFraming.Encode(json);
        var payloadLength = Encoding.UTF8.GetByteCount(json);

        Assert.Equal(4 + payloadLength, frame.Length);
        Assert.Equal(payloadLength, BinaryPrimitives.ReadInt32LittleEndian(frame));
        Assert.Equal(json, Encoding.UTF8.GetString(frame, 4, payloadLength));
    }

    [Fact]
    public void Encode_MeasuresLengthInBytesNotCharacters()
    {
        // A username or PAM prompt can be non-ASCII; the length is the UTF-8
        // byte count, which is larger than the character count here.
        const string json = "{\"auth_message\":\"Пароль\"}";
        var frame = GreeterFraming.Encode(json);

        Assert.Equal(Encoding.UTF8.GetByteCount(json), BinaryPrimitives.ReadInt32LittleEndian(frame));
        Assert.True(frame.Length - 4 > json.Length, "the payload should have grown over its character count");
    }

    [Fact]
    public void Read_HandlesALengthPrefixSplitAcrossReads()
    {
        const string json = "{\"type\":\"auth_message\",\"auth_message_type\":\"secret\",\"auth_message\":\"PIN or password\"}";
        var reader = new GreeterFrameReader(new ChunkStream(GreeterFraming.Encode(json), chunk: 1));

        Assert.Equal(json, reader.Read());
    }

    [Fact]
    public void Read_HandlesSeveralMessagesDeliveredInOneRead()
    {
        const string first = "{\"type\":\"auth_message\",\"auth_message_type\":\"secret\",\"auth_message\":\"Password\"}";
        const string second = "{\"type\":\"success\"}";
        var frames = GreeterFraming.Encode(first).Concat(GreeterFraming.Encode(second)).ToArray();
        var stream = new ChunkStream(frames, chunk: frames.Length);
        var reader = new GreeterFrameReader(stream);

        Assert.Equal(first, reader.Read());
        Assert.Equal(second, reader.Read());

        // Both messages were already in the one socket read: the second must
        // come from the reader's buffer, not from a second read.
        Assert.Equal(1, stream.ReadCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(GreeterFraming.MaxMessageBytes + 1)]
    [InlineData(int.MaxValue)]
    public void Read_RejectsABogusLengthBeforeAllocatingThePayload(int length)
    {
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, length);
        var reader = new GreeterFrameReader(new ChunkStream(prefix, chunk: 4));

        var exception = Assert.Throws<GreeterProtocolException>(() => reader.Read());
        Assert.Contains("bogus frame length", exception.Message);
    }

    [Fact]
    public void Read_ThrowsEndOfStreamWhenGreetdClosesMidMessage()
    {
        var frame = GreeterFraming.Encode("{\"type\":\"success\"}");
        var reader = new GreeterFrameReader(new ChunkStream(frame[..^3], chunk: 2));

        Assert.Throws<EndOfStreamException>(() => reader.Read());
    }

    [Fact]
    public void Read_RoundTripsNonAsciiJson()
    {
        const string json = "{\"type\":\"auth_message\",\"auth_message_type\":\"visible\",\"auth_message\":\"Код подтверждения\"}";
        var reader = new GreeterFrameReader(new ChunkStream(GreeterFraming.Encode(json), chunk: 3));

        Assert.Equal(json, reader.Read());
    }

    /// <summary>A stream that returns at most <c>chunk</c> bytes per read, counting reads.</summary>
    private sealed class ChunkStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunk;
        private int _position;

        internal ChunkStream(byte[] data, int chunk)
        {
            _data = data;
            _chunk = chunk;
        }

        internal int ReadCalls { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(Span<byte> buffer)
        {
            ReadCalls++;
            var count = Math.Min(Math.Min(_chunk, buffer.Length), _data.Length - _position);
            if (count <= 0)
            {
                return 0;
            }

            _data.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// The greetd conversation as a sequence: success, retryable auth_error,
/// fatal error, and cancel. greetd is explicitly open-ended about how many
/// auth messages arrive, so an info message and a visible prompt are pinned
/// too. Authentication failures never escape this machine as a process exit.
/// </summary>
public class GreeterConversationTests
{
    private static GreeterConversation Started(string username = "michael")
    {
        var conversation = new GreeterConversation();
        conversation.Start(username);
        return conversation;
    }

    [Fact]
    public void Success_AfterSecretResponse_IsReadyToStart()
    {
        var conversation = Started();

        var prompt = conversation.OnMessage(new GreeterAuthMessage("secret", "PIN or password"));
        Assert.Equal(GreeterStepKind.Respond, prompt.Kind);
        Assert.True(prompt.Secret);
        Assert.Equal("PIN or password", prompt.Text);
        Assert.Equal(GreeterPhase.AwaitingResponse, conversation.Phase);

        conversation.Submit();
        Assert.Equal(GreeterPhase.AwaitingResult, conversation.Phase);

        var success = conversation.OnMessage(new GreeterSuccess());
        Assert.Equal(GreeterStepKind.Ready, success.Kind);
        Assert.Equal(GreeterPhase.Ready, conversation.Phase);
        Assert.False(conversation.InFlight);
    }

    [Fact]
    public void Success_WithoutAPrompt_IsReady()
    {
        // A PAM stack can authenticate without asking anything; the session
        // is then ready straight from create_session.
        var conversation = Started();

        var success = conversation.OnMessage(new GreeterSuccess());

        Assert.Equal(GreeterStepKind.Ready, success.Kind);
        Assert.Equal(GreeterPhase.Ready, conversation.Phase);
    }

    [Fact]
    public void AuthError_IsRetryableAndAllowsANewAttempt()
    {
        var conversation = Started();
        conversation.OnMessage(new GreeterAuthMessage("secret", "Password"));
        conversation.Submit();

        var failure = conversation.OnMessage(new GreeterErrorMessage("auth_error", string.Empty));

        Assert.Equal(GreeterStepKind.Retry, failure.Kind);
        Assert.Equal(GreeterConversation.RejectedCredential, failure.Text);
        Assert.Equal(GreeterPhase.Idle, conversation.Phase);

        // Retry is a fresh create_session on the same greeter, not an exit.
        conversation.Start("michael");
        Assert.Equal(GreeterPhase.Created, conversation.Phase);
    }

    [Fact]
    public void AuthError_KeepsTheDescriptionWhenGreetdProvidesOne()
    {
        var conversation = Started();

        var failure = conversation.OnMessage(new GreeterErrorMessage("auth_error", "PIN locked for 5 minutes"));

        Assert.Equal(GreeterStepKind.Retry, failure.Kind);
        Assert.Equal("PIN locked for 5 minutes", failure.Text);
    }

    [Fact]
    public void GeneralError_IsFatalForTheAttemptOnly()
    {
        var conversation = Started();

        var failure = conversation.OnMessage(new GreeterErrorMessage("error", "PAM stack unavailable"));

        Assert.Equal(GreeterStepKind.Fatal, failure.Kind);
        Assert.Equal("PAM stack unavailable", failure.Text);
        Assert.Equal(GreeterPhase.Idle, conversation.Phase);

        // Fatal means this attempt, not the greeter: the next Enter retries.
        conversation.Start("michael");
        Assert.Equal(GreeterPhase.Created, conversation.Phase);
    }

    [Fact]
    public void Cancel_ReturnsToIdleOnlyWhileASessionIsConfigured()
    {
        var conversation = new GreeterConversation();
        Assert.False(conversation.Cancel());

        conversation.Start("michael");
        Assert.True(conversation.InFlight);
        Assert.True(conversation.Cancel());
        Assert.Equal(GreeterPhase.Idle, conversation.Phase);
        Assert.False(conversation.Cancel());
    }

    [Fact]
    public void Cancel_AfterAPromptAlsoCancelsTheConversation()
    {
        var conversation = Started();
        conversation.OnMessage(new GreeterAuthMessage("secret", "Password"));

        Assert.True(conversation.Cancel());
        Assert.Equal(GreeterPhase.Idle, conversation.Phase);

        // The next attempt starts cleanly: no stale prompt or phase.
        conversation.Start("michael");
        Assert.Equal(GreeterPhase.Created, conversation.Phase);
        Assert.Empty(conversation.Prompt);
    }

    [Fact]
    public void InfoMessages_AreAcknowledgedAndKeepTheConversation()
    {
        var conversation = Started();

        var info = conversation.OnMessage(new GreeterAuthMessage("info", "Insert your smartcard"));
        Assert.Equal(GreeterStepKind.Acknowledge, info.Kind);
        Assert.Equal("Insert your smartcard", info.Text);

        // greetd blocks until the response-less acknowledgement arrives.
        conversation.Acknowledge();
        Assert.Equal(GreeterPhase.AwaitingResult, conversation.Phase);

        var secret = conversation.OnMessage(new GreeterAuthMessage("secret", "PIN"));
        Assert.Equal(GreeterStepKind.Respond, secret.Kind);
        Assert.True(secret.Secret);
    }

    [Fact]
    public void InfoMessage_CanBeFollowedBySuccess()
    {
        var conversation = Started();
        Assert.Equal(GreeterStepKind.Acknowledge, conversation.OnMessage(new GreeterAuthMessage("info", "Welcome")).Kind);
        conversation.Acknowledge();

        var success = conversation.OnMessage(new GreeterSuccess());

        Assert.Equal(GreeterStepKind.Ready, success.Kind);
    }

    [Fact]
    public void VisiblePrompt_IsNotSecret()
    {
        var conversation = Started();

        var prompt = conversation.OnMessage(new GreeterAuthMessage("visible", "Verification code"));

        Assert.Equal(GreeterStepKind.Respond, prompt.Kind);
        Assert.False(prompt.Secret);
        Assert.Equal("Verification code", conversation.Prompt);
        Assert.False(conversation.PromptIsSecret);
    }

    [Fact]
    public void UnknownAuthMessageType_IsFatalButNotSticky()
    {
        var conversation = Started();

        var step = conversation.OnMessage(new GreeterAuthMessage("fingerprint", "Touch the reader"));

        Assert.Equal(GreeterStepKind.Fatal, step.Kind);
        Assert.Equal(GreeterPhase.Idle, conversation.Phase);
        conversation.Start("michael");
    }
}

public class GreeterLayoutTests
{
    [Fact]
    public void Compute_CentresTheFormAtScaleOne()
    {
        var layout = GreeterLayout.Compute(1920, 1080, 1);

        Assert.Equal(960, (layout.SecretField.X + layout.Actions.X + layout.Actions.W) / 2);
        Assert.True(layout.Actions.X > layout.SecretField.X + layout.SecretField.W);
        Assert.Equal(540, (layout.Title.Y + layout.ModeSwitch.Y + layout.ModeSwitch.H) / 2);
        Assert.True(layout.Title.Y >= 0);
        Assert.True(layout.ModeSwitch.Y + layout.ModeSwitch.H <= 1080);
    }

    [Fact]
    public void Compute_KeepsTheLogicalLayoutAtScaleTwo()
    {
        Assert.Equal(GreeterLayout.Compute(1920, 1080, 1), GreeterLayout.Compute(3840, 2160, 2));
        var layout = GreeterLayout.Compute(2880, 1800, 2);
        Assert.Equal(104, layout.SecretField.Scaled(2).H);
    }

    [Fact]
    public void Compute_LimitsTheFormWidthOnSmallOutputs()
    {
        var layout = GreeterLayout.Compute(480, 480, 2);

        Assert.InRange(layout.SecretField.X, 1, 120);
        Assert.InRange(layout.SecretField.X + layout.SecretField.W, 120, 239);
        Assert.True(layout.SecretField.Y >= layout.UsernameField.Y + layout.UsernameField.H);
        Assert.True(layout.StatusLine.Y >= layout.SecretField.Y + layout.SecretField.H);
        Assert.True(layout.ModeSwitch.Y + layout.ModeSwitch.H <= 240);

        for (var index = 0; index < GreeterLayout.Keypad.Length; index++)
        {
            var key = layout.KeyBounds(index);
            Assert.True(key.W > 0 && key.H > 0);
            Assert.Equal(GreeterLayout.Keypad[index], layout.KeyAt(key.X + key.W / 2, key.Y + key.H / 2));
        }
    }

    [Fact]
    public void Mask_ReplacesEveryCharacterAndCapsLongSecrets()
    {
        Assert.Equal("••••", GreeterScreen.Mask("1234"));
        Assert.Empty(GreeterScreen.Mask(string.Empty));
        Assert.DoesNotContain('x', GreeterScreen.Mask("my secret"));

        // A pasted 128-character secret must not draw outside the field.
        Assert.Equal(32, GreeterScreen.Mask(new string('x', 128)).Length);
    }

    [Fact]
    public void SecretText_MasksSecretPromptsAndEchoesVisibleOnes()
    {
        var secret = new GreeterSnapshot(
            "michael", "1234", "PIN or password", string.Empty, false, true, true, true, GreeterField.Secret);
        Assert.Equal("••••", GreeterScreen.SecretText(secret));

        var visible = secret with { SecretPrompt = false };
        Assert.Equal("1234", GreeterScreen.SecretText(visible));

        Assert.Equal(
            "Response",
            GreeterScreen.SecretText(visible with { Secret = string.Empty, AwaitingInput = true }));
    }

    [Theory]
    [InlineData(1920, 1080, 1)]
    [InlineData(3840, 2160, 2)]
    public void Draw_LeavesTheWallpaperExposedBesideTheField(int width, int height, int scale)
    {
        var state = new GreeterState("guest");
        var screen = new GreeterScreen(state);
        var pixels = new byte[width * height * 4];

        screen.Draw(pixels, width, height, width * 4, scale);

        var layout = GreeterLayout.Compute(width, height, scale);
        var field = layout.SecretField.Scaled(scale);
        var y = field.Y + field.H / 2;
        var centre = PixelAt(pixels, width * 4, field.X + field.W / 2, y);
        var outside = PixelAt(pixels, width * 4, field.X - 8 * scale, y);
        Assert.Equal(Background.ColourAt(y, height), outside);
        Assert.NotEqual(outside, centre);
    }

    [Theory]
    [InlineData(800, 600, 1)]
    [InlineData(1440, 900, 2)]
    public void Hover_PresentsTheWholeHighlightImmediately(int logicalWidth, int logicalHeight, int scale)
    {
        var width = logicalWidth * scale;
        var height = logicalHeight * scale;
        var stride = width * 4;
        var scene = new Scene { OutputSize = (logicalWidth, logicalHeight), Scale = scale };
        scene.Overlay = new GreeterScreen(new GreeterState("guest"), milliseconds: () => 0, pointer: () => scene.Cursor);
        var layout = GreeterLayout.Compute(width, height, scale);
        var first = layout.KeyBounds(0);
        var composite = new byte[stride * height];
        var presented = new byte[composite.Length];
        scene.Render(presented, width, height, stride, frame: 0);
        var damage = new DamageRect[DamageTracker.Capacity];
        scene.TakeDamage(width, height, damage);

        // Sample the left side of the key, well outside the cursor's footprint.
        uint FirstKeyFill() => PixelAt(presented, stride, (first.X + 5) * scale, (first.Y + first.H / 2) * scale);
        var normal = FirstKeyFill();
        PresentMove(PointerOver(first));
        Assert.NotEqual(normal, FirstKeyFill());
        PresentMove(PointerOver(layout.KeyBounds(1)));
        Assert.Equal(normal, FirstKeyFill());
        PresentMove(PointerOver(layout.ModeSwitch));
        PresentMove((0, 0));
        Assert.Equal(0, scene.TakeDamage(width, height, damage));

        static (int X, int Y) PointerOver(Rect button) => (button.X + button.W - 8, button.Y + button.H / 2);

        void PresentMove((int X, int Y) pointer)
        {
            scene.Cursor = pointer;
            var count = scene.TakeDamage(width, height, damage);
            foreach (var region in damage.AsSpan(0, count))
            {
                scene.RenderRegion(composite, width, height, stride, frame: 1, region);
                Blitter.CopyToScanout(presented, width, height, stride, composite, region, allowStreamingStores: false);
            }

            scene.Render(composite, width, height, stride, frame: 1);
            Assert.True(composite.AsSpan().SequenceEqual(presented), $"Only part of the frame updated when the pointer moved to {pointer}.");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Draw_PasswordFieldHasNoSeparateTopStripe(int scale)
    {
        var width = 800 * scale;
        var height = 600 * scale;
        var stride = width * 4;
        var wallpaper = new IconImage([0xFF202020], 1, 1);
        var screen = new GreeterScreen(new GreeterState("guest"), wallpaper);
        var pixels = new byte[stride * height];
        screen.Draw(pixels, width, height, stride, scale);

        var field = GreeterLayout.Compute(width, height, scale).SecretField.Scaled(scale);
        var x = field.X + field.W / 2;
        var first = (int)(PixelAt(pixels, stride, x, field.Y) & 0xFF);
        var below = (int)(PixelAt(pixels, stride, x, field.Y + scale) & 0xFF);
        var backdrop = (int)(PixelAt(pixels, stride, x, field.Y - 1) & 0xFF);
        Assert.True(first > backdrop);
        Assert.InRange(first - below, 0, 2);
    }

    [Fact]
    public void Draw_CaretBlinksAndRestartsAfterTyping()
    {
        const int width = 800, height = 600, stride = width * 4;
        const uint caretColour = 0xFFE9ECF1;
        var state = new GreeterState("guest");
        state.ToggleMode();
        long milliseconds = 0;
        var screen = new GreeterScreen(state, milliseconds: () => milliseconds);
        state.Dirty = screen.RestartCaretBlink;
        var pixels = new byte[stride * height];
        var field = GreeterLayout.Compute(width, height, 1, keypad: false).SecretField;

        uint AtCaret()
        {
            screen.Draw(pixels, width, height, stride, 1);
            return PixelAt(pixels, stride, field.X + 14, field.Y + field.H / 2);
        }

        Assert.Equal(caretColour, AtCaret());
        milliseconds += GreeterScreen.CaretBlinkMilliseconds;
        Assert.NotEqual(caretColour, AtCaret());
        milliseconds += GreeterScreen.CaretBlinkMilliseconds;
        Assert.Equal(caretColour, AtCaret());
        milliseconds += GreeterScreen.CaretBlinkMilliseconds;
        Assert.NotEqual(caretColour, AtCaret());
        Assert.True(state.Type('1'));
        Assert.True(state.Backspace());
        Assert.Equal(caretColour, AtCaret());
    }

    private static uint PixelAt(byte[] buffer, int stride, int x, int y) =>
        BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan((y * stride) + (x * 4)));

    [Fact]
    public void Draw_BlursWallpaperAndLetsItShowThroughThePasswordField()
    {
        const int width = 800, height = 600, stride = width * 4;
        var state = new GreeterState("guest");
        var screen = new GreeterScreen(state, new IconImage([0xFF1020C0, 0xFFC04020], 2, 1));
        var pixels = new byte[stride * height];
        screen.Draw(pixels, width, height, stride, 1);

        var backgroundLeft = PixelAt(pixels, stride, 10, 10);
        var backgroundRight = PixelAt(pixels, stride, width - 10, 10);
        Assert.NotEqual(backgroundLeft, backgroundRight);
        Assert.NotEqual(0xFF1020C0u, backgroundLeft);
        Assert.NotEqual(0xFFC04020u, backgroundRight);

        var field = GreeterLayout.Compute(width, height, 1).SecretField;
        var glassLeft = PixelAt(pixels, stride, field.X + 140, field.Y + 7);
        var glassRight = PixelAt(pixels, stride, field.X + field.W - 20, field.Y + 7);
        Assert.NotEqual(glassLeft, glassRight);
        Assert.True((glassLeft & 0xFF) > (backgroundLeft & 0xFF));
    }
}

/// <summary>The form's own rules: validation, field clearing and echo.</summary>
public class GreeterStateTests
{
    private static GreeterState State() => new();

    [Fact]
    public void Submit_WithoutAUsernameShowsAnErrorAndDoesNotStart()
    {
        var state = State();

        Assert.False(state.TrySubmit(out _, out _, out _));
        Assert.Contains("username", state.Snapshot().Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(state.Snapshot().Busy);
    }

    [Fact]
    public void Prompt_EchoFollowsTheAuthMessageType()
    {
        var state = State();

        state.SetPrompt("PIN or password", secretPrompt: true);
        Assert.True(state.Snapshot().SecretPrompt);
        Assert.True(state.Snapshot().AwaitingInput);

        state.ResponseSent();
        state.SetPrompt("Verification code", secretPrompt: false);
        Assert.False(state.Snapshot().SecretPrompt);
    }

    [Fact]
    public void Submit_FlagsAnAnswerToAnOpenPrompt()
    {
        var state = State();
        state.SetPrompt("PIN or password", secretPrompt: true);
        state.Type('1');

        Assert.True(state.TrySubmit(out _, out var secret, out var answersPrompt));
        Assert.Equal("1", secret);
        Assert.True(answersPrompt);
    }

    [Fact]
    public void PinIsNumericAndSwitchingToPasswordClearsIt()
    {
        var state = new GreeterState("michael");
        Assert.Equal(GreeterMode.Pin, state.Snapshot().Mode);
        Assert.False(state.Type('p'));
        Assert.True(state.Type('0'));
        Assert.False(state.TrySubmit(out _, out _, out _));

        state.ToggleMode();
        Assert.Empty(state.Snapshot().Secret);
        Assert.False(state.Snapshot().HasKeypad);
        Assert.True(state.Type('p'));
        Assert.True(state.TrySubmit(out _, out var secret, out _));
        Assert.Equal("p", secret);
    }

    [Fact]
    public void FollowUpPromptAcceptsTextEvenInPinMode()
    {
        var state = new GreeterState("michael");
        state.SetPrompt("Verification code", secretPrompt: false);
        Assert.False(state.Snapshot().HasKeypad);
        Assert.True(state.Type('a'));
        Assert.True(state.TrySubmit(out _, out var response, out var answersPrompt));
        Assert.True(answersPrompt);
        Assert.Equal("a", response);
    }

    [Fact]
    public void AuthFailure_ClearsTheSecretAndKeepsTheUsername()
    {
        var state = State();
        foreach (var character in "michael")
        {
            state.Type(character);
        }

        state.SwitchFocus();
        foreach (var character in "1234")
        {
            state.Type(character);
        }

        Assert.True(state.TrySubmit(out var username, out var secret, out var answersPrompt));
        Assert.False(answersPrompt);
        Assert.Equal("michael", username);
        Assert.Equal("1234", secret);
        Assert.Empty(state.Snapshot().Secret);

        state.Fail(GreeterConversation.RejectedCredential);

        var snapshot = state.Snapshot();
        Assert.Equal("michael", snapshot.Username);
        Assert.Empty(snapshot.Secret);
        Assert.False(snapshot.Busy);
        Assert.True(snapshot.MessageIsError);
    }
}

/// <summary>The US layout Atomic's keymap already uses, now feeding the login form.</summary>
public class GreeterKeyTests
{
    [Fact]
    public void Map_TranslatesLettersDigitsAndEditingKeys()
    {
        Assert.Equal(new GreeterKey(GreeterKeyAction.Character, 'a'), GreeterKeys.Map(30, shift: false));
        Assert.Equal(new GreeterKey(GreeterKeyAction.Character, 'A'), GreeterKeys.Map(30, shift: true));
        Assert.Equal(new GreeterKey(GreeterKeyAction.Character, '!'), GreeterKeys.Map(2, shift: true));
        Assert.Equal(new GreeterKey(GreeterKeyAction.Character, '7'), GreeterKeys.Map(8, shift: false));
        Assert.Equal(new GreeterKey(GreeterKeyAction.Enter), GreeterKeys.Map(28, shift: false));
        Assert.Equal(new GreeterKey(GreeterKeyAction.Enter), GreeterKeys.Map(96, shift: false));
        Assert.Equal(new GreeterKey(GreeterKeyAction.Escape), GreeterKeys.Map(1, shift: false));
        Assert.Equal(new GreeterKey(GreeterKeyAction.Backspace), GreeterKeys.Map(14, shift: false));
        Assert.Equal(new GreeterKey(GreeterKeyAction.Tab), GreeterKeys.Map(15, shift: false));
        Assert.Equal(GreeterKeyAction.None, GreeterKeys.Map(125, shift: false).Action);
    }
}
/// <summary>
/// The controller is the only place where the pure conversation, the form and
/// the socket meet. These tests script greetd's side of the stream, so the
/// JSON actually written — create_session, the answer, start_session,
/// cancel_session — is asserted end to end, without a real greetd.
/// </summary>
public class GreeterControllerTests
{
    [Fact]
    public void ControlAltEscapeRequestsTheTextGreeter()
    {
        var state = new GreeterState("guest");
        using var stream = new MemoryStream();
        var quit = false;
        using var controller = new GreeterController(state, stream, transport: null, () => quit = true);

        controller.Key(InputConstants.KeyEsc, InputConstants.KeyPressed);
        Assert.False(quit);
        controller.Key(InputConstants.KeyLeftCtrl, InputConstants.KeyPressed);
        controller.Key(InputConstants.KeyRightAlt, InputConstants.KeyPressed);
        controller.Key(InputConstants.KeyEsc, InputConstants.KeyPressed);

        Assert.True(quit);
        Assert.Equal(2, controller.ExitCode);
        Assert.Empty(stream.ToArray());
    }

    [Fact]
    public void Success_AuthenticatesAndStartsOnlyAtomic()
    {
        var state = State();
        var server = new ScriptedDuplex(
            Prompt("secret", "PIN or password"),
            "{\"type\":\"success\"}",
            "{\"type\":\"success\"}"); // the start_session reply
        using var quit = new ManualResetEventSlim();
        using var controller = new GreeterController(state, server, transport: null, quit.Set);

        controller.Start();
        SignIn(controller, "michael", "1234");

        Assert.True(quit.Wait(TimeSpan.FromSeconds(5)), "the greeter did not hand the session over");
        Assert.Equal(0, controller.ExitCode);

        var requests = server.Requests();
        Assert.Equal(3, requests.Length);
        Assert.Equal("create_session", StringField(requests[0], "type"));
        Assert.Equal("michael", StringField(requests[0], "username"));
        Assert.Equal("post_auth_message_response", StringField(requests[1], "type"));
        Assert.Equal("1234", StringField(requests[1], "response"));
        Assert.Equal("start_session", StringField(requests[2], "type"));
        Assert.Equal(["/usr/local/bin/atomic-session"], StringArrayField(requests[2], "cmd"));
        Assert.Equal(
            ["XDG_SESSION_TYPE=wayland", "XDG_SESSION_DESKTOP=atomic", "XDG_CURRENT_DESKTOP=ATOMIC", "ATOMIC_VAULT_PASSPHRASE=1234"],
            StringArrayField(requests[2], "env"));
    }

    [Theory]
    [InlineData(800, 600, 1)]
    [InlineData(1920, 1080, 2)]
    public void MouseKeypadEditsAndSubmitsThePinAtOutputScale(int width, int height, int scale)
    {
        var state = new GreeterState("michael");
        var server = new ScriptedDuplex(
            Prompt("secret", "PIN or password"),
            "{\"type\":\"success\"}",
            "{\"type\":\"success\"}");
        using var quit = new ManualResetEventSlim();
        using var controller = new GreeterController(state, server, transport: null, quit.Set);
        var scene = new Scene { Scale = scale, OutputSize = (width, height) };
        var input = new InputRouter(scene, new SeatState(), quit.Set, greeterKey: controller.Key,
            greeterClick: (x, y) => controller.Click(x, y, width, height));
        var layout = GreeterLayout.Compute(width * scale, height * scale, scale);

        controller.Start();
        foreach (var key in "0125<3>")
        {
            var bounds = layout.KeyBounds(GreeterLayout.Keypad.IndexOf(key));
            var (x, y) = input.Cursor;
            input.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX,
                (bounds.X + bounds.W / 2 - x) * scale));
            input.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeY,
                (bounds.Y + bounds.H / 2 - y) * scale));
            input.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.ButtonLeft, InputConstants.KeyPressed));
            input.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.ButtonLeft, InputConstants.KeyReleased));
        }

        Assert.True(quit.Wait(TimeSpan.FromSeconds(5)));
        var requests = server.Requests();
        Assert.Equal("0123", StringField(requests[1], "response"));
        Assert.Equal("start_session", StringField(requests[2], "type"));
    }

    [Fact]
    public void InfoMessage_IsAcknowledgedWithoutAResponseField()
    {
        var state = State();
        var server = new ScriptedDuplex(
            Prompt("info", "PIN lockout expires in 5 minutes"),
            Prompt("secret", "PIN or password"),
            "{\"type\":\"success\"}",
            "{\"type\":\"success\"}");
        using var quit = new ManualResetEventSlim();
        using var controller = new GreeterController(state, server, transport: null, quit.Set);

        controller.Start();
        SignIn(controller, "michael", "1234");

        Assert.True(quit.Wait(TimeSpan.FromSeconds(5)));

        var requests = server.Requests();
        Assert.Equal(4, requests.Length);
        Assert.Equal("create_session", StringField(requests[0], "type"));
        Assert.Equal("post_auth_message_response", StringField(requests[1], "type"));

        // greetd rejects Some("") for an informative message: the field must
        // be absent, not empty.
        Assert.False(HasField(requests[1], "response"));
        Assert.Equal("post_auth_message_response", StringField(requests[2], "type"));
        Assert.Equal("1234", StringField(requests[2], "response"));
        Assert.Equal("start_session", StringField(requests[3], "type"));
    }

    [Fact]
    public void AuthError_CancelsTheConfiguredSessionBeforeTheRetry()
    {
        var state = State();
        var server = new ScriptedDuplex(
            Prompt("secret", "PIN or password"),
            "{\"type\":\"error\",\"error_type\":\"auth_error\",\"description\":\"\"}",
            "{\"type\":\"success\"}", // the cancel_session reply
            Prompt("secret", "PIN or password"),
            "{\"type\":\"success\"}",
            "{\"type\":\"success\"}"); // the start_session reply
        using var quit = new ManualResetEventSlim();
        using var controller = new GreeterController(state, server, transport: null, quit.Set);

        controller.Start();
        SignIn(controller, "michael", "0000");
        WaitUntil(() => state.Snapshot().Message == GreeterConversation.RejectedCredential);

        // The username survives the rejection; the secret does not; focus is
        // already on the secret field so the retry is just type and Enter.
        Assert.False(state.Snapshot().Busy);
        Assert.Equal("michael", state.Snapshot().Username);
        Assert.Empty(state.Snapshot().Secret);
        Type(controller, "1234");
        controller.Key(InputConstants.KeyEnter, InputConstants.KeyPressed);

        Assert.True(quit.Wait(TimeSpan.FromSeconds(5)), "the retry did not hand the session over");

        var requests = server.Requests();
        Assert.Equal(6, requests.Length);
        Assert.Equal("cancel_session", StringField(requests[2], "type"));
        Assert.Equal(2, requests.Count(request => StringField(request, "type") == "create_session"));
        Assert.Equal("create_session", StringField(requests[3], "type"));
        Assert.Equal("1234", StringField(requests[4], "response"));
        Assert.Equal("start_session", StringField(requests[5], "type"));
    }

    [Fact]
    public void Escape_OnAnOpenPromptSendsCancelSessionAndReopensTheForm()
    {
        var state = State();
        var server = new ScriptedDuplex(
            Prompt("secret", "PIN or password"),
            Prompt("visible", "Verification code"),
            "{\"type\":\"success\"}"); // the cancel_session reply
        using var controller = new GreeterController(state, server, transport: null, () => { });

        controller.Start();
        SignIn(controller, "michael", "1234");
        WaitUntil(() => state.Snapshot().AwaitingInput);
        controller.Key(InputConstants.KeyEsc, InputConstants.KeyPressed);
        WaitUntil(() => state.Snapshot().Message == "Sign-in cancelled.");

        var requests = server.Requests();
        Assert.Equal(3, requests.Length);
        Assert.Equal("create_session", StringField(requests[0], "type"));
        Assert.Equal("post_auth_message_response", StringField(requests[1], "type"));
        Assert.Equal("cancel_session", StringField(requests[2], "type"));
        Assert.False(state.Snapshot().Busy);
    }

    [Fact]
    public void Cancel_ThenANewSignInIsAlignedAndStarts()
    {
        var state = State();
        var server = new ScriptedDuplex(
            Prompt("secret", "PIN or password"),
            Prompt("visible", "Verification code"),
            "{\"type\":\"success\"}", // the cancel_session reply
            Prompt("secret", "PIN or password"),
            "{\"type\":\"success\"}",
            "{\"type\":\"success\"}"); // the start_session reply
        using var quit = new ManualResetEventSlim();
        using var controller = new GreeterController(state, server, transport: null, quit.Set);

        controller.Start();
        SignIn(controller, "michael", "1234");
        WaitUntil(() => state.Snapshot().AwaitingInput);
        controller.Key(InputConstants.KeyEsc, InputConstants.KeyPressed);
        WaitUntil(() => state.Snapshot().Message == "Sign-in cancelled.");

        // The username survived the cancel, focus is the secret field.
        Type(controller, "5678");
        controller.Key(InputConstants.KeyEnter, InputConstants.KeyPressed);
        Assert.True(quit.Wait(TimeSpan.FromSeconds(5)), "the post-cancel sign-in did not hand the session over");

        var requests = server.Requests();
        Assert.Equal(6, requests.Length);
        Assert.Equal("cancel_session", StringField(requests[2], "type"));
        Assert.Equal("create_session", StringField(requests[3], "type"));
        Assert.Equal("5678", StringField(requests[4], "response"));
        Assert.Equal("start_session", StringField(requests[5], "type"));
    }

    [Fact]
    public void StartSessionError_ReopensTheFormAndTheRetrySucceeds()
    {
        var state = State();
        var server = new ScriptedDuplex(
            Prompt("secret", "PIN or password"),
            "{\"type\":\"success\"}",
            "{\"type\":\"error\",\"error_type\":\"error\",\"description\":\"session is not ready\"}",
            "{\"type\":\"success\"}", // the cancel_session reply
            Prompt("secret", "PIN or password"),
            "{\"type\":\"success\"}",
            "{\"type\":\"success\"}"); // the second start_session reply
        using var quit = new ManualResetEventSlim();
        using var controller = new GreeterController(state, server, transport: null, quit.Set);

        controller.Start();
        SignIn(controller, "michael", "1234");

        // Wait for the cancel's reply to have been consumed, not just for the
        // error line: the retry below depends on the stream being aligned.
        WaitUntil(() => server.Requests().Length == 4);
        Assert.False(quit.Wait(TimeSpan.FromMilliseconds(100)), "a failed start_session must not end the greeter");
        Assert.False(state.Snapshot().Busy);
        Assert.Contains("session is not ready", state.Snapshot().Message, StringComparison.Ordinal);

        // Ready leaked before this fix; the next Attempt then threw on the
        // driver thread and killed the greeter. It must simply start over.
        Type(controller, "5678");
        controller.Key(InputConstants.KeyEnter, InputConstants.KeyPressed);
        Assert.True(quit.Wait(TimeSpan.FromSeconds(5)), "the retry after a failed start_session did not start");

        var requests = server.Requests();
        Assert.Equal(7, requests.Length);
        Assert.Equal("start_session", StringField(requests[2], "type"));
        Assert.Equal("cancel_session", StringField(requests[3], "type"));
        Assert.Equal("create_session", StringField(requests[4], "type"));
        Assert.Equal("5678", StringField(requests[5], "response"));
        Assert.Equal("start_session", StringField(requests[6], "type"));
    }

    [Fact]
    public void Dispose_WithoutStartDoesNotThrow()
    {
        var state = State();
        using var controller = new GreeterController(state, new ScriptedDuplex(), transport: null, () => { });

        controller.Dispose();
    }

    private static GreeterState State() => new();

    private static string Prompt(string type, string text) =>
        $"{{\"type\":\"auth_message\",\"auth_message_type\":\"{type}\",\"auth_message\":\"{text}\"}}";

    private static void SignIn(GreeterController controller, string username, string secret)
    {
        Type(controller, username);
        controller.Key(InputConstants.KeyTab, InputConstants.KeyPressed);
        Type(controller, secret);
        controller.Key(InputConstants.KeyEnter, InputConstants.KeyPressed);
    }

    private static void Type(GreeterController controller, string text)
    {
        foreach (var character in text)
        {
            controller.Key(KeyCode(character), InputConstants.KeyPressed);
        }
    }

    private static ushort KeyCode(char character) => character switch
    {
        'a' => 30,
        'b' => 48,
        'c' => 46,
        'd' => 32,
        'e' => 18,
        'f' => 33,
        'g' => 34,
        'h' => 35,
        'i' => 23,
        'j' => 36,
        'k' => 37,
        'l' => 38,
        'm' => 50,
        'n' => 49,
        'o' => 24,
        'p' => 25,
        'q' => 16,
        'r' => 19,
        's' => 31,
        't' => 20,
        'u' => 22,
        'v' => 47,
        'w' => 17,
        'x' => 45,
        'y' => 21,
        'z' => 44,
        '0' => 11,
        '1' => 2,
        '2' => 3,
        '3' => 4,
        '4' => 5,
        '5' => 6,
        '6' => 7,
        '7' => 8,
        '8' => 9,
        '9' => 10,
        _ => throw new ArgumentOutOfRangeException(nameof(character), character, "test key map is missing a character"),
    };

    private static void WaitUntil(Func<bool> condition, int milliseconds = 5000)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("the greeter did not reach the expected state");
            }

            Thread.Sleep(5);
        }
    }

    private static string? StringField(string json, string name)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool HasField(string json, string name)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(name, out _);
    }

    private static string[] StringArrayField(string json, string name)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Select(item => item.GetString() ?? string.Empty)]
            : [];
    }

    /// <summary>
    /// greetd's side of the stream: scripted messages to read, captured frames
    /// to inspect. It is a Stream so the controller's real framing runs.
    /// </summary>
    private sealed class ScriptedDuplex : Stream
    {
        private readonly MemoryStream _inbound = new();
        private readonly MemoryStream _outbound = new();
        private readonly object _outboundGate = new();

        internal ScriptedDuplex(params string[] serverMessages)
        {
            foreach (var message in serverMessages)
            {
                var frame = GreeterFraming.Encode(message);
                _inbound.Write(frame, 0, frame.Length);
            }

            _inbound.Position = 0;
        }

        internal string[] Requests()
        {
            lock (_outboundGate)
            {
                var reader = new GreeterFrameReader(new MemoryStream(_outbound.ToArray()));
                var requests = new List<string>();
                try
                {
                    while (true)
                    {
                        requests.Add(reader.Read());
                    }
                }
                catch (EndOfStreamException)
                {
                    // All complete frames were captured.
                }

                return [.. requests];
            }
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(Span<byte> buffer) => _inbound.Read(buffer);

        public override int Read(byte[] buffer, int offset, int count) => _inbound.Read(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_outboundGate)
            {
                _outbound.Write(buffer);
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_outboundGate)
            {
                _outbound.Write(buffer, offset, count);
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
