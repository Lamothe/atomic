using System.Buffers.Binary;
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
    public void SupervisedDesktopConfirmsReloadAndExitsWithoutRebooting()
    {
        var prompts = new List<(string Title, string Message, string Button)>();
        var quit = 0;
        var power = new List<string>();
        var actions = new SystemActions(() => quit++, confirm: (title, message, button) =>
        {
            prompts.Add((title, message, button));
            return Task.FromResult(true);
        }, powerCommand: power.Add, supervised: true);
        var shell = new Shell(actions);
        Assert.Equal("Reload", shell.SystemPowerActions.SessionExitLabel);
        Assert.Equal(PowerGlyph.Reload, shell.SystemPowerActions.SessionExitGlyph);
        shell.RunDashboardPowerAction(0);
        var prompt = Assert.Single(prompts);
        Assert.Equal("Reload Desktop?", prompt.Title);
        Assert.Contains("open windows may close", prompt.Message);
        Assert.Equal("_Reload Desktop", prompt.Button);
        Assert.Equal(1, quit);
        Assert.Empty(power);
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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ConfirmDialog_DimsAllFourDashboardCornersOnOpenAndHover(int scale)
    {
        const int logicalWidth = 800, logicalHeight = 600;
        var width = logicalWidth * scale;
        var height = logicalHeight * scale;
        var stride = width * 4;
        var dashboard = new Dashboard(() => []);
        var shell = new Shell { Dashboard = dashboard };
        var scene = new Scene { Shell = shell, OutputSize = (logicalWidth, logicalHeight), Scale = scale };
        var dialog = shell.ConfirmDialog;
        var panel = dialog.PanelRect(logicalWidth, logicalHeight);
        var bounds = panel.ToDamage(scale);
        var corners = new (int X, int Y)[]
        {
            (bounds.X, bounds.Y), (bounds.X + bounds.W - 1, bounds.Y),
            (bounds.X, bounds.Y + bounds.H - 1), (bounds.X + bounds.W - 1, bounds.Y + bounds.H - 1),
        };
        var pixels = new byte[stride * height];
        var full = DamageRect.For(width, height);
        uint Pixel((int X, int Y) point) => BinaryPrimitives.ReadUInt32LittleEndian(
            pixels.AsSpan(point.Y * stride + point.X * 4));

        dashboard.Open();
        scene.RenderRegion(pixels, width, height, stride, 0, full, includePointer: false);
        var undimmed = corners.Select(Pixel).ToArray();
        var dimmed = undimmed.Select(colour =>
        {
            Blitter.Blend(ref colour, 0x80000000);
            return colour;
        }).ToArray();
        Assert.All(undimmed.Zip(dimmed), pair => Assert.NotEqual(pair.First, pair.Second));

        _ = dialog.Ask("Restart?", "The computer will restart.", "_Restart");
        scene.RenderRegion(pixels, width, height, stride, 1, full, includePointer: false);
        Assert.Equal(dimmed, corners.Select(Pixel));

        var confirm = ShellConfirmDialog.ConfirmButton(panel);
        Assert.True(dialog.PointerMoved(logicalWidth, logicalHeight, (confirm.X + confirm.W / 2, confirm.Y + confirm.H / 2)));
        scene.RenderRegion(pixels, width, height, stride, 2, bounds, includePointer: false);
        Assert.Equal(dimmed, corners.Select(Pixel));
    }
}
