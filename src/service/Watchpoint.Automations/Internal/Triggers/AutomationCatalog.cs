using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Configuration;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Automations.Internal.Triggers;

/// <summary>A published automation in memory.</summary>
/// <param name="Id">The automation.</param>
/// <param name="Version">Its version.</param>
/// <param name="PublishedAt">When this version was published.</param>
/// <param name="Compiled">What runs; <see langword="null"/> when it cannot any more, although it could when it was published.</param>
/// <param name="Problems">Why it cannot, or that attributes do not fit and it goes on (EXP §4.5).</param>
internal sealed record LiveAutomation(AutomationId Id, long Version, DateTimeOffset PublishedAt, CompiledAutomation? Compiled, IReadOnlyList<Problem> Problems)
{
    /// <summary>Gets the document, also of one that cannot run; <see langword="null"/> when it could not be read.</summary>
    public Automation? Automation { get; init; }

    /// <summary>Gets the expressions that go on although their attributes do not fit (<see cref="Compilation.Unchecked"/>).</summary>
    public IReadOnlySet<string> Unchecked { get; init; } = new HashSet<string>();
}

/// <summary>The published automations in force on this node.</summary>
/// <param name="store">The published automations.</param>
/// <param name="compiler">The compiler.</param>
/// <param name="logger">The logger.</param>
internal sealed class AutomationCatalog(IAutomationStore store, FlowCompiler compiler, ILogger<AutomationCatalog> logger) : IDisposable
{
    private readonly SemaphoreSlim _loading = new(1, 1);
    private readonly ConcurrentDictionary<(AutomationId, long), CompiledAutomation> _replaced = new();
    private volatile Snapshot _current = new(new Dictionary<AutomationId, LiveAutomation>(), new TriggerIndex([]));

    /// <summary>Raised when the automations in force were read again.</summary>
    public event Action? Loaded;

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
                var compilation = compiler.Compile(row.Id, AutomationDocuments.Of(row).Content, _ => true, FlowCompiler.Stored);
                var live = new LiveAutomation(AutomationId.From(row.Id), row.Version, row.PublishedAt, compilation.Compiled,
                    [.. compilation.Problems.Where(p => p.Severity == ProblemSeverity.Error || p.Code == AutomationErrors.AttributesUnchecked)])
                {
                    Automation = compilation.Automation,
                    Unchecked = compilation.Unchecked,
                };
                automations[live.Id] = live;
                _replaced.TryRemove((live.Id, live.Version), out _);
                if (live.Compiled is null)
                {
                    AutomationsLog.CannotRun(logger, row.Key, string.Join(", ", live.Problems.Select(p => $"{p.Code} {p.Path}")));
                }
                else if (live.Problems.Count > 0)
                {
                    AutomationsLog.AttributesUnchecked(logger, row.Key, string.Join(", ", live.Problems.Select(p => p.Path)));
                }
            }

            foreach (var old in _current.Automations.Values.Where(a => a.Compiled is not null && automations.GetValueOrDefault(a.Id)?.Version != a.Version))
            {
                // A run that is on it goes on without the database.
                _replaced[(old.Id, old.Version)] = old.Compiled!;
            }

            _current = new Snapshot(automations, new TriggerIndex(automations.Values));
        }
        finally
        {
            _loading.Release();
        }

        Loaded?.Invoke();
    }

    /// <summary>
    /// An automation as it is in force for something that names a version of it. Another node can have read a publish a moment earlier and act on it already: what is not known
    /// here yet, or only in an older version, is not taken as deleted or switched off before the database was asked.
    /// </summary>
    /// <param name="id">The automation.</param>
    /// <param name="version">The version named; 0: any.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The automation; <see langword="null"/> when it is deleted.</returns>
    public async ValueTask<LiveAutomation?> InForceAsync(AutomationId id, long version, CancellationToken ct)
    {
        var live = All.GetValueOrDefault(id);
        if (live is not null && live.Version >= version)
        {
            return live;
        }

        try
        {
            if (await store.FindAsync(id.Value, ct).ConfigureAwait(false) is { } row && row.Version > (live?.Version ?? 0))
            {
                await LoadAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is StorageException or DbException)
        {
            AutomationsLog.WaitingForDatabase(logger, live?.Automation?.Key ?? id.Value.ToString("D"), ex);
        }

        return All.GetValueOrDefault(id);
    }

    /// <summary>A version, in force or replaced.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="version">The version.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What runs; <see langword="null"/> when the version is gone or cannot run any more.</returns>
    public async ValueTask<CompiledAutomation?> FindAsync(AutomationId id, long version, CancellationToken ct)
    {
        if (All.TryGetValue(id, out var live) && live.Version == version)
        {
            return live.Compiled;
        }

        if (_replaced.TryGetValue((id, version), out var known))
        {
            return known;
        }

        if (await store.FindVersionAsync(id.Value, version, ct).ConfigureAwait(false) is not { } document)
        {
            return null;
        }

        using var json = JsonDocument.Parse(document);
        if (compiler.Compile(id.Value, json.RootElement.Clone(), _ => true, FlowCompiler.Stored).Compiled is { } compiled)
        {
            _replaced[(id, version)] = compiled;
            return compiled;
        }

        return null;
    }

    /// <summary>Forgets replaced versions that no run is on.</summary>
    /// <param name="used">The versions of the runs.</param>
    public void Forget(IReadOnlySet<(AutomationId Id, long Version)> used)
    {
        ArgumentNullException.ThrowIfNull(used);
        foreach (var key in _replaced.Keys.Where(k => !used.Contains(k)))
        {
            _replaced.TryRemove(key, out _);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _loading.Dispose();

    private sealed record Snapshot(IReadOnlyDictionary<AutomationId, LiveAutomation> Automations, TriggerIndex Triggers);
}
