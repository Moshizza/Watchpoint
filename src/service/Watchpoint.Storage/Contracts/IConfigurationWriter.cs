using System.Data.Common;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Storage.Contracts;

/// <summary>
/// Writes a part of the configuration without a publish (spec STO §7.4), so that nothing another node wrote is lost: like a publish (CFG §7.1), the
/// node is up to date before the module checks, and nobody else has written the part when the transaction commits.
/// </summary>
public interface IConfigurationWriter
{
    /// <summary>
    /// Runs <paramref name="write"/>: it checks against what the module has in memory, writes on the given connection, commits with
    /// <see cref="IConfigurationWrite.CommitAsync"/> and only then changes the memory. It runs again, three times at most, when another node wrote
    /// the part meanwhile, so it must not do anything before the commit that it cannot do again. One write of a part at a time.
    /// </summary>
    /// <typeparam name="T">What the write answers.</typeparam>
    /// <param name="part">The part (<see cref="ConfigurationParts"/>).</param>
    /// <param name="write">The check, the write and what follows the commit. Without a commit nothing is written.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// The answer of <paramref name="write"/>; <c>storage.unavailable</c> when this node cannot read what another one wrote;
    /// <c>common.version.conflict</c> (409) when another node came first every time; <c>storage.write.busy</c> (409) when the database ended the
    /// transaction because of another one (<see cref="WriteCollision"/>).
    /// </returns>
    Task<Result<T>> WriteAsync<T>(string part, Func<IConfigurationWrite, CancellationToken, Task<Result<T>>> write, CancellationToken ct);
}

/// <summary>One attempt of a write (<see cref="IConfigurationWriter"/>).</summary>
public interface IConfigurationWrite
{
    /// <summary>Gets the connection to the configuration database.</summary>
    DbConnection Connection { get; }

    /// <summary>Gets the transaction everything is written in.</summary>
    DbTransaction Transaction { get; }

    /// <summary>Commits, unless another node wrote the part since the check: then it throws, and the whole write runs again.</summary>
    /// <param name="ct">Cancellation (until the commit begins).</param>
    /// <returns>A task.</returns>
    Task CommitAsync(CancellationToken ct);
}
