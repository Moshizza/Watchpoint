using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Internal;

/// <summary>Direct writes of the configuration (spec STO §7.4).</summary>
internal sealed class ConfigurationWriter(IConfigurationRevisions revisions, IStoreConnectionFactory connections, ILogger<ConfigurationWriter> logger)
    : IConfigurationWriter, IDisposable
{
    /// <summary>How often a write is tried when other nodes write the same part.</summary>
    public const int MaxAttempts = 3;

    // One at a time also on a node of its own; and in a cluster a queue here is no reason to give up on the part.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var gate in _gates.Values)
        {
            gate.Dispose();
        }
    }

    /// <inheritdoc />
    public async Task<Result<T>> WriteAsync<T>(string part, Func<IConfigurationWrite, CancellationToken, Task<Result<T>>> write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        var gate = _gates.GetOrAdd(part, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                if (await TryAsync(part, write, ct).ConfigureAwait(false) is { } done)
                {
                    return done.Result;
                }

                StorageLog.WriteAgain(logger, part, attempt);
            }

            return Error.Create(ErrorKind.Conflict, CommonErrorCodes.VersionConflict.Value, ("part", part));
        }
        catch (ConfigurationNotCurrentException ex)
        {
            StorageLog.WriteRefused(logger, ex, part);
            return StorageErrors.Unavailable("configuration");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>One attempt.</summary>
    /// <returns>The answer, or <see langword="null"/> when another node wrote the part meanwhile.</returns>
    private async Task<Done<T>?> TryAsync<T>(string part, Func<IConfigurationWrite, CancellationToken, Task<Result<T>>> write, CancellationToken ct)
    {
        using var current = await revisions.CatchUpAsync([part], ct).ConfigureAwait(false);
        var connection = await connections.OpenConnectionAsync(StoreKind.Configuration, ct).ConfigureAwait(false);
        await using var closing = connection.ConfigureAwait(false);
        var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await using var ending = transaction.ConfigureAwait(false);
        var attempt = new Attempt(connection, transaction, current);
        try
        {
            var result = await write(attempt, ct).ConfigureAwait(false);
            if (attempt.Committed)
            {
                current.InForce(part);
            }

            return new Done<T>(result);
        }
        catch (MovedException)
        {
            return null;
        }
        catch (Exception ex) when ((!attempt.Committing || WriteCollision.Is(ex)) && ex is not OperationCanceledException)
        {
            // A key that another node took a moment ago, a row it deleted: then the check has to see it. Any other failure is what it is.
            await transaction.DisposeAsync().ConfigureAwait(false);
            if (await HaveMovedAsync(current, ct).ConfigureAwait(false))
            {
                return null;
            }

            if (WriteCollision.Is(ex))
            {
                StorageLog.WriteCollided(logger, ex, part);
                return new Done<T>(StorageErrors.WriteBusy());
            }

            throw;
        }
    }

    private static async Task<bool> HaveMovedAsync(IPublishRevisions current, CancellationToken ct)
    {
        try
        {
            return await current.HaveMovedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return false; // The first failure counts.
        }
    }

    private sealed record Done<T>(Result<T> Result);

    private sealed class Attempt(DbConnection connection, DbTransaction transaction, IPublishRevisions current) : IConfigurationWrite
    {
        public DbConnection Connection => connection;

        public DbTransaction Transaction => transaction;

        /// <summary>
        /// From here on the write may be there, unless the database itself says that it ended it: it is not run again, and its own revision is not taken for the one of
        /// another node.
        /// </summary>
        public bool Committing { get; private set; }

        public bool Committed { get; private set; }

        public async Task CommitAsync(CancellationToken ct)
        {
            // What the module wrote is locked from its first write on (the trigger), so nobody can come in between now.
            if (!await current.AreCurrentAsync(connection, transaction, ct).ConfigureAwait(false))
            {
                throw new MovedException();
            }

            ct.ThrowIfCancellationRequested();
            Committing = true;
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            Committed = true;
        }
    }

    /// <summary>Another node wrote the part since the check.</summary>
    private sealed class MovedException() : Exception("Another node wrote the same part of the configuration meanwhile.");
}
