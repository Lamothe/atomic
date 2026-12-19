using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using Atomic.PluginSdk;

var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var response = Console.Out;
Console.SetOut(Console.Error);

try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    var json = await Console.In.ReadLineAsync(timeout.Token);
    var request = JsonSerializer.Deserialize<PluginRequest>(json ?? "null", options)
        ?? throw new InvalidOperationException("A plugin request is required.");
    if (request.Operation is not ("inspect" or "run"))
        throw new InvalidOperationException("Unknown plugin operation.");

    var path = Path.GetFullPath(request.Path);
    var context = new PluginLoadContext(path);
    var assembly = context.LoadFromAssemblyPath(path);
    var pluginTypes = assembly.GetExportedTypes()
        .Where(type => type is { IsAbstract: false, IsClass: true } &&
            typeof(IAtomicPlugin).IsAssignableFrom(type)).ToArray();
    if (pluginTypes.Length != 1)
        throw new InvalidOperationException("A plugin must export exactly one IAtomicPlugin implementation.");

    var plugin = (IAtomicPlugin?)Activator.CreateInstance(pluginTypes[0])
        ?? throw new InvalidOperationException("The plugin could not be created.");
    var info = plugin.Info;
    if (info is null || !Regex.IsMatch(info.Id ?? "", "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$") ||
        string.IsNullOrWhiteSpace(info.Name) || info.Name.Length > 80 || info.Description is null ||
        info.Description.Length > 300)
        throw new InvalidOperationException("The plugin metadata is invalid.");

    if (request.Operation == "inspect")
    {
        await response.WriteLineAsync(JsonSerializer.Serialize(new { info }, options));
        return;
    }

    if (request.Page is null || info.Id != request.Id)
        throw new InvalidOperationException("The plugin identity or page context is invalid.");
    var text = await plugin.RunAsync(request.Page, timeout.Token) ?? "";
    await response.WriteLineAsync(JsonSerializer.Serialize(new { text = text[..Math.Min(text.Length, 8000)] }, options));
}
catch (Exception)
{
    await response.WriteLineAsync(JsonSerializer.Serialize(new { error = "The plugin failed. Check the assembly, SDK, and dependencies." }, options));
    Environment.ExitCode = 1;
}

internal sealed record PluginRequest(string Operation, string Path, string? Id, PageContext? Page);

internal sealed class PluginLoadContext(string pluginPath) : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver resolver = new(pluginPath);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var sdk = typeof(IAtomicPlugin).Assembly;
        if (assemblyName.Name == sdk.GetName().Name)
            return sdk;
        var path = resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? 0 : LoadUnmanagedDllFromPath(path);
    }
}
