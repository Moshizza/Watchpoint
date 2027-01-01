using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>
/// Keeps what a site knows about its licence (spec LIC §7.7), signed with a key of the vault: one row that the nodes share, a file of each node, and a copy in
/// the bootstrap secrets of each node. Every change reads all of them, merges them and writes them again. Only a copy that was changed is tampering;
/// one that is missing or older is made good from the others.
/// </summary>
internal sealed class LicenceRecords(IDbContextFactory<LicensingDbContext> dbFactory, LicensingOptions options, RecordKeys keys, TrustedKeys trusted, TimeProvider time,
    ILogger<LicenceRecords> logger, IMachineRun? machine = null, IAuditSink? audit = null) : IDisposable
{
    private const int RowId = 1;
    private const int Attempts = 5;
    private const string SitePurpose = "site";
    private const string NodePurpose = "node";

    private static readonly TimeSpan _keepEvery = TimeSpan.FromDays(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeSpan _off;
    private int? _resets;
    private SiteRecord? _kept;
    private RecordKey? _keyKept;
    private StoredStatus? _status;

    /// <summary>Gets the time of the licence.</summary>
    public LicenceClock Clock { get; } = new(time, machine ?? new MachineRun());

    /// <summary>Called between the read and the write of the row, for tests of what another node does meanwhile.</summary>
    public Func<Task>? BeforeWrite { get; set; }

    public void Dispose() => _gate.Dispose();

    /// <summary>The time goes on, and everything that is kept is checked.</summary>
    /// <returns>The record after it.</returns>
    public Task<SiteRecord> CheckAsync(CancellationToken ct) => UpdateAsync(static record => record, ct);

    /// <summary>A licence is the current one (<see cref="SiteRecord.Accept"/>).</summary>
    /// <returns>Whether it put right a time that was ahead.</returns>
    public async Task<bool> AcceptAsync(LicencePayload licence, CancellationToken ct)
    {
        // Nobody imports a licence before it was issued.
        Clock.Learn(licence.IssuedAt);
        var before = 0;
        var after = await UpdateAsync(
            record =>
            {
                before = record.Resets;
                return record.Accept(licence, Cut(time.GetUtcNow()));
            },
            ct).ConfigureAwait(false);
        return after.Resets > before;
    }

    /// <summary>The portal accepted a check-in, which it does only from a clock that is right.</summary>
    /// <returns>The time of the check-in, as the licence counts it.</returns>
    public async Task<DateTimeOffset> CheckedInAsync(CancellationToken ct)
    {
        Clock.Confirm();
        return (await UpdateAsync(static record => record with { Validated = record.Time }, ct).ConfigureAwait(false)).Time;
    }

    /// <summary>Changes the record. What another node writes meanwhile is read again, and the change is made on that.</summary>
    /// <param name="change">The change; it can be called more than once.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The record as it was written.</returns>
    public async Task<SiteRecord> UpdateAsync(Func<SiteRecord, SiteRecord> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await UpdateOnceAsync(change, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt < Attempts && ex is DbUpdateException or StorageException)
                {
                    // Another node wrote the row since it was read.
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The last evaluation of this node, also without the database.</summary>
    public StoredStatus? ReadStatus()
    {
        if (keys.Local is { } key && Open(ReadFile(), key, NodePurpose, LicensingJsonContext.Default.NodeRecord) is { } node && IsOwn(node))
        {
            return _status = node.Status;
        }

        return keys.ReadRecord() is null ? _status = OldRecords.ReadStatus(options.LastStatusFilePath) : null;
    }

    /// <summary>Keeps the evaluation that belongs to a record that was written.</summary>
    public async Task KeepStatusAsync(SiteRecord record, StoredStatus status, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _status = status;
            WriteFile(record, await keys.CurrentAsync(ct).ConfigureAwait(false));
        }
        finally
        {
            _gate.Release();
        }
    }

    // PostgreSQL keeps microseconds, and the time is compared with what it gives back.
    private static DateTimeOffset Cut(DateTimeOffset at) => at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMicrosecond));

    private async Task<SiteRecord> UpdateOnceAsync(Func<SiteRecord, SiteRecord> change, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Records.AsTracking().FirstOrDefaultAsync(r => r.Id == RowId, ct).ConfigureAwait(false);
        var (loaded, started) = await LoadAsync(db, row, ct).ConfigureAwait(false);
        var before = loaded.Resets;
        var record = change(loaded);
        record = record with { Count = record.Count + 1 };
        var key = await keys.CurrentAsync(ct).ConfigureAwait(false);
        var text = JsonSerializer.Serialize(SignedText.Sign(key, SitePurpose, JsonSerializer.Serialize(record, LicensingJsonContext.Default.SiteRecord)),
            LicensingJsonContext.Default.SignedText);
        if (row is null)
        {
            db.Records.Add(new LicenceRecordRow { Id = RowId, Count = record.Count, Document = text });
        }
        else
        {
            (row.Count, row.Document) = (record.Count, text);
        }

        if (BeforeWrite is { } pause)
        {
            await pause().ConfigureAwait(false);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (record.Resets > before)
        {
            Clock.Reset();
        }

        (_off, _resets) = (TimeSpan.Zero, record.Resets);
        WriteFile(record, key);
        await KeepAsync(record, key, ct).ConfigureAwait(false);
        if (started is not null)
        {
            await TellAsync(started, ct).ConfigureAwait(false);
        }

        return record;
    }

    /// <summary>One record of everything that is kept, at the time it is now.</summary>
    /// <returns>The record, and why it starts anew when it does.</returns>
    private async Task<(SiteRecord Record, string? Started)> LoadAsync(LicensingDbContext db, LicenceRecordRow? row, CancellationToken ct)
    {
        var (site, siteFault) = await OpenAsync(row?.Document, SitePurpose, LicensingJsonContext.Default.SiteRecord, ct).ConfigureAwait(false);
        if (row is not null && siteFault == Fault.None && (site is null || site.Count != row.Count))
        {
            (site, siteFault) = (null, Fault.Changed);
        }

        var (node, nodeFault) = await OpenAsync(ReadFile(), NodePurpose, LicensingJsonContext.Default.NodeRecord, ct).ConfigureAwait(false);
        if (node is not null && !IsOwn(node))
        {
            // The machine was made from the image of another one, or this node was another one before.
            node = null;
        }

        var kept = keys.ReadRecord();
        var copies = new[] { site, node?.Site, kept }.OfType<SiteRecord>().ToList();
        var own = copies.Where(c => c.Site == options.SiteId).ToList();
        var changed = siteFault == Fault.Changed || nodeFault == Fault.Changed;
        var system = Cut(time.GetUtcNow());
        string? started = null;
        var record = own.Count > 0 ? own.Aggregate(SiteRecord.Merge) : null;
        var lost = false;

        // A node that has none of its own yet reads what an older version left with it.
        var files = node is null && kept is null ? OldRecords.Read(options) : null;
        if (record is null)
        {
            lost = !changed && (siteFault == Fault.UnknownKey || nodeFault == Fault.UnknownKey || copies.Count > 0 || await keys.WereUsedAsync(ct).ConfigureAwait(false));
            var (taken, found, tampered) = await OldRecords.TakeOverAsync(db, files ?? OldRecords.Read(options), system, trusted, ct).ConfigureAwait(false);
            record = taken with { Site = options.SiteId };
            changed |= tampered;
            started = changed ? "changed" : lost ? "lost" : found ? "update" : null;
        }
        else if (files is not null)
        {
            record = record with
            {
                Time = files.Clock is { } clock && clock.Resets == record.Resets && clock.MaxSeenUtc > record.Time ? clock.MaxSeenUtc : record.Time,
                TrialStart = files.Trial is { } trial && trial.StartedAt < record.TrialStart ? trial.StartedAt : record.TrialStart,
            };
            if (system - record.Time > _keepEvery && record.ComeBack() is var back && back != record)
            {
                // Only the database knows the site, and what it knows is old.
                (record, started) = (back, "restored");
            }
        }

        var memory = node is not null && node.Site.Resets == record.Resets ? node.Clock : files?.Clock is { } old && old.Resets == record.Resets ? old.Clock : null;
        Clock.Start(record.Time, memory);
        if (_resets is { } known && record.Resets > known)
        {
            // Another node put the time right.
            Clock.Reset(record.Time);
        }

        _resets = record.Resets;

        Clock.Learn(record.Time);
        _off += Clock.TakeLeap();
        record = record.Pass(options.NodeId, Later(Cut(Clock.Now), record.Time), _off);
        if (changed)
        {
            record = record.Raise(LicenceIssueKind.Tampered, Findings.Grace[LicenceIssueKind.Tampered]);
        }

        if (lost)
        {
            record = record.Raise(LicenceIssueKind.RecordsLost, Findings.Grace[LicenceIssueKind.RecordsLost]);
        }

        return (record, started);
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private enum Fault
    {
        None,
        Changed,
        UnknownKey,
    }

    private async Task<(T? Value, Fault Fault)> OpenAsync<T>(string? text, string purpose, JsonTypeInfo<T> type, CancellationToken ct)
        where T : class
    {
        if (text is null)
        {
            return (null, Fault.None);
        }

        if (Parse(text, LicensingJsonContext.Default.SignedText) is not { Key: not null, Text: not null, Signature: not null } signed)
        {
            // A file can be damaged by its disk; it is then as good as gone.
            return (null, purpose == SitePurpose ? Fault.Changed : Fault.None);
        }

        if (await keys.FindAsync(signed.Key, purpose == SitePurpose, ct).ConfigureAwait(false) is not { } key)
        {
            return (null, Fault.UnknownKey);
        }

        return Open(text, key, purpose, type) is { } value ? (value, Fault.None) : (null, Fault.Changed);
    }

    private static T? Open<T>(string? text, RecordKey key, string purpose, JsonTypeInfo<T> type)
        where T : class =>
        text is not null && Parse(text, LicensingJsonContext.Default.SignedText) is { Key: not null, Text: not null, Signature: not null } signed
            && signed.Key == key.Id && signed.Verifies(key, purpose) ? Parse(signed.Text, type) : null;

    private static T? Parse<T>(string text, JsonTypeInfo<T> type)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(text, type);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool IsOwn(NodeRecord node) => node.Node == options.NodeId;

    private string? ReadFile()
    {
        try
        {
            return File.Exists(options.RecordFilePath) ? File.ReadAllText(options.RecordFilePath) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The row is what counts: a disk that is full or read-only is logged, and the next write tries again.
    private void WriteFile(SiteRecord record, RecordKey key)
    {
        try
        {
            var text = JsonSerializer.Serialize(new NodeRecord(options.NodeId, record, Clock.Keep(), _status), LicensingJsonContext.Default.NodeRecord);
            AtomicFile.Write(options.RecordFilePath, JsonSerializer.Serialize(SignedText.Sign(key, NodePurpose, text), LicensingJsonContext.Default.SignedText));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LicensingLog.StateNotStored(logger, ex);
        }
    }

    // The bootstrap secrets hold what the node cannot start without: they are written when something changed, and once a day.
    private async Task KeepAsync(SiteRecord record, RecordKey key, CancellationToken ct)
    {
        try
        {
            if (_keyKept != key && await keys.KeepAsync(ct).ConfigureAwait(false))
            {
                _keyKept = key;
            }

            if (_kept is not { } last || record.Time - last.Time >= _keepEvery || record.Resets != last.Resets || record.TrialStart != last.TrialStart
                || record.LastIssued != last.LastIssued || record.Validated != last.Validated || !record.Findings.SequenceEqual(last.Findings))
            {
                _kept = keys.WriteRecord(record) ? record : _kept;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LicensingLog.StateNotStored(logger, ex);
        }
    }

    private async Task TellAsync(string reason, CancellationToken ct)
    {
        LicensingLog.RecordsStarted(logger, options.NodeId, reason);
        if (audit is null)
        {
            return;
        }

        using var details = JsonDocument.Parse(new System.Text.Json.Nodes.JsonObject { ["node"] = options.NodeId, ["reason"] = reason }.ToJsonString());
        await audit.WriteAsync(new AuditRecord(new AuditAction("licence.recordsStarted"), AuditOutcome.Success, AuditActor.System("licensing"), [], null,
            details.RootElement.Clone(), AuditSeverity.Sensitive), ct).ConfigureAwait(false);
    }
}
