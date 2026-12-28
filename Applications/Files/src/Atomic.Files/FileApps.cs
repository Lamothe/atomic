using System.Runtime.InteropServices;

namespace Atomic.Files;

internal static class FileApps
{
    private static readonly Gio.Internal.AsyncReadyCallback OnDefaultLaunched = CompleteDefault;

    public static async Task<bool> LaunchDefault(Gio.File file, Gio.AppLaunchContext context)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var uri = GLib.Internal.NonNullableUtf8StringOwnedHandle.Create(file.GetUri());
        var state = GCHandle.Alloc(completion);
        try
        {
            Gio.Internal.AppInfo.LaunchDefaultForUriAsync(uri, context.Handle.DangerousGetHandle(),
                IntPtr.Zero, OnDefaultLaunched, GCHandle.ToIntPtr(state));
        }
        catch
        {
            state.Free();
            throw;
        }
        return await completion.Task;
    }

    public static (Gio.AppInfo[] Apps, Gio.AppInfo? DefaultApp) ForType(string type, Gio.File target, IReadOnlyList<string> remembered)
    {
        var choices = new List<Gio.AppInfo>();
        var preferred = Gio.AppInfoHelper.GetDefaultForType(type, mustSupportUris: false);
        var registered = Gio.AppInfoHelper.GetAllForType(type);
        try
        {
            GLib.List.Foreach(registered, pointer =>
            {
                var app = new Gio.AppInfoHelper(new GObject.Internal.ObjectHandle(pointer, true));
                if (preferred is null || !app.Equal(preferred))
                    choices.Add(app);
                else
                    app.Dispose();
            });
        }
        finally
        {
            // Free the full GList; the generated handle frees only its first node.
            GLib.Internal.List.Free(registered.Handle);
            registered.Handle.SetHandleAsInvalid();
        }

        foreach (var path in remembered)
        {
            if (!Path.IsPathFullyQualified(path))
                continue;
            try
            {
                using var program = Gio.FileHelper.NewForPath(path);
                var app = CreateCustomLauncher(program, target);
                var command = app.GetCommandline();
                if ((preferred is not null && preferred.GetCommandline() == command) ||
                    choices.Any(existing => existing.GetCommandline() == command))
                    app.Dispose();
                else
                    choices.Add(app);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or GLib.GException)
            {
                // The program might have been moved or uninstalled since it was picked.
            }
        }

        var sorted = choices.OrderBy(app => app.GetDisplayName(), StringComparer.CurrentCultureIgnoreCase);
        return ((preferred is not null ? sorted.Prepend(preferred) : sorted).ToArray(), preferred);
    }

    /// <summary>
    /// Whether this entry is a binary program that should run itself when
    /// activated: a regular file the user can execute whose content type can
    /// be executed (for example an ELF binary, <c>application/x-executable</c>,
    /// or an AppImage, <c>application/vnd.appimage</c>). Text files, including
    /// shell scripts, are deliberately excluded: they keep the normal
    /// "Open With..." flow, where the user chooses how to run or display them.
    /// </summary>
    public static bool IsExecutableBinary(Gio.FileInfo info)
    {
        if (info.GetFileType() != Gio.FileType.Regular ||
            !info.GetAttributeBoolean("access::can-execute"))
            return false;
        var type = info.GetContentType();
        return type is not null &&
            !type.StartsWith("text/", StringComparison.Ordinal) &&
            Gio.Functions.ContentTypeCanBeExecutable(type);
    }

    /// <summary>Run a local executable file itself, passing it no arguments.</summary>
    public static void LaunchExecutable(Gio.File file, Gio.AppLaunchContext context)
    {
        var path = file.GetPath() ??
            throw new IOException("Only a local file can be run directly.");
        using var app = Gio.AppInfoHelper.CreateFromCommandline(
            ProgramCommandLine(path, "%f"), Path.GetFileName(path), Gio.AppInfoCreateFlags.None);
        Launch(app, [], context);
    }

    /// <summary>
    /// Build a one-off launcher from a program file chosen by the user: either
    /// an executable binary or script, used directly, or a <c>.desktop</c>
    /// launcher, whose <c>Exec</c> line is honoured. Local targets are passed
    /// with <c>%f</c> and remote targets with <c>%u</c>. The result is not
    /// registered as an application by this method.
    /// </summary>
    public static Gio.AppInfo CreateCustomLauncher(Gio.File program, Gio.File target)
    {
        var path = program.GetPath() ??
            throw new IOException("Choose a local program file.");
        var forUri = !target.IsNative();
        var placeholder = forUri ? "%u" : "%f";
        var flags = forUri ? Gio.AppInfoCreateFlags.SupportsUris : Gio.AppInfoCreateFlags.None;

        if (path.EndsWith(".desktop", StringComparison.OrdinalIgnoreCase))
        {
            var (name, exec) = ParseDesktopEntry(File.ReadAllText(path));
            if (exec is null)
                throw new IOException($"“{Path.GetFileName(path)}” has no Exec line to run.");
            return Gio.AppInfoHelper.CreateFromCommandline(
                DesktopExecCommandLine(exec, placeholder),
                name ?? Path.GetFileNameWithoutExtension(path), flags);
        }

        var executable = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        if (!File.Exists(path) || (File.GetUnixFileMode(path) & executable) == 0)
            throw new IOException($"“{Path.GetFileName(path)}” is not an executable program.");
        return Gio.AppInfoHelper.CreateFromCommandline(
            ProgramCommandLine(path, placeholder), Path.GetFileName(path), flags);
    }

    internal static string ProgramCommandLine(string path, string placeholder) =>
        $"{GLib.Functions.ShellQuote(path)} {placeholder}";

    internal static string DesktopExecCommandLine(string exec, string placeholder)
    {
        // %% is an escaped percent in a desktop Exec line; protect it while
        // translating the file/URL field codes, then restore it.
        var protectedExec = exec.Replace("%%", "\0", StringComparison.Ordinal);
        var hasFileCode = false;
        var tokens = new List<string>();
        foreach (var token in protectedExec.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token is "%f" or "%F" or "%u" or "%U") { hasFileCode = true; tokens.Add(placeholder); }
            else if (token is "%i" or "%c" or "%k" or "%d" or "%D" or "%n" or "%N" or "%m" or "%v") { /* dropped */ }
            else
            {
                var translated = token
                    .Replace("%F", placeholder, StringComparison.Ordinal)
                    .Replace("%f", placeholder, StringComparison.Ordinal)
                    .Replace("%U", placeholder, StringComparison.Ordinal)
                    .Replace("%u", placeholder, StringComparison.Ordinal);
                hasFileCode |= translated != token;
                tokens.Add(translated);
            }
        }
        if (!hasFileCode)
            tokens.Add(placeholder);
        return string.Join(' ', tokens).Replace("\0", "%", StringComparison.Ordinal);
    }

    internal static (string? Name, string? Exec) ParseDesktopEntry(string text)
    {
        string? name = null, exec = null;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('[')) { if (exec is not null || name is not null) break; continue; }
            if (line.StartsWith("Name=", StringComparison.Ordinal) && name is null)
                name = line[5..].Trim();
            else if (line.StartsWith("Exec=", StringComparison.Ordinal) && exec is null)
                exec = line[5..].Trim();
        }
        return (name, exec);
    }

    public static void Launch(Gio.AppInfo app, Gio.File file, Gio.AppLaunchContext context) =>
        Launch(app, [file], context);

    public static void Launch(Gio.AppInfo app, Gio.File[] files, Gio.AppLaunchContext context)
    {
        using var arguments = files.Aggregate(
            GLib.Internal.ListUnownedHandle.NullHandle,
            (list, file) => GLib.Internal.List.Prepend(list, Handle(file)));
        try
        {
            if (Gio.Internal.AppInfo.Launch(Handle(app), arguments, Handle(context), out var handle))
                return;
            if (handle.IsInvalid)
                throw new IOException($"Could not open the file with {app.GetDisplayName()}.");

            using var error = new GLib.Error(handle);
            throw new IOException(error.Message);
        }
        finally
        {
            GLib.Internal.List.Free(arguments);
            GC.KeepAlive(files);
            GC.KeepAlive(app);
            GC.KeepAlive(context);
        }
    }

    private static IntPtr Handle(object instance) => ((GObject.Object)instance).Handle.DangerousGetHandle();

    private static void CompleteDefault(nint source, nint result, nint data)
    {
        var state = GCHandle.FromIntPtr(data);
        var completion = (TaskCompletionSource<bool>)state.Target!;
        state.Free();
        try
        {
            var opened = Gio.Internal.AppInfo.LaunchDefaultForUriFinish(result, out var handle);
            if (opened || handle.IsInvalid)
            {
                completion.SetResult(opened);
                return;
            }

            using var error = new GLib.Error(handle);
            var domain = Gio.Functions.IoErrorQuark();
            if (error.Matches(domain, (int)Gio.IOErrorEnum.NotSupported) || error.Matches(domain, (int)Gio.IOErrorEnum.NotFound))
                completion.SetResult(false);
            else
                completion.SetException(new IOException(error.Message));
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
    }
}
