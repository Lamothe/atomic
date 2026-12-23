namespace Atomic.Desktop.Compositor;

internal readonly record struct SettingsPalette(uint Text, uint Secondary, uint Control, uint Hover,
    uint Selected, uint Accent, uint Track, uint Button)
{
    internal static SettingsPalette Glass { get; } = new(
        0xFFFFFFFF, 0xFFD4CED0, 0x16FFFFFF, 0x2DFFFFFF, 0x3897C9F4, 0xFF90BCE5, 0xFF84848B, 0x27FFFFFF);
    internal static SettingsPalette Dark { get; } = new(
        Chrome.PanelText, Chrome.PanelSecondaryText, Chrome.PanelControlBackground, 0xFF42424A,
        0xFF273B54, Chrome.AccentBlue, 0xFF54545D, 0xFF393B44);

    internal static void Fill(Span<byte> pixels, int width, int height, int stride, Rect bounds, int radius, uint colour, int scale)
    {
        if (colour >> 24 == 255)
        {
            Chrome.FillRoundedRect(pixels, width, height, stride, bounds, radius, colour, scale);
        }
        else
        {
            Chrome.BlendRoundedRect(pixels, stride, bounds, radius, colour, scale, DamageRect.For(width, height));
        }
    }
}
