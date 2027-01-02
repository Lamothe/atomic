using Atomic.Desktop.Compositor.Greeter;
using Atomic.Desktop.Compositor.Locking;
using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor.Tests;

public class DesktopLockTests
{
    [Fact]
    public void StartLockedRendersAnOpaqueFrameOnEveryOutputInsteadOfTheDesktop()
    {
        var first = new Scene();
        var second = new Scene();
        using var locker = new DesktopLock("michael", [first, second], startLocked: true);
        Assert.True(locker.IsLocked);
        foreach (var scene in new[] { first, second })
        {
            Assert.False(scene.AllowsGpuWindows);
            const int width = 640, height = 540;
            var pixels = new byte[width * height * 4];
            pixels.AsSpan().Fill(0x19);
            var result = scene.RenderRegion(pixels, width, height, width * 4, 0, new DamageRect(2, 3, 1, 1));
            Assert.Equal(width * height, result.BackgroundPixels);
            for (var i = 3; i < pixels.Length; i += 4) Assert.Equal(255, pixels[i]);
        }
    }

    [Fact]
    public async Task UnlockChecksTheFixedAccountAndOnlySuccessfulAuthenticationUnlocks()
    {
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = new System.Collections.Concurrent.ConcurrentQueue<(string, GreeterMode, string)>();
        using var locker = new DesktopLock("michael", [new Scene()], startLocked: true, preferPin: true,
            (account, mode, value) => { attempts.Enqueue((account, mode, value)); return attempts.Count == 1 ? first.Task : second.Task; });
        Key(InputConstants.KeyTab);
        Key(InputConstants.KeyA); // The username cannot be edited, and PIN entry only accepts digits.
        foreach (var digit in new ushort[] { 2, 3, 4, 5 }) Key(digit);
        Key(InputConstants.KeyEnter);
        await WaitUntil(() => !attempts.IsEmpty);
        Assert.Equal(("michael", GreeterMode.Pin, "1234"), Assert.Single(attempts));
        first.SetResult(false);
        await Task.Delay(1200);
        Assert.True(locker.IsLocked);

        Key(InputConstants.KeyF2);
        Key(InputConstants.KeyA);
        Key(InputConstants.KeyEnter);
        await WaitUntil(() => attempts.Count == 2);
        Assert.Equal(("michael", GreeterMode.Password, "a"), attempts.Last());
        Assert.True(locker.IsLocked);
        second.SetResult(true);
        await WaitUntil(() => !locker.IsLocked);
        locker.Lock();
        Assert.True(locker.IsLocked);

        void Key(ushort code) => locker.Key(code, InputConstants.KeyPressed);
    }

    [Fact]
    public void SuperLLocksAndTheLockedRouterDiscardsShortcutsAndControlCredentialInput()
    {
        var scene = new Scene();
        var quit = false;
        var switches = 0;
        using var locker = new DesktopLock("michael", [scene], startLocked: false,
            authenticate: (_, _, _) => throw new InvalidOperationException("Injected input must not submit credentials."));
        using var input = new InputThread(scene, new SeatState(), () => quit = true, switchVt: _ => switches++);
        Press(InputConstants.KeyLeftMeta); Press(InputConstants.KeyL);
        Assert.True(locker.IsLocked);
        Press(InputConstants.KeyEsc);
        Press(InputConstants.KeyLeftCtrl); Press(InputConstants.KeyLeftAlt); Press(InputConstants.KeyF2);
        Assert.False(quit);
        Assert.Equal(0, switches);
        Assert.Throws<InvalidOperationException>(() => input.Inject(Event(InputConstants.KeyA)));
        Assert.True(locker.IsLocked);

        void Press(ushort code) => input.ProcessEvent(Event(code));
        static InputEvent Event(ushort code) => new(0, 0, InputConstants.EventKey, code, InputConstants.KeyPressed);
    }

    [Fact]
    public async Task SupervisedUnlockRevealsDashboardOnAnEmptyDesktop()
    {
        var shell = new Shell();
        var scene = new Scene { Shell = shell, OutputSize = (1440, 900) };
        using var locker = new DesktopLock("michael", [scene], startLocked: true,
            authenticate: (_, _, _) => Task.FromResult(true));
        using var input = new InputThread(scene, new SeatState(), () => { }, shell);
        locker.Unlocked = input.RevealEmptyDesktopAfterUnlock;
        input.RevealEmptyDesktopAfterUnlock();
        Assert.False(shell.Dashboard.IsOpen);
        input.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyA, InputConstants.KeyPressed));
        input.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyEnter, InputConstants.KeyPressed));
        await WaitUntil(() => shell.Dashboard.IsOpen);
        Assert.False(locker.IsLocked);
    }

    [Fact]
    public void FixedAccountCannotBeClearedByTabEscapeOrBackspace()
    {
        var form = new GreeterState("michael", fixedUser: true, mode: GreeterMode.Password);
        form.Focus(GreeterField.Username);
        Assert.False(form.SwitchFocus());
        form.ClearFocused();
        form.Backspace();
        Assert.Equal("michael", form.Snapshot().Username);
        Assert.Equal(GreeterField.Secret, form.Snapshot().Focus);
    }

    private static async Task WaitUntil(Func<bool> predicate)
    {
        for (var i = 0; i < 150; i++)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
        Assert.True(predicate());
    }
}
