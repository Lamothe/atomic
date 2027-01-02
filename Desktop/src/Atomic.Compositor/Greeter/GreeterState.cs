using System.Text;

namespace Atomic.Desktop.Compositor.Greeter;

/// <summary>Which field typing edits.</summary>
internal enum GreeterField
{
    Username,
    Secret,
}

internal enum GreeterMode
{
    Pin,
    Password,
}

/// <summary>One render's view of the form, taken atomically.</summary>
internal sealed record GreeterSnapshot(
    string Username,
    string Secret,
    string Prompt,
    string Message,
    bool MessageIsError,
    bool Busy,
    bool AwaitingInput,
    bool SecretPrompt,
    GreeterField Focus,
    GreeterMode Mode = GreeterMode.Pin)
{
    internal bool HasKeypad => Mode == GreeterMode.Pin && !AwaitingInput;
}

/// <summary>
/// The login form's state: what is typed, which field has focus, the current
/// prompt and error text. Input threads and the greetd
/// driver both mutate it, the render loop only snapshots it, so every
/// transition happens under one lock and the renderer never sees a half-typed
/// password.
/// </summary>
internal sealed class GreeterState
{
    internal const int MaxUsernameLength = 32;

    internal const int MaxSecretLength = 128;
    internal const int MinPinLength = 4;
    internal const int MaxPinLength = 12;

    private readonly object _gate = new();
    private readonly StringBuilder _secret = new();
    private string _username = string.Empty;
    private string _prompt = string.Empty;
    private string _message = string.Empty;
    private bool _messageIsError;
    private bool _busy;
    private bool _awaitingInput;
    private bool _secretPrompt = true;
    private GreeterMode _mode;
    private readonly bool _fixedUser;
    private GreeterField _focus = GreeterField.Username;

    internal GreeterState(string? defaultUsername = null, bool fixedUser = false, GreeterMode mode = GreeterMode.Pin)
    {
        _fixedUser = fixedUser;
        _mode = mode;
        // Open on the credential field when the account is known. Tab reaches
        // the username, and Esc clears it so another account can sign in.
        if (defaultUsername is not null && GreeterUser.IsValidName(defaultUsername))
        {
            _username = defaultUsername;
            _focus = GreeterField.Secret;
        }
    }

    /// <summary>Called after every visible change; the render loop wakes on it.</summary>
    internal Action? Dirty { get; set; }

    internal bool CanEdit
    {
        get
        {
            lock (_gate)
            {
                return !_busy || _awaitingInput;
            }
        }
    }

    /// <summary>Appends one character to the focused field. False when nothing changed.</summary>
    internal bool Type(char character, bool fromKeypad = false)
    {
        var changed = false;
        lock (_gate)
        {
            // While greetd is checking an answer the form is locked; it opens
            // again only when a new prompt needs an answer.
            if ((_busy && !_awaitingInput) || char.IsControl(character))
            {
                return false;
            }

            if (fromKeypad && (_busy || _mode != GreeterMode.Pin))
            {
                return false;
            }

            if (!fromKeypad && _focus == GreeterField.Username)
            {
                if (_busy || _username.Length >= MaxUsernameLength || character is ' ' or ':' or '/')
                {
                    return false;
                }

                _username += character;
                changed = true;
            }
            else
            {
                var pin = !_awaitingInput && _mode == GreeterMode.Pin;
                if (_secret.Length >= (pin ? MaxPinLength : MaxSecretLength)
                    || (pin && !char.IsAsciiDigit(character)))
                {
                    return false;
                }

                _focus = GreeterField.Secret;
                _secret.Append(character);
                changed = true;
            }
        }

        if (changed)
        {
            Dirty?.Invoke();
        }

        return changed;
    }

    /// <summary>Removes the last character of the focused field.</summary>
    internal bool Backspace(bool fromKeypad = false)
    {
        var changed = false;
        lock (_gate)
        {
            if (_busy && !_awaitingInput)
            {
                return false;
            }

            if (fromKeypad && (_busy || _mode != GreeterMode.Pin))
            {
                return false;
            }

            if (!fromKeypad && _focus == GreeterField.Username)
            {
                if (_username.Length > 0)
                {
                    _username = _username[..^1];
                    changed = true;
                }
            }
            else if (_secret.Length > 0)
            {
                _focus = GreeterField.Secret;
                _secret.Length--;
                changed = true;
            }
        }

        if (changed)
        {
            Dirty?.Invoke();
        }

        return changed;
    }

    /// <summary>Esc's first job: empty the field being typed in.</summary>
    internal bool ClearFocused()
    {
        var changed = false;
        lock (_gate)
        {
            if (_busy && !_awaitingInput)
            {
                return false;
            }

            if (_focus == GreeterField.Username)
            {
                if (_username.Length > 0)
                {
                    _username = string.Empty;
                    changed = true;
                }
            }
            else if (_secret.Length > 0)
            {
                _secret.Clear();
                changed = true;
            }
        }

        if (changed)
        {
            Dirty?.Invoke();
        }

        return changed;
    }

    internal void ToggleMode()
    {
        lock (_gate)
        {
            if (_busy)
            {
                return;
            }

            _mode = _mode == GreeterMode.Pin ? GreeterMode.Password : GreeterMode.Pin;
            _focus = _username.Length == 0 ? GreeterField.Username : GreeterField.Secret;
            _secret.Clear();
            _message = string.Empty;
            _messageIsError = false;
        }

        Dirty?.Invoke();
    }

    internal void Focus(GreeterField field)
    {
        lock (_gate)
        {
            if (_busy || _focus == field || (_fixedUser && field == GreeterField.Username))
            {
                return;
            }

            _focus = field;
        }

        Dirty?.Invoke();
    }

    /// <summary>Tab: username or secret, never while an answer is in flight.</summary>
    internal bool SwitchFocus()
    {
        lock (_gate)
        {
            if (_busy || _fixedUser)
            {
                return false;
            }

            _focus = _focus == GreeterField.Username ? GreeterField.Secret : GreeterField.Username;
        }

        Dirty?.Invoke();
        return true;
    }

    /// <summary>
    /// Enter. For a fresh attempt this validates the form and clears the
    /// secret; while a prompt is open it answers that prompt. False means
    /// "nothing to submit" (busy, or a validation message was shown).
    /// </summary>
    internal bool TrySubmit(out string username, out string secret, out bool answersPrompt)
    {
        username = string.Empty;
        secret = string.Empty;
        answersPrompt = false;
        var accepted = false;
        var changed = false;
        lock (_gate)
        {
            if (_busy && !_awaitingInput)
            {
                return false;
            }

            answersPrompt = _busy && _awaitingInput;
            if (!_busy && _username.Length == 0)
            {
                _message = "Enter your username.";
                _messageIsError = true;
                _focus = GreeterField.Username;
                changed = true;
            }
            else if (!_busy && _mode == GreeterMode.Pin && _secret.Length < MinPinLength)
            {
                _message = $"Enter a {MinPinLength}–{MaxPinLength} digit PIN.";
                _messageIsError = true;
                _focus = GreeterField.Secret;
                changed = true;
            }
            else
            {
                username = _username;
                secret = _secret.ToString();
                _secret.Clear();
                _busy = true;
                _awaitingInput = false;
                _prompt = string.Empty;
                _secretPrompt = true;
                _message = string.Empty;
                _messageIsError = false;
                _focus = GreeterField.Secret;
                accepted = true;
                changed = true;
            }
        }

        if (changed)
        {
            Dirty?.Invoke();
        }

        return accepted;
    }

    /// <summary>Whether Esc should abandon the attempt rather than clear the field.</summary>
    internal bool CancelPending
    {
        get
        {
            lock (_gate)
            {
                return _busy && _awaitingInput && _secret.Length == 0;
            }
        }
    }

    /// <summary>greetd asked a question; the field is editable again.</summary>
    internal void SetPrompt(string prompt, bool secretPrompt)
    {
        lock (_gate)
        {
            _busy = true;
            _awaitingInput = true;
            _prompt = prompt.Length > 0 ? prompt : secretPrompt ? "Password" : "Response";
            _secretPrompt = secretPrompt;
            _message = string.Empty;
            _messageIsError = false;
            _focus = GreeterField.Secret;
            _secret.Clear();
        }

        Dirty?.Invoke();
    }

    /// <summary>An informational auth message: show it, keep waiting.</summary>
    internal void SetStatus(string message)
    {
        lock (_gate)
        {
            _message = message;
            _messageIsError = false;
        }

        Dirty?.Invoke();
    }

    /// <summary>The answer was posted; the form waits for greetd's verdict.</summary>
    internal void ResponseSent()
    {
        lock (_gate)
        {
            _awaitingInput = false;
            _prompt = string.Empty;
            _secretPrompt = true;
        }

        Dirty?.Invoke();
    }

    /// <summary>A failed attempt: reopen the form with the reason on the error line.</summary>
    internal void Fail(string message)
    {
        lock (_gate)
        {
            _busy = false;
            _awaitingInput = false;
            _prompt = string.Empty;
            _secretPrompt = true;
            _message = message;
            _messageIsError = true;
            _focus = GreeterField.Secret;
            _secret.Clear();
        }

        Dirty?.Invoke();
    }

    /// <summary>Esc abandoned an in-flight attempt; the form is editable again.</summary>
    internal void Cancel()
    {
        lock (_gate)
        {
            _busy = false;
            _awaitingInput = false;
            _prompt = string.Empty;
            _secretPrompt = true;
            _message = "Sign-in cancelled.";
            _messageIsError = false;
            _secret.Clear();
        }

        Dirty?.Invoke();
    }

    /// <summary>greetd accepted the login and ATOMIC is about to start.</summary>
    internal void Starting()
    {
        lock (_gate)
        {
            _busy = true;
            _awaitingInput = false;
            _prompt = string.Empty;
            _secretPrompt = true;
            _message = "Starting ATOMIC…";
            _messageIsError = false;
        }

        Dirty?.Invoke();
    }

    internal void ResetAfterUnlock()
    {
        lock (_gate)
        {
            _busy = false;
            _awaitingInput = false;
            _message = string.Empty;
            _messageIsError = false;
            _secret.Clear();
        }
    }

    /// <summary>A consistent view for one frame.</summary>
    internal GreeterSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new GreeterSnapshot(
                _username,
                _secret.ToString(),
                _prompt,
                _message,
                _messageIsError,
                _busy,
                _awaitingInput,
                _secretPrompt,
                _focus,
                _mode);
        }
    }
}
