using System.Text.Json;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Internal.Storage;

namespace Watchpoint.Scripting.Internal.Host;

/// <summary>The published scripts of the database, and what the script host of this node has of them.</summary>
internal sealed class PublishedScripts(IScriptStore store, ScriptHostManager host) : IPublishedScripts
{
    public bool? RunHere => host.Runs;

    public async Task<bool> AnyEnabledAsync(CancellationToken ct) => (await store.ListAsync(ct).ConfigureAwait(false)).Any(row =>
    {
        using var content = JsonDocument.Parse(row.Document);
        return ScriptReader.Enabled(content.RootElement);
    });
}
