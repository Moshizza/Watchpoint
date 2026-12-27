namespace Watchpoint.Storage.Contracts;

/// <summary>This program, as the configuration database knows it (spec STO §6.3).</summary>
/// <param name="Node">The node.</param>
/// <param name="Name">Its name, for messages.</param>
/// <param name="Version">The version of the product.</param>
public sealed record StorageProgram(Guid Node, string Name, Version Version);

/// <summary>What the configuration database says about versions.</summary>
/// <param name="Database">The newest version that has migrated it, or null when none is written down: an empty one, or one from before this was kept.</param>
/// <param name="Running">The other nodes that run on it now.</param>
public sealed record DatabaseVersions(Version? Database, IReadOnlyList<StorageProgram> Running);

/// <summary>The version of the configuration database and of the programs that run on it (spec STO §6.3). One per provider.</summary>
public interface IVersionStore
{
    /// <summary>Reads the versions and writes nothing, not even into an empty database.</summary>
    /// <param name="node">This node: it is not among the others.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The versions.</returns>
    Task<DatabaseVersions> ReadAsync(Guid node, CancellationToken ct);

    /// <summary>Says that <paramref name="program"/> runs, and that the database is at least of its version. Under the migration lock, before the first migration.</summary>
    /// <param name="program">The program.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task EnterAsync(StorageProgram program, CancellationToken ct);

    /// <summary>Says that <paramref name="program"/> still runs.</summary>
    /// <param name="program">The program.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The version of the database now.</returns>
    Task<Version?> BeatAsync(StorageProgram program, CancellationToken ct);

    /// <summary>Says that the node does not run any more.</summary>
    /// <param name="node">The node.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task LeaveAsync(Guid node, CancellationToken ct);
}
