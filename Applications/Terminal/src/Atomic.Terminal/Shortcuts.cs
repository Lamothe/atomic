namespace Atomic.Terminal;

internal static class Shortcuts
{
    private sealed record Binding(string Action, string Title, string[] Keys);
    private static readonly (string Title, Binding[] Bindings)[] Groups =
    [
        ("Windows and Tabs",
        [
            new("new-tab", "New Tab", ["<Control><Shift>t"]),
            new("new-window", "New Window", ["<Control><Shift>n"]),
            new("close-tab", "Close Tab", ["<Control><Shift>w"]),
            new("close-window", "Close Window", ["<Control><Shift>q"]),
            new("reopen-tab", "Reopen Closed Tab", ["<Control><Shift><Alt>t"]),
            new("previous-tab", "Previous Tab", ["<Control>Page_Up"]),
            new("next-tab", "Next Tab", ["<Control>Page_Down"]),
            new("move-left", "Move Tab Left", ["<Control><Shift>Page_Up"]),
            new("move-right", "Move Tab Right", ["<Control><Shift>Page_Down"]),
            new("overview", "Tab Overview", ["<Control><Shift>o"]),
        ]),
        ("Terminal",
        [
            new("copy", "Copy", ["<Control><Shift>c"]),
            new("paste", "Paste", ["<Control><Shift>v"]),
            new("select-all", "Select All", ["<Control><Shift>a"]),
            new("find", "Find", ["<Control><Shift>f"]),
        ]),
        ("View and Menus",
        [
            new("zoom-in", "Zoom In", ["<Control>plus", "<Control>equal", "<Control>KP_Add"]),
            new("zoom-out", "Zoom Out", ["<Control>minus", "<Control>KP_Subtract"]),
            new("zoom-reset", "Original Size", ["<Control>0", "<Control>KP_0"]),
            new("fullscreen", "Toggle Full Screen", ["F11"]),
            new("main-menu", "Main Menu", ["F10"]),
            new("tab-menu", "Tab Menu", ["<Alt>comma"]),
            new("shortcuts", "Keyboard Shortcuts", ["<Control>question", "<Control><Shift>slash"]),
        ]),
    ];

    internal static void Install(Adw.Application app)
    {
        foreach (var binding in Groups.SelectMany(group => group.Bindings))
            app.SetAccelsForAction($"win.{binding.Action}", binding.Keys);
        for (var i = 1; i <= 10; i++)
            app.SetAccelsForAction($"win.tab-{i}", [$"<Alt>{i % 10}"]);
    }

    internal static void Show(Gtk.Widget parent)
    {
        var dialog = Adw.ShortcutsDialog.New();
        foreach (var (title, bindings) in Groups)
        {
            var section = Adw.ShortcutsSection.New(title);
            foreach (var binding in bindings)
                section.Add(Adw.ShortcutsItem.New(binding.Title, binding.Keys[0]));
            if (title == "Windows and Tabs")
                section.Add(Adw.ShortcutsItem.New("Go to Tab 1–10", "<Alt>1...<Alt>0"));
            if (title == "View and Menus")
                section.Add(Adw.ShortcutsItem.New("Terminal Context Menu", "<Shift>F10 Menu"));
            dialog.Add(section);
        }
        dialog.Present(parent);
    }
}
