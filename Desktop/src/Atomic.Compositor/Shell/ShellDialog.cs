using System.Diagnostics;

namespace Atomic.Desktop.Compositor;

internal static class ShellDialog
{
    internal const string AppId = "org.atomic.ShellDialog";

    internal static async Task<(int ExitCode, string Text)> Run(string display, string[] arguments,
        Dashboard? dashboard, bool readText = false)
    {
        var modal = dashboard?.IsOpen == true ? dashboard : null;
        if (modal is not null && !modal.TryBeginDialog())
        {
            return (2, "");
        }

        try
        {
            var helper = Path.Combine(AppContext.BaseDirectory, "atomic-dialog.py");
            var start = AppLaunch.CreateStartInfo(["/usr/bin/python3", "-I", helper, .. arguments], display);
            start.Environment["GDK_BACKEND"] = "wayland";
            start.RedirectStandardOutput = readText;
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the shell dialog.");
            modal?.SetDialogProcess(process.Id);

            var text = readText ? await process.StandardOutput.ReadToEndAsync() : "";
            await process.WaitForExitAsync();
            return (process.ExitCode, text);
        }
        finally
        {
            modal?.SetDialogProcess(0);
        }
    }
}
