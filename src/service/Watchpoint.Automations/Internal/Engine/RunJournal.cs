using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>The log of the runs is another one than the engine read so far: the engine starts again.</summary>
internal sealed class JournalReplacedException() : Exception("The log of the automation runs was replaced.");

/// <summary>
/// Reads and writes <c>WP_AUT</c> (spec AUT §7.1). Every node follows it. The engine applies what it writes at once, and first what others wrote before it, so the
/// state is always that of the records in their order.
/// </summary>
/// <param name="store">The runs.</param>
/// <param name="writer">Writes the log.</param>
/// <param name="reader">Reads it.</param>
/// <param name="registry">The record kinds.</param>
/// <param name="identity">Which log it is.</param>
/// <param name="snapshots">The stored snapshot.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
internal sealed class RunJournal(RunStore store, IEventLogWriter writer, IEventLogReader reader, ILogRecordTypeRegistry registry, IEventLogIdentity identity,
    IEngineSnapshotStore snapshots, TimeProvider time, ILogger<RunJournal> logger) : IDisposable
{
    private static readonly TimeSpan _retry = TimeSpan.FromSeconds(1);
    private readonly SemaphoreSlim _applying = new(1, 1);
    private bool _loaded;
    private long _saved = -1;

    /// <summary>
    /// Gets the time before which nothing of a run is certain: records of runs that began earlier may be gone, because the log was replaced or because it had to
    /// drop records nobody had read.
    /// </summary>
    public DateTimeOffset? UncertainBefore { get; private set; }

    /// <summary>Brings the runs up to the end of the log, from the snapshot the first time.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    /// <exception cref="PipelineException">The log does not answer.</exception>
    public async Task CatchUpAsync(CancellationToken ct)
    {
        await _applying.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await CatchUpCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _applying.Release();
        }
    }

    /// <summary>Appends a record, waiting for the log as long as it takes, and applies it.</summary>
    /// <typeparam name="T">The type of the body.</typeparam>
    /// <param name="kind">The kind.</param>
    /// <param name="body">The body.</param>
    /// <param name="automation">The automation it is about.</param>
    /// <param name="run">The run it is about.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The id of the record. What it says holds only when the state shows it: another record may have been first.</returns>
    /// <exception cref="JournalReplacedException">The log is another one now.</exception>
    public async Task<Guid> AppendAsync<T>(string kind, T body, AutomationId? automation, AutomationRunId? run, CancellationToken ct)
    {
        var now = time.UtcNowMs();
        return await WriteAsync(Envelope(Guid.CreateVersion7(now), kind, now, body, automation, run), ct).ConfigureAwait(false);
    }

    /// <summary>Appends the request of somebody who starts an automation by hand; the id of the record is that of the run, as for a trigger.</summary>
    /// <param name="run">The run.</param>
    /// <param name="body">The request.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="script">The script that led to it.</param>
    /// <returns>A task.</returns>
    public Task AskAsync(AutomationRunId run, StartRequestedBody body, CancellationToken ct, ScriptCause? script = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return WriteAsync(Envelope(run.Value, AutomationRecords.StartRequested, body.At, body, body.Automation, run, script), ct);
    }

    private LogEnvelope Envelope<T>(Guid id, string kind, DateTimeOffset at, T body, AutomationId? automation, AutomationRunId? run, ScriptCause? script = null) => new(id, kind, at, null, 0, null, null,
        automation is { } origin ? new RecordOrigin(RecordOriginType.Automation, origin.Value) : RecordOrigin.System, new RecordCorrelation(AutomationRun: run, Script: script),
        registry.SerializeBody(kind, body));

    private async Task<Guid> WriteAsync(LogEnvelope envelope, CancellationToken ct)
    {
        var sequence = await AppendAsync(envelope, ct).ConfigureAwait(false);
        await _applying.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var position = store.Position;
            if (sequence == position + 1)
            {
                registry.TryGetSchemaVersion(envelope.Kind, out var schema);
                store.Apply(new LogRecord(sequence, envelope) { SchemaVersion = schema }, registry);
            }
            else if (sequence > position)
            {
                await RetryAsync(() => ReadAsync(ct), ct).ConfigureAwait(false);
            }
            else if (!store.Has(sequence, envelope.Id) && await identity.CheckAsync(LogStream.Aut, null, ct).ConfigureAwait(false) != store.Generation)
            {
                throw new JournalReplacedException();
            }
        }
        finally
        {
            _applying.Release();
        }

        return envelope.Id;
    }

    /// <summary>Stores the snapshot when something changed since the last one.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task SaveAsync(CancellationToken ct)
    {
        var snapshot = store.Snapshot();
        if (snapshot.Position == _saved)
        {
            return;
        }

        await snapshots.SaveAsync(snapshot, ct).ConfigureAwait(false);
        _saved = snapshot.Position;
    }

    /// <inheritdoc />
    public void Dispose() => _applying.Dispose();

    private async Task CatchUpCoreAsync(CancellationToken ct)
    {
        if (!_loaded)
        {
            if (await snapshots.LoadAsync(ct).ConfigureAwait(false) is { } stored)
            {
                store.Load(stored);
                await CheckForGapAsync(ct).ConfigureAwait(false);
            }
            else
            {
                store.Restart(identity.Generation(LogStream.Aut));
            }

            _loaded = true;
        }

        var generation = identity.Generation(LogStream.Aut);
        if (generation != store.Generation)
        {
            store.Restart(generation);
        }

        if (identity.ReplacedAt(LogStream.Aut) is { } replaced && !(replaced < UncertainBefore))
        {
            UncertainBefore = replaced;
        }

        await ReadAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The oldest record there is comes after the next one wanted: the log was full, or the snapshot is older than its records live.</summary>
    private async Task CheckForGapAsync(CancellationToken ct)
    {
        if (store.Generation != identity.Generation(LogStream.Aut))
        {
            return;
        }

        await foreach (var first in reader.ReadGlobalAsync(LogStream.Aut, 1, ct).ConfigureAwait(false))
        {
            if (first.Sequence > store.Position + 1)
            {
                AutomationsLog.RecordsMissing(logger, store.Position + 1, first.Sequence);
                UncertainBefore = time.GetUtcNow();
            }

            break;
        }
    }

    private async Task ReadAsync(CancellationToken ct)
    {
        await foreach (var record in reader.ReadGlobalAsync(LogStream.Aut, store.Position + 1, ct).ConfigureAwait(false))
        {
            store.Apply(record, registry);
        }
    }

    private async Task<long> AppendAsync(LogEnvelope envelope, CancellationToken ct)
    {
        long sequence = 0;
        await RetryAsync(async () => sequence = await writer.AppendGlobalAsync(LogStream.Aut, envelope, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return sequence;
    }

    /// <summary>Nothing goes on that is not in the log: the engine waits for it. The same record is sent again, so it is there once.</summary>
    private async Task RetryAsync(Func<Task> work, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await work().ConfigureAwait(false);
                return;
            }
            catch (PipelineException ex) when (ex.Error.Code.Value == PipelineErrors.LogUnavailableCode)
            {
                AutomationsLog.WaitingForLog(logger, ex.Error.Code.Value);
                await Task.Delay(_retry, time, ct).ConfigureAwait(false);
            }
        }
    }
}
