using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Configuration;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Automations.Internal.Triggers;

/// <summary>A published automation in memory.</summary>
/// <param name="Id">The automation.</param>
/// <param name="Version">Its version.</param>
/// <param name="PublishedAt">When this version was published.</param>
/// <param name="Compiled">What runs; <see langword="null"/> when it cannot any more, although it could when it was published.</param>
/// <param name="Problems">Why it cannot.</param>
internal sealed record LiveAutomation(AutomationId Id, long Version, DateTimeOffset PublishedAt, CompiledAutomation? Compiled, IReadOnlyList<Problem> Problems);

/// <summary>The published automations in force on this node.</summary>
/// <param name="store">The published automations.</param>
/// <param name="compiler">The compiler.</param>
/// <param name="logger">The logger.</param>
internal sealed class AutomationCatalog(IAutomationStore store, FlowCompiler compiler, ILogger<AutomationCatalog> logger) : IDisposable
{
    private readonly SemaphoreSlim _loading = new(1, 1);
    private volatile Snapshot _current = new(new Dictionary<AutomationId, LiveAutomation>(), new TriggerIndex([]));

    /// <summary>Gets the automations.</summary>
    public IReadOnlyDictionary<AutomationId, LiveAutomation> All => _current.Automations;

    /// <summary>Gets the triggers of the enabled ones.</summary>
    public TriggerIndex Triggers => _current.Triggers;

    /// <summary>Reads the published automations again: at the start, and after each publish, here or on another node.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task LoadAsync(CancellationToken ct)
    {
        await _loading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Dictionary<AutomationId, LiveAutomation> automations = [];
            foreach (var row in await store.ListAsync(ct).ConfigureAwait(false))
            {
                // A calendar that is gone makes its condition false, as for alarm rules (SCH §8); the module reports it.
                var compilation = compiler.Compile(row.Id, AutomationDocuments.Of(row).Content, _ => true);
                var live = new LiveAutomation(AutomationId.From(row.Id), row.Version, row.PublishedAt, compilation.Compiled,
                    [.. compilation.Problems.Where(p => p.Severity == ProblemSeverity.Error)]);
                automations[live.Id] = live;
                if (live.Compiled is null)
                {
                    AutomationsLog.CannotRun(logger, row.Key, string.Join(", ", live.Problems.Select(p => $"{p.Code} {p.Path}")));
                }
            }

            _current = new Snapshot(automations, new TriggerIndex(automations.Values));
        }
        finally
        {
            _loading.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _loading.Dispose();

    private sealed record Snapshot(IReadOnlyDictionary<AutomationId, LiveAutomation> Automations, TriggerIndex Triggers);
}
