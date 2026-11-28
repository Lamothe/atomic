namespace Atomic.Desktop.Compositor.Greeter;

/// <summary>The centred login fields in logical pixels at the compositor's output scale.</summary>
internal readonly record struct GreeterLayout(
    Rect Title,
    Rect UsernameLabel,
    Rect UsernameField,
    Rect SecretField,
    Rect StatusLine,
    Rect HintLine)
{
    private const int FormWidth = 340;
    private const int Margin = 24;
    private const int TitleHeight = 40;
    private const int UsernameLabelHeight = 18;
    private const int UsernameHeight = 34;
    private const int FieldHeight = 42;
    private const int StatusHeight = 22;
    private const int HintHeight = 18;
    private const int TitleGap = 8;
    private const int LabelGap = 4;
    private const int FieldGap = 10;
    private const int StatusGap = 8;
    private const int HintGap = 2;

    internal static GreeterLayout Compute(int physicalWidth, int physicalHeight, int scale)
    {
        scale = Math.Max(1, scale);
        var width = Math.Max(1, physicalWidth / scale);
        var height = Math.Max(1, physicalHeight / scale);
        var columnWidth = Math.Min(FormWidth, Math.Max(1, width - (2 * Margin)));
        var columnHeight = TitleHeight + TitleGap + UsernameLabelHeight + LabelGap + UsernameHeight
            + FieldGap + FieldHeight + StatusGap + StatusHeight + HintGap + HintHeight;
        var x = (width - columnWidth) / 2;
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
        y += StatusHeight + HintGap;

        return new GreeterLayout(title, usernameLabel, username, secret, status, new Rect(x, y, columnWidth, HintHeight));
    }
}
