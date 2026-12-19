namespace Atomic.PluginSdk;

public interface IAtomicPlugin
{
    PluginInfo Info { get; }
    ValueTask<string> RunAsync(PageContext page, CancellationToken cancellationToken);
}

public sealed record PluginInfo(string Id, string Name, string Description);
public sealed record PageContext(string Title, string Origin);
