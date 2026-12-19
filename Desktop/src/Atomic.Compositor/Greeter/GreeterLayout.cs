namespace Atomic.Desktop.Compositor.Greeter;

/// <summary>The centred login fields in logical pixels at the compositor's output scale.</summary>
internal readonly record struct GreeterLayout(
    Rect Title,
    Rect UsernameLabel,
    Rect UsernameField,
    Rect SecretField,
    Rect StatusLine,
    Rect Actions,
    Rect ModeSwitch)
{
    private const int FormWidth = 432;
    private const int Margin = 24;
    private const int ColumnGap = 84;
    private const int WideOutput = 1440;
    private const int TallOutput = 640;
    private const int TitleHeight = 52;
    private const int TitleGap = 12;
    private const int UsernameLabelHeight = 20;
    private const int LabelGap = 4;
    private const int UsernameHeight = 40;
    private const int FieldGap = 16;
    private const int FieldHeight = 52;
    private const int StatusGap = 8;
    private const int StatusHeight = 24;
    private const int ActionGap = 12;
    private const int KeyGap = 12;
    private const int MaxKeyHeight = 64;
    private const int MinKeyHeight = 32;
    private const int ModeGap = 22;
    private const int ModeWidth = 228;
    private const int ModeHeight = 44;
    internal const string Keypad = "123456789<0>";

    internal Rect KeyBounds(int index)
    {
        var column = index % 3;
        var row = index / 3;
        var columnGap = Math.Min(KeyGap, Actions.W / 12);
        var rowGap = Math.Min(KeyGap, Actions.H / 12);
        var gridWidth = Actions.W + columnGap;
        var gridHeight = Actions.H + rowGap;
        var left = column * gridWidth / 3;
        var top = row * gridHeight / 4;
        var right = (column + 1) * gridWidth / 3 - columnGap;
        var bottom = (row + 1) * gridHeight / 4 - rowGap;
        return new Rect(Actions.X + left, Actions.Y + top, right - left, bottom - top);
    }

    internal char KeyAt(int x, int y)
    {
        for (var index = 0; index < Keypad.Length; index++)
        {
            if (KeyBounds(index).Contains(x, y))
            {
                return Keypad[index];
            }
        }

        return '\0';
    }

    internal static GreeterLayout Compute(int physicalWidth, int physicalHeight, int scale, bool keypad = true)
    {
        scale = Math.Max(1, scale);
        var width = Math.Max(1, physicalWidth / scale);
        var height = Math.Max(1, physicalHeight / scale);
        var verticalMargin = Math.Min(Margin, height / 16);
        var availableHeight = height - 2 * verticalMargin;
        var columnWidth = Math.Min(FormWidth, Math.Max(1, width - 2 * Margin));
        var sideBySide = keypad && width >= WideOutput && height >= TallOutput;
        var fieldsHeight = TitleHeight + TitleGap + UsernameLabelHeight + LabelGap + UsernameHeight
            + FieldGap + FieldHeight + StatusGap + StatusHeight;
        var footerHeight = ModeGap + ModeHeight;
        var rows = keypad ? 4 : 1;
        var keypadGaps = (rows - 1) * KeyGap;
        var actionsSpace = sideBySide ? availableHeight : availableHeight - fieldsHeight - ActionGap - footerHeight;
        var actionHeight = Math.Clamp((actionsSpace - keypadGaps) / rows, MinKeyHeight, MaxKeyHeight);
        var actionsHeight = rows * actionHeight + keypadGaps;
        var columnHeight = fieldsHeight + footerHeight + (sideBySide ? 0 : ActionGap + actionsHeight);
        var formWidth = sideBySide ? 2 * columnWidth + ColumnGap : columnWidth;
        var x = (width - formWidth) / 2;
        var y = (height - columnHeight) / 2;

        var title = new Rect(x, y, columnWidth, TitleHeight);
        y += TitleHeight + TitleGap;
        var usernameLabel = new Rect(x, y, columnWidth, UsernameLabelHeight);
        y += UsernameLabelHeight + LabelGap;
        var username = new Rect(x, y, columnWidth, UsernameHeight);
        y += UsernameHeight + FieldGap;
        var secret = new Rect(x, y, columnWidth, FieldHeight);
        y += FieldHeight + StatusGap;
        var status = new Rect(x, y, columnWidth, StatusHeight);

        var actions = sideBySide
            ? new Rect(x + columnWidth + ColumnGap, (height - actionsHeight) / 2, columnWidth, actionsHeight)
            : new Rect(x, status.Y + status.H + ActionGap, columnWidth, actionsHeight);
        var switchWidth = Math.Min(ModeWidth, columnWidth);
        var switchAnchor = sideBySide ? status : actions;
        var modeSwitch = new Rect(x + (columnWidth - switchWidth) / 2,
            switchAnchor.Y + switchAnchor.H + ModeGap, switchWidth, ModeHeight);
        if (columnHeight <= availableHeight)
        {
            return new GreeterLayout(title, usernameLabel, username, secret, status, actions, modeSwitch);
        }

        // Keep all of the controls visible even on unusually short outputs.
        int FitY(int position) => verticalMargin + (position - title.Y) * availableHeight / columnHeight;
        Rect FitHeight(Rect rect) => rect with { Y = FitY(rect.Y), H = FitY(rect.Y + rect.H) - FitY(rect.Y) };

        return new GreeterLayout(FitHeight(title), FitHeight(usernameLabel), FitHeight(username),
            FitHeight(secret), FitHeight(status), FitHeight(actions), FitHeight(modeSwitch));
    }
}
