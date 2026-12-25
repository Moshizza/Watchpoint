using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Procedures;

/// <summary>The procedures known to the alarm runtime: the current version of each, and every version an alarm may still show.</summary>
internal interface IProcedureCatalog
{
    /// <summary>Gets the current version of a procedure that is not deleted.</summary>
    /// <param name="id">The procedure.</param>
    /// <returns>The procedure, or <see langword="null"/>.</returns>
    Procedure? Current(ProcedureId id);

    /// <summary>Gets a version of a procedure, deleted ones included.</summary>
    /// <param name="id">The procedure.</param>
    /// <param name="version">The version.</param>
    /// <returns>The procedure, or <see langword="null"/>.</returns>
    Procedure? Version(ProcedureId id, long version);
}

/// <summary>Procedure CRUD with validation (spec ALM §12, ALM-U-098), over <see cref="IProcedureStore"/>; serves the catalog in memory.</summary>
/// <param name="store">The store.</param>
internal sealed class ProcedureService(IProcedureStore store) : IProcedureCatalog, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private readonly Dictionary<ProcedureId, SortedList<long, Procedure>> _versions = [];
    private readonly HashSet<ProcedureId> _deleted = [];

    /// <inheritdoc/>
    public void Dispose() => _gate.Dispose();

    /// <summary>Loads the stored procedures (at start, and when another node changed them), before the rules compile.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task LoadAsync(CancellationToken ct)
    {
        // Not while this node saves one: the read could miss it.
        using var lease = await LockAsync(ct).ConfigureAwait(false);
        var stored = await store.ListAsync(ct).ConfigureAwait(false);
        lock (_lock)
        {
            _versions.Clear();
            _deleted.Clear();
            foreach (var (procedure, deleted) in stored)
            {
                Versions(procedure.Id)[procedure.Version] = procedure;
                if (deleted)
                {
                    _deleted.Add(procedure.Id);
                }
            }
        }
    }

    /// <summary>Lists the current procedures.</summary>
    /// <returns>The procedures, by name.</returns>
    public IReadOnlyList<Procedure> List()
    {
        lock (_lock)
        {
            return [.. _versions.Where(p => !_deleted.Contains(p.Key)).Select(p => p.Value.Values[^1]).OrderBy(p => p.Name.ToString(), StringComparer.CurrentCulture)];
        }
    }

    /// <summary>Gets the current version of a procedure.</summary>
    /// <param name="id">The procedure.</param>
    /// <returns>The procedure, or <c>alarms.procedure.not_found</c>.</returns>
    public Result<Procedure> Get(ProcedureId id) => Current(id) is { } p ? p : NotFound(id);

    /// <inheritdoc/>
    public Procedure? Current(ProcedureId id)
    {
        lock (_lock)
        {
            return !_deleted.Contains(id) && _versions.TryGetValue(id, out var versions) ? versions.Values[^1] : null;
        }
    }

    /// <inheritdoc/>
    public Procedure? Version(ProcedureId id, long version)
    {
        lock (_lock)
        {
            return _versions.TryGetValue(id, out var versions) ? versions.GetValueOrDefault(version) : null;
        }
    }

    /// <summary>Creates a procedure (version 1) or replaces one (a new version), after validation.</summary>
    /// <param name="procedure">The document (id ignored when creating).</param>
    /// <param name="create">Whether to create.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The stored version, or the validation errors.</returns>
    public async Task<Result<Procedure>> SaveAsync(Procedure procedure, bool create, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(procedure);
        var errors = ProcedureRules.Validate(procedure);
        if (errors.Count > 0)
        {
            return Error.Validation(AlarmErrors.ProcedureInvalid, errors);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Procedure stored;
            if (create)
            {
                stored = procedure with { Id = ProcedureId.New(), Version = 1 };
            }
            else if (Current(procedure.Id) is { } existing)
            {
                stored = procedure with { Version = existing.Version + 1 };
            }
            else
            {
                return NotFound(procedure.Id);
            }

            await store.SaveAsync(stored, ct).ConfigureAwait(false);
            lock (_lock)
            {
                Versions(stored.Id)[stored.Version] = stored;
            }

            return stored;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Deletes a procedure that no rule or override uses; its versions stay for the alarms raised with them.</summary>
    /// <param name="id">The procedure.</param>
    /// <param name="usedBy">The keys of the rules (and overrides) that use a procedure.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome.</returns>
    public async Task<Result> DeleteAsync(ProcedureId id, Func<ProcedureId, IReadOnlyList<string>> usedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usedBy);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Current(id) is null)
            {
                return NotFound(id);
            }

            if (usedBy(id) is { Count: > 0 } users)
            {
                return Error.Conflict(AlarmErrors.ProcedureInUse, ("rules", string.Join(",", users)));
            }

            await store.DeleteAsync(id, ct).ConfigureAwait(false);
            lock (_lock)
            {
                _deleted.Add(id);
            }

            return Result.Success();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Takes the write gate; the configuration applier holds it from its prepare to its complete or abort (CFG §7.1).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The lease; dispose it to release the gate.</returns>
    public Task<IDisposable> LockAsync(CancellationToken ct) => Configuration.GateLease.EnterAsync(_gate, ct);

    /// <summary>Puts committed configuration changes in force (CFG §7.1, after the commit). The caller holds the gate (<see cref="LockAsync"/>).</summary>
    /// <param name="saved">The new versions.</param>
    /// <param name="deleted">The procedures deleted (their versions stay for the alarms that use them).</param>
    public void ApplyCommitted(IReadOnlyCollection<Procedure> saved, IReadOnlyCollection<ProcedureId> deleted)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(deleted);
        lock (_lock)
        {
            foreach (var procedure in saved)
            {
                Versions(procedure.Id)[procedure.Version] = procedure;
            }

            foreach (var id in deleted)
            {
                _deleted.Add(id);
            }
        }
    }

    private static Error NotFound(ProcedureId id) => Error.NotFound(AlarmErrors.ProcedureNotFound, ("id", id.ToString()));

    private SortedList<long, Procedure> Versions(ProcedureId id)
    {
        if (!_versions.TryGetValue(id, out var versions))
        {
            _versions[id] = versions = [];
        }

        return versions;
    }
}
