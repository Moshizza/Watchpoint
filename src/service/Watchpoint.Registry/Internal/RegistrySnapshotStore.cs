using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal.Storage;

namespace Watchpoint.Registry.Internal;

/// <summary>
/// Holds the current <see cref="RegistrySnapshot"/> (REG §7.1). <see cref="LoadAsync"/> reads it from the database once, at
/// start-up; the reads of <see cref="IRegistryReader"/> are synchronous and never open a connection themselves (#369).
/// </summary>
internal sealed class RegistrySnapshotStore(IDbContextFactory<RegistryDbContext> factory, SiteId configuredSiteId, ILogger<RegistrySnapshotStore>? logger = null)
    : IDisposable
{
    private readonly ILogger _logger = logger ?? NullLogger<RegistrySnapshotStore>.Instance;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile RegistrySnapshot? _current;

    /// <summary>Gets a value indicating whether the snapshot is in memory.</summary>
    public bool IsLoaded => _current is not null;

    /// <summary>Gets the current snapshot.</summary>
    /// <exception cref="InvalidOperationException">The registry is not loaded yet.</exception>
    public RegistrySnapshot Current =>
        _current ?? throw new InvalidOperationException("The registry is not loaded yet: it is read after the start-up task that loads it (REG §7.1).");

    /// <summary>Loads the snapshot from the database; does nothing once it is loaded.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task LoadAsync(CancellationToken ct)
    {
        if (IsLoaded)
        {
            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsLoaded)
            {
                await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);

                // One database snapshot for all the queries: a commit of another node meanwhile is read whole or not at all.
                // The writes of this node wait for the load (RegistryWriter), so they are applied to its result.
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
                _current = await RegistrySnapshotLoader.LoadAsync(db, configuredSiteId, _logger, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Replaces the snapshot after a write.</summary>
    /// <param name="snapshot">The new snapshot.</param>
    public void Replace(RegistrySnapshot snapshot) => _current = snapshot;

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();
}
