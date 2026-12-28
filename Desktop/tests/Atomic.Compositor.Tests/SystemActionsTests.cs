using Atomic.Desktop.Input;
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

    [Fact]
    public void SessionAction_WithShellPresenter_OpensTheCompositorDialogAndRunsOnlyOnConfirm()
    {
        var calls = new List<string>();
        var shell = new Shell(new SystemActions(() => calls.Add("logout"), powerCommand: calls.Add));

        shell.RunDashboardPowerAction(1); // Restart

        Assert.Empty(calls);
        Assert.True(shell.ConfirmDialog.IsOpen);
        Assert.Equal("Restart?", shell.ConfirmDialog.Heading);
        Assert.Equal("Restart", shell.ConfirmDialog.ConfirmLabel);

        var panel = shell.ConfirmDialog.PanelRect(1920, 1080);
        var confirm = ShellConfirmDialog.ConfirmButton(panel);
        shell.ConfirmDialog.Press(1920, 1080, confirm.X + confirm.W / 2, confirm.Y + confirm.H / 2);

        CompositorSessionTests.WaitFor(() => calls.Count, count => count == 1);
        Assert.Equal(["reboot"], calls);
        Assert.False(shell.ConfirmDialog.IsOpen);
    }

    [Fact]
    public void SessionAction_EscCancelsTheCompositorDialog()
    {
        var calls = new List<string>();
        var shell = new Shell(new SystemActions(() => calls.Add("logout"), powerCommand: calls.Add));

        shell.RunDashboardPowerAction(0); // Log Out
        Assert.True(shell.ConfirmDialog.IsOpen);
        shell.ConfirmDialog.HandleKey(InputConstants.KeyEsc, altDown: false);

        Assert.False(shell.ConfirmDialog.IsOpen);
        Assert.Empty(calls);

        // The cancelled ask releases the serialisation guard: a fresh ask opens.
        CompositorSessionTests.WaitFor(() =>
        {
            if (!shell.ConfirmDialog.IsOpen)
            {
                shell.RunDashboardPowerAction(0);
            }
            return shell.ConfirmDialog.IsOpen;
        }, open => open);
        shell.ConfirmDialog.Cancel();
    }

    [Fact]
    public async Task ConfirmDialog_AltMnemonicConfirms()
    {
        var dialog = new ShellConfirmDialog();
        var task = dialog.Ask("Restart?", "The computer will restart.", "_Restart");

        Assert.True(dialog.HandleKey(InputConstants.KeyR, altDown: true));
        Assert.True(await task);
    }

    [Fact]
    public async Task ConfirmDialog_SecondAskWhileOpenDeclinesImmediately()
    {
        var dialog = new ShellConfirmDialog();
        _ = dialog.Ask("Restart?", "The computer will restart.", "_Restart");

        Assert.False(await dialog.Ask("Log Out?", "Your ATOMIC session will end.", "_Log Out"));
        Assert.Equal("Restart?", dialog.Heading);

        dialog.Cancel();
    }
}
