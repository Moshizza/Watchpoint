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
    ILogRecordTypeRegistry registry, CommandsOptions options, TimeProvider time, ILogger<ClientKeyReader> logger) : BackgroundService
{
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>A reading that has not succeeded for so long is told, and again after as long.</summary>
    internal static readonly TimeSpan TellAfter = TimeSpan.FromMinutes(1);

    private const int BatchSize = 1_000;
    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(100);

    // The clock of the log is another one.
    private static readonly TimeSpan _readBack = TimeSpan.FromMinutes(1);
    private static readonly string[] _kinds = [CommandRecordKinds.Requested];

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
        var began = time.GetTimestamp();
        var told = began;
        while (!directory.Keys.IsComplete)
        {
            try
            {
                var (keys, done) = await ReadAsync(ct).ConfigureAwait(false);
                if (done)
                {
                    var elapsed = (long)time.GetElapsedTime(began).TotalMilliseconds;
                    CommandsLog.KeysRead(logger, keys, elapsed);
                }
            }
            catch (Exception ex) when (ex is PipelineException or InvalidOperationException)
            {
                // At the start of a node the log is not there yet.
                if (time.GetElapsedTime(told) >= TellAfter)
                {
                    told = time.GetTimestamp();
                    var seconds = (long)time.GetElapsedTime(began).TotalSeconds;
                    CommandsLog.KeysNotRead(logger, ex, seconds);
                }

                await Task.Delay(RetryDelay, time, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>One reading, up to the end the log has now: everything acknowledged before is in it.</summary>
    /// <returns>How many keys were read; whether the reading counts.</returns>
    private async Task<(int Keys, bool Done)> ReadAsync(CancellationToken ct)
    {
        var (read, stream) = directory.Keys.Begin();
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
        var from = Math.Max(read + 1, first ?? (end + 1));
        var keys = from <= end ? await ReadAsync(from, end, ct).ConfigureAwait(false) : 0;
        return keys is { } count && directory.Keys.End(stream, end) ? (count, true) : (0, false);
    }

    /// <returns>The number of keys, or <see langword="null"/>: the log was replaced meanwhile.</returns>
    private async Task<int?> ReadAsync(long from, long end, CancellationToken ct)
    {
        var keys = 0;
        int? generation = null;
        await foreach (var batch in consumers.FollowAsync(LogStream.Log, _kinds, from, BatchSize, _poll, ct).ConfigureAwait(false))
        {
            if ((generation ??= batch.Generation) != batch.Generation)
            {
                return null;
            }

            keys += batch.Records.Count(Remember);
            if (batch.Position >= end)
            {
                break;
            }
        }

        return keys;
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
