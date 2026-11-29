namespace Atomic.Desktop.Compositor.Tests;

public sealed class SystemActionsTests
{
    [Theory]
    [InlineData("Log Out?", "_Log Out", "logout")]
    [InlineData("Restart?", "_Restart", "reboot")]
    [InlineData("Shut Down?", "_Shut Down", "poweroff")]
    public void SessionAction_OnlyRunsAfterConfirmation(string heading, string label, string expected)
    {
        var approved = false;
        var calls = new List<string>();
        var prompts = new List<(string Heading, string Label)>();
        var actions = new SystemActions(() => calls.Add("logout"), confirm: (title, _, button) =>
        {
            prompts.Add((title, button));
            return Task.FromResult(approved);
        }, powerCommand: calls.Add);
        Action request = expected switch
        {
            "logout" => actions.LogOut,
            "reboot" => actions.Restart,
            _ => actions.ShutDown,
        };

        request();
        Assert.Empty(calls);
        approved = true;
        request();

        Assert.Equal([(heading, label), (heading, label)], prompts);
        Assert.Equal([expected], calls);
    }
}
