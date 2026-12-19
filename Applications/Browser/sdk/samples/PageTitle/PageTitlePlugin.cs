using Atomic.PluginSdk;

namespace PageTitle;

public sealed class PageTitlePlugin : IAtomicPlugin
{
    public PluginInfo Info => new("atomic.page-title", "Copy page reference",
        "Formats a page title and its origin as a plain-text reference.");

    public ValueTask<string> RunAsync(PageContext page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var title = string.IsNullOrWhiteSpace(page.Title) ? page.Origin : page.Title;
        return ValueTask.FromResult($"{title}{Environment.NewLine}{page.Origin}");
    }
}
