using System.Runtime.Loader;
using System.Security.Cryptography;

namespace Atomic.Desktop.Compositor;

internal sealed class WindowChromeModules(string path)
{
    internal const string Id = "window-chrome";
    internal const string Label = "Window Chrome";
    internal const string AssemblyFile = "Atomic.WindowChrome.dll";
    private readonly object _gate = new();
    private volatile Generation _active = new(WindowChrome.BuiltIn, null, null, null);

    internal static string PublishedPath(string directory) => Path.Combine(directory, "modules", Id, "v1", AssemblyFile);

    internal IWindowChromeModule Module => _active.Module;

    internal (string Build, string? Result) ReadStatus()
    {
        var active = _active;
        return (active.BuildLabel, active.LastReload);
    }

    internal string Describe()
    {
        string installed;
        try
        {
            installed = TaskbarGeneration.InstalledBuild(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            installed = error.Message;
        }

        var active = _active;
        return $"{Id}  {Label}\n  active: {active.Build ?? "built-in"}\n  installed: {installed}\n" +
            $"  module file: {path}\n  last reload: {active.LastReload ?? "none"}";
    }

    internal string Reload(bool startup = false)
    {
        lock (_gate)
        {
            var previous = _active;
            var context = new AssemblyLoadContext("Atomic.WindowChrome", isCollectible: true);
            Generation next;
            try
            {
                var bytes = File.ReadAllBytes(path);
                var build = Convert.ToHexStringLower(SHA256.HashData(bytes));
                using var stream = new MemoryStream(bytes, writable: false);
                var assembly = context.LoadFromStream(stream);
                var entry = assembly.GetType("Atomic.Desktop.WindowChromeModule.WindowTitleBar", throwOnError: true)!;
                var module = (IWindowChromeModule)Activator.CreateInstance(entry)!;
                var result = build == previous.Build ? "Same build reloaded" : "New build loaded";
                next = new Generation(module, context, build, startup ? null : result);
            }
            catch (Exception error)
            {
                context.Unload();
                _active = previous with { LastReload = "Reload failed · active build kept" };
                throw new InvalidOperationException($"Could not load window chrome module: {error.GetBaseException().Message}", error);
            }

            _active = next;
            previous.Context?.Unload();
            return next.LastReload is { } status ? $"{status} · {next.BuildLabel}" : next.BuildLabel;
        }
    }

    private sealed record Generation(IWindowChromeModule Module, AssemblyLoadContext? Context, string? Build, string? LastReload)
    {
        internal string BuildLabel => Build is { } id ? $"Build {id[..12]}" : "Built-in";
    }
}
