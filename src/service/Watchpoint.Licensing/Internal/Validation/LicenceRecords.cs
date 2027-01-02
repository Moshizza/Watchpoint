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
    private readonly Guid _run = Guid.NewGuid();
    private (long First, long Last, TimeSpan Apart)? _other;
    private long? _wrote;
    private bool _started;
    private TimeSpan _off;
    private UnknownState? _unknown;
    private DateTimeOffset? _looked;
    private TimeSpan _leapt;
    private int? _resets;
    private NodeRecord? _kept;
    private RecordKey? _keyKept;
    private long _keyLooked;
    private StoredStatus? _status;
    private readonly HashSet<string> _damaged = new(StringComparer.Ordinal);

    /// <summary>Gets the time of the licence.</summary>
    public LicenceClock Clock { get; } = new(time, machine ?? new MachineRun());

    /// <summary>
    /// Gets whether another machine writes as this node (spec LIC §7): it still wrote some time after it was seen first. Once is no proof: an earlier run
    /// of this node may have written while it stopped.
    /// </summary>
    public bool OtherMachine => _other is { } other && other.Apart >= OtherApart && time.GetElapsedTime(other.Last) < _keepEvery;

    /// <summary>How long it must go on at least.</summary>
    public static readonly TimeSpan OtherApart = TimeSpan.FromMinutes(10);

    /// <summary>Called between the read and the write of the row, for tests of what another node does meanwhile.</summary>
    public Func<Task>? BeforeWrite { get; set; }

    public void Dispose() => _gate.Dispose();

    /// <summary>The time goes on, and everything that is kept is checked.</summary>
    /// <returns>The record after it.</returns>
    public Task<SiteRecord> CheckAsync(CancellationToken ct) => UpdateAsync(static record => record, ct);

    /// <summary>A licence is the current one (<see cref="SiteRecord.Accept"/>).</summary>
    /// <param name="licence">The licence.</param>
    /// <param name="row">Its row in the database.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it put right a time that was ahead.</returns>
    public async Task<bool> AcceptAsync(LicencePayload licence, Guid row, CancellationToken ct)
    {
        // Nobody imports a licence before it was issued.
        Clock.Learn(licence.IssuedAt);
        var before = 0;
        var after = await UpdateAsync(
            record =>
            {
                before = record.Resets;
                return record.Accept(licence, Cut(time.GetUtcNow()), row);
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

        return _status = keys.ReadRecord() is { } kept ? (IsOwn(kept) ? kept.Status : null) : OldRecords.ReadStatus(options.LastStatusFilePath);
    }

    /// <summary>Keeps the evaluation that belongs to a record that was written.</summary>
    public async Task KeepStatusAsync(SiteRecord record, StoredStatus status, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            (_status, _unknown) = (status, UnknownState.Evaluated(_unknown, Ran(record.Time)));
            var key = await keys.CurrentAsync(ct).ConfigureAwait(false);
            WriteFile(record, key);
            await KeepAsync(record, key, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The licence could not be evaluated. The time goes on all the same, with what this node has without the database.</summary>
    /// <returns>The record as it would be now, when the node has one; the time of the licence; and since when nothing is known.</returns>
    public async Task<(SiteRecord? Record, DateTimeOffset Now, UnknownState Unknown)> FailedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (file, key) = (ReadFile(), keys.Local);
            var opened = key is null ? null : Open(file, key, NodePurpose, LicensingJsonContext.Default.NodeRecord);
            var node = opened is not null && IsOwn(opened) ? opened : null;
            var kept = keys.ReadRecord();
            var record = Own(node?.Site, kept?.Site);
            Start(record, node, kept, record is null ? OldRecords.Read(options) : null);
            TakeLeap();
            var now = record is null ? Cut(Clock.Now) : Later(Cut(Clock.Now), record.Time);
            _unknown = UnknownState.Failed(_unknown, now, Ran(now));

            // A file that does not open stays as it is, for when it can be held against the others.
            if (key is not null && (file is null || opened is not null))
            {
                WriteFile(record, key);
            }

            KeepRecord(record);
            return (record?.Pass(options.NodeId, now, _off), now, _unknown);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void TakeLeap()
    {
        var leap = Clock.TakeLeap();
        (_off, _leapt) = (_off + leap, _leapt + leap);
    }

    // How long the node has run since it last looked whether the licence can be evaluated.
    private TimeSpan Ran(DateTimeOffset now)
    {
        var ran = now - (_looked ?? now) - _leapt;
        (_looked, _leapt) = (now, TimeSpan.Zero);
        return ran > TimeSpan.Zero ? ran : TimeSpan.Zero;
    }

    // PostgreSQL keeps microseconds, and the time is compared with what it gives back.
    private static DateTimeOffset Cut(DateTimeOffset at) => at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMicrosecond));

    private async Task<SiteRecord> UpdateOnceAsync(Func<SiteRecord, SiteRecord> change, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Records.AsTracking().FirstOrDefaultAsync(r => r.Id == RowId, ct).ConfigureAwait(false);
        var (loaded, started, damaged) = await LoadAsync(db, row, ct).ConfigureAwait(false);
        var before = loaded.Resets;
        var record = change(loaded);
        LookForOther(loaded);
        record = record with { Count = record.Count + 1, Runs = new Dictionary<string, Guid>(record.Runs, StringComparer.Ordinal) { [options.NodeId] = _run } };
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
        _wrote = time.GetTimestamp();
        if (record.Resets > before)
        {
            Clock.Reset(record.Time);
        }

        (_off, _resets) = (TimeSpan.Zero, record.Resets);
        WriteFile(record, key);
        await KeepAsync(record, key, ct).ConfigureAwait(false);
        if (started is not null)
        {
            LicensingLog.RecordsStarted(logger, options.NodeId, started);
            await TellAsync("licence.recordsStarted", "reason", started, ct).ConfigureAwait(false);
        }

        // Once, also when the disk does not let the file be made good.
        _damaged.IntersectWith(damaged);
        foreach (var copy in damaged.Where(_damaged.Add).ToList())
        {
            LicensingLog.RecordRepaired(logger, options.NodeId, copy);
            await TellAsync("licence.recordRepaired", "copy", copy, ct).ConfigureAwait(false);
        }

        return record;
    }

    /// <summary>One record of everything that is kept, at the time it is now.</summary>
    /// <returns>The record, why it starts anew when it does, and the copies that do not verify and are made good from another one.</returns>
    private async Task<(SiteRecord Record, string? Started, List<string> Damaged)> LoadAsync(LicensingDbContext db, LicenceRecordRow? row, CancellationToken ct)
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
        var foreign = new[] { site, node?.Site, kept?.Site }.Any(c => c is not null && c.Site != options.SiteId);
        var record = Own(site, node?.Site, kept?.Site);

        // While another copy is right, one that does not verify is made good and is no finding: a disk can change a bit as well.
        List<string> damaged = record is null ? [] : [.. new[] { (Name: SitePurpose, Fault: siteFault), (Name: NodePurpose, Fault: nodeFault) }.Where(c => c.Fault == Fault.Changed).Select(c => c.Name)];
        var changed = record is null && (siteFault == Fault.Changed || nodeFault == Fault.Changed);
        var system = Cut(time.GetUtcNow());
        string? started = null;
        var lost = false;

        // A node that has none of its own yet reads what an older version left with it.
        var files = node?.Site is null && kept?.Site is null ? OldRecords.Read(options) : null;
        if (record is null)
        {
            lost = !changed && (siteFault == Fault.UnknownKey || nodeFault == Fault.UnknownKey || foreign || await keys.WereUsedAsync(ct).ConfigureAwait(false));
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

        Start(record, node, kept, files);
        if (_resets is { } known && record.Resets > known)
        {
            // Another node put the time right.
            Clock.Reset(record.Time);
        }

        _resets = record.Resets;

        Clock.Learn(record.Time);
        TakeLeap();
        record = record.Pass(options.NodeId, Later(Cut(Clock.Now), record.Time), _off);
        if (changed)
        {
            record = record.Raise(LicenceIssueKind.Tampered, Findings.Grace[LicenceIssueKind.Tampered]);
        }

        if (lost)
        {
            record = record.Raise(LicenceIssueKind.RecordsLost, Findings.Grace[LicenceIssueKind.RecordsLost]);
        }

        return (record, started, damaged);
    }

    // Since this run wrote, only it writes as this node.
    private void LookForOther(SiteRecord loaded)
    {
        if (_wrote is not { } wrote || !loaded.Runs.TryGetValue(options.NodeId, out var run) || run == _run)
        {
            return;
        }

        // What is in the row now was written after this run wrote last, and nobody knows how long after.
        var before = OtherMachine;
        var now = time.GetTimestamp();
        _other = _other is { } other && time.GetElapsedTime(other.Last, now) < _keepEvery
            ? (other.First, now, time.GetElapsedTime(other.First, wrote))
            : (now, now, TimeSpan.Zero);
        if (OtherMachine && !before)
        {
            LicensingLog.OtherMachine(logger, options.NodeId);
        }
    }

    private SiteRecord? Own(params SiteRecord?[] copies)
    {
        var own = copies.OfType<SiteRecord>().Where(c => c.Site == options.SiteId).ToList();
        return own.Count == 0 ? null : own.Aggregate(SiteRecord.Merge);
    }

    // What the node kept of its own, once after its start.
    private void Start(SiteRecord? record, NodeRecord? node, NodeRecord? kept, OldFiles? files)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        var resets = record?.Resets ?? 0;
        var own = new[] { node, kept }.FirstOrDefault(n => n is not null && IsOwn(n) && (n.Site?.Resets ?? 0) == resets);
        var old = files?.Clock?.Resets == resets ? files.Clock : null;
        Clock.Start(record?.Time ?? own?.Clock.Licence ?? old?.MaxSeenUtc, own?.Clock ?? old?.Clock);
        _off = own?.Off ?? TimeSpan.Zero;
        _looked = own?.Clock.Licence;
        _unknown = new[] { node, kept }.Where(n => n is not null && IsOwn(n)).MaxBy(n => n!.Clock.Licence)?.Unknown;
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
    private void WriteFile(SiteRecord? record, RecordKey key)
    {
        try
        {
            var text = JsonSerializer.Serialize(Node(record), LicensingJsonContext.Default.NodeRecord);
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
            // A vault can be restored while the nodes run.
            if ((_keyKept != key || time.GetElapsedTime(_keyLooked) >= _keepEvery) && await keys.KeepAsync(ct).ConfigureAwait(false))
            {
                (_keyKept, _keyLooked) = (key, time.GetTimestamp());
            }

            KeepRecord(record);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LicensingLog.StateNotStored(logger, ex);
        }
    }

    private NodeRecord Node(SiteRecord? record) => new(options.NodeId, record, Clock.Keep(), _status, _off, _unknown);

    private void KeepRecord(SiteRecord? record)
    {
        var now = Node(record);
        if (_kept is { } last && now.Clock.Licence - last.Clock.Licence < _keepEvery && (now.Unknown is null) == (last.Unknown is null) && now.Unknown?.Over == last.Unknown?.Over && Same(record, last.Site))
        {
            return;
        }

        try
        {
            _kept = keys.WriteRecord(now) ? now : _kept;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LicensingLog.StateNotStored(logger, ex);
        }

        static bool Same(SiteRecord? a, SiteRecord? b) => ReferenceEquals(a, b) || (a is not null && b is not null && a.Resets == b.Resets && a.TrialStart == b.TrialStart && a.TrialPaused == b.TrialPaused
            && a.LastIssued == b.LastIssued && a.Validated == b.Validated && a.Current == b.Current && a.CurrentRow == b.CurrentRow && a.Findings.SequenceEqual(b.Findings));
    }

    private async Task TellAsync(string action, string name, string value, CancellationToken ct)
    {
        if (audit is null)
        {
            return;
        }

        using var details = JsonDocument.Parse(new System.Text.Json.Nodes.JsonObject { ["node"] = options.NodeId, [name] = value }.ToJsonString());
        await audit.WriteAsync(new AuditRecord(new AuditAction(action), AuditOutcome.Success, AuditActor.System("licensing"), [], null,
            details.RootElement.Clone(), AuditSeverity.Sensitive), ct).ConfigureAwait(false);
    }
}
