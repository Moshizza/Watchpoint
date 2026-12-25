using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Automations.Internal.Engine;

namespace Watchpoint.Automations.Internal.Storage;

/// <summary>The stored snapshot of the engine (spec AUT §7.1).</summary>
internal interface IEngineSnapshotStore
{
    /// <summary>Reads it.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The snapshot, or <see langword="null"/>.</returns>
    Task<EngineSnapshot?> LoadAsync(CancellationToken ct);

    /// <summary>Writes it, unless there is a newer one.</summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task SaveAsync(EngineSnapshot snapshot, CancellationToken ct);
}

/// <summary>The snapshot in the database.</summary>
/// <param name="factory">The context factory.</param>
internal sealed class EngineSnapshotStore(IDbContextFactory<AutomationsDbContext> factory) : IEngineSnapshotStore
{
    /// <inheritdoc />
    public async Task<EngineSnapshot?> LoadAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return Read(await db.Engine.Select(e => e.State).FirstOrDefaultAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Reads a stored snapshot.</summary>
    /// <param name="state">Its text.</param>
    /// <returns>The snapshot; <see langword="null"/> when there is none, or a version with another form of it wrote it.</returns>
    internal static EngineSnapshot? Read(string? state)
    {
        if (state is null)
        {
            return null;
        }

        using var json = JsonDocument.Parse(state);
        return json.RootElement.TryGetProperty("format", out var format) && format.GetInt32() == EngineSnapshot.Present ? json.RootElement.Deserialize(AutomationRecords.Info<EngineSnapshot>()) : null;
    }

    /// <inheritdoc />
    public async Task SaveAsync(EngineSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var state = JsonSerializer.Serialize(snapshot, AutomationRecords.Info<EngineSnapshot>());
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // A node that lost the engine a moment ago must not put an older one back.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO wp_automations.engine (id, generation, position, state) VALUES (1, {snapshot.Generation}, {snapshot.Position}, {state}::jsonb)
            ON CONFLICT (id) DO UPDATE SET generation = excluded.generation, position = excluded.position, state = excluded.state
            WHERE (engine.generation, engine.position) <= (excluded.generation, excluded.position)
            """, ct).ConfigureAwait(false);
    }
}
