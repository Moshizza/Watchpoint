using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Commands.Internal;

/// <summary>What <see cref="ClientKeyReader"/> needs of a <c>command.requested</c> record; the names are those of <see cref="Command"/>.</summary>
internal sealed record RequestedKey(CommandId Id, CommandIssuer Issuer, DateTimeOffset RequestedAt, string? ClientCommandId = null, string? ClientContent = null);

/// <summary>
/// Reads the client keys of the idempotency window from the log (spec CMD §8.2): once at the start of the node, in the background, and again
/// what a stored snapshot skipped. It goes on until it succeeds. The keys of the groups are read with them.
/// </summary>
internal sealed class ClientKeyReader(CommandDirectory directory, Groups.GroupClientKeys groups, IEventLogReader reader, ILogConsumerFactory consumers,
    ILogRecordTypeRegistry registry, CommandsOptions options, TimeProvider time, ILogger<ClientKeyReader> logger, IEventLogIdentity? identity = null) : BackgroundService
{
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>A reading that has not succeeded for so long is told, and again after as long.</summary>
    internal static readonly TimeSpan TellAfter = TimeSpan.FromMinutes(1);

    /// <summary>So many parts of the log are read at once: the log server searches all records of the window for the commands (CMD §8.2 has the times).</summary>
    internal const int MaxParts = 4;

    private const int BatchSize = 1_000;
    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(100);

    // The clock of the log is another one.
    private static readonly TimeSpan _readBack = TimeSpan.FromMinutes(1);
    private static readonly string[] _kinds = [CommandRecordKinds.Requested];
    private long _began;
    private long _told;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Hosted services start one after the other.
        await Task.Yield();
        try
        {
            while (true)
            {
                await directory.Keys.Wanted.WaitAsync(stoppingToken).ConfigureAwait(false);
                await ReadUntilCompleteAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Node stopping.
        }
    }

    private async Task ReadUntilCompleteAsync(CancellationToken ct)
    {
        _began = time.GetTimestamp();
        Interlocked.Exchange(ref _told, _began);
        while (!directory.Keys.IsComplete)
        {
            if (await ReadAsync(ct).ConfigureAwait(false) is { } keys)
            {
                var elapsed = (long)time.GetElapsedTime(_began).TotalMilliseconds;
                CommandsLog.KeysRead(logger, keys, elapsed);
            }
        }
    }

    /// <summary>One reading, up to the end the log has now: everything acknowledged before is in it.</summary>
    /// <returns>How many keys were read; <see langword="null"/>: the log was replaced meanwhile, and it does not count.</returns>
    private async Task<int?> ReadAsync(CancellationToken ct)
    {
        var (read, stream) = directory.Keys.Begin();
        var generation = identity?.Generation(LogStream.Log) ?? 0;
        var (from, end) = await UntilAnsweredAsync(() => RangeAsync(read, ct), ct).ConfigureAwait(false);
        var keys = await Task.WhenAll(Parts(from, end).Select(part => ReadPartAsync(part.From, part.To, generation, ct))).ConfigureAwait(false);
        return !keys.Contains(null) && directory.Keys.End(stream, end) ? keys.Sum() : null;
    }

    /// <summary>What is to be read; the keys of the groups are read here.</summary>
    private async Task<(long From, long End)> RangeAsync(long read, CancellationToken ct)
    {
        if (read < 0)
        {
            try
            {
                await groups.CatchUpAsync(ct).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                // A group record that cannot be read must not hold back the single commands. GroupFollower names it, and a group with a key is refused.
            }
        }

        var end = await reader.GetRecoverySequenceAsync(LogStream.Log, ct).ConfigureAwait(false);
        var since = time.GetUtcNow() - options.IdempotencyWindow - _readBack;
        var first = await reader.FindSequenceAsync(LogStream.Log, null, since, end, ct).ConfigureAwait(false);
        return (Math.Max(read + 1, first ?? (end + 1)), end);
    }

    /// <summary>Cuts the range into at most <see cref="MaxParts"/> parts: each begins right after the one before.</summary>
    private static IEnumerable<(long From, long To)> Parts(long from, long end)
    {
        var length = Math.Max(end - from + 1, 0);
        var parts = Math.Min(length, MaxParts);
        for (var i = 0; i < parts; i++)
        {
            yield return (from + (length * i / parts), from + (length * (i + 1) / parts) - 1);
        }
    }

    /// <summary>Reads one part. When the log breaks off, it alone goes on after what it has.</summary>
    /// <returns>The number of keys, or <see langword="null"/>: the log was replaced meanwhile.</returns>
    private async Task<int?> ReadPartAsync(long from, long to, int generation, CancellationToken ct)
    {
        var keys = 0;
        return await UntilAnsweredAsync<int?>(
            async () =>
            {
                await foreach (var batch in consumers.FollowAsync(LogStream.Log, _kinds, from, BatchSize, _poll, ct).ConfigureAwait(false))
                {
                    if (batch.Generation != generation)
                    {
                        return null;
                    }

                    keys += batch.Records.Count(record => record.Sequence <= to && Remember(record));
                    from = Math.Max(from, batch.Position + 1);
                    if (from > to)
                    {
                        break;
                    }
                }

                return keys;
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Does it again until the log answers, and tells when that takes long.</summary>
    private async Task<T> UntilAnsweredAsync<T>(Func<Task<T>> read, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                return await read().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is PipelineException or InvalidOperationException)
            {
                // At the start of a node the log is not there yet. The parts share the message.
                var told = Interlocked.Read(ref _told);
                if (time.GetElapsedTime(told) >= TellAfter && Interlocked.CompareExchange(ref _told, time.GetTimestamp(), told) == told)
                {
                    var seconds = (long)time.GetElapsedTime(_began).TotalSeconds;
                    CommandsLog.KeysNotRead(logger, ex, seconds);
                }

                await Task.Delay(RetryDelay, time, ct).ConfigureAwait(false);
            }
        }
    }

    private bool Remember(LogRecord record)
    {
        if (!registry.CanRead(record))
        {
            return false;
        }

        try
        {
            if (record.Envelope.Body.Deserialize(CommandRecordCodec.Info<RequestedKey>()) is not { ClientCommandId: { } key } command)
            {
                return false;
            }

            directory.Reserve(command.Issuer.Identity, key, command.Id, command.RequestedAt, command.ClientContent);
            return true;
        }
        catch (JsonException ex)
        {
            // It would fail again at every attempt, and hold back all commands.
            CommandsLog.GroupRecordUnreadable(logger, ex, record.Envelope.Kind, record.Sequence);
            return false;
        }
    }
}
