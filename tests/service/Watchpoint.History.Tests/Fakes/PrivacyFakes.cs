using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Tests.Fakes;

/// <summary>Days to purge, each with its references and the rows a purge changes.</summary>
internal sealed class FakePrivacyStore : IHistoryPrivacyStore
{
    public SortedDictionary<DateOnly, (string[] References, long Rows)> Days { get; } = [];

    public DateTimeOffset? FirstPurge { get; set; }

    public bool Busy { get; set; }

    public DateOnly? FailsOn { get; set; }

    /// <summary>The limits of the last plan that come before the one of the personal data.</summary>
    public IReadOnlyDictionary<string, DateOnly>? Sooner { get; private set; }

    /// <summary>Called while a day is purged.</summary>
    public Action<DateOnly>? Purging { get; set; }

    public List<DateOnly> Purged { get; } = [];

    public Dictionary<string, string> Pseudonyms { get; } = new(StringComparer.Ordinal);

    public HashSet<HistoryPersonalField> Fields { get; } = [];

    public List<DateTimeOffset> Counted { get; } = [];

    public Task<IHistoryPurgeSession?> TryBeginPurgeAsync(CancellationToken ct) => Task.FromResult<IHistoryPurgeSession?>(Busy ? null : new Session(this));

    public Task<IReadOnlyDictionary<string, long>> CountPersonalRowsAsync(DateTimeOffset before, IReadOnlyCollection<HistoryPersonalField> fields, CancellationToken ct)
    {
        Counted.Add(before);
        return Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long> { ["events"] = Days.Values.Sum(d => d.Rows) });
    }

    /// <summary>The days of the person, in the order to erase them.</summary>
    public List<HistoryPurgeDay> PersonDays { get; } = [];

    /// <summary>Called before a day is erased.</summary>
    public Action<HistoryPurgeDay>? Erasing { get; set; }

    public List<(HistoryPurgeDay Day, string Pseudonym)> Erased { get; } = [];

    public int DroppedForgotten { get; private set; }

    public Task<HistorySubject> FindSubjectAsync(string person, IReadOnlyCollection<HistoryPersonalField> fields, int sample, CancellationToken ct) =>
        throw new NotSupportedException();

    public IAsyncEnumerable<HistorySubjectRow> ReadSubjectAsync(string person, CancellationToken ct) => throw new NotSupportedException();

    public Task<IHistoryEraseSession> BeginEraseAsync(string person, IReadOnlyCollection<HistoryPersonalField> fields, CancellationToken ct) =>
        Task.FromResult<IHistoryEraseSession>(new EraseSession(this, person));

    private sealed class EraseSession(FakePrivacyStore store, string person) : IHistoryEraseSession
    {
        public IReadOnlyList<HistoryPurgeDay> Days { get; } = [.. store.PersonDays];

        public async Task<long> EraseDayAsync(
            HistoryPurgeDay day, Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms, CancellationToken ct)
        {
            store.Erasing?.Invoke(day);
            store.Erased.Add((day, (await pseudonyms([person], ct))[person]));
            store.PersonDays.Remove(day);
            return 2;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Session(FakePrivacyStore store) : IHistoryPurgeSession
    {
        public Task AddPersonalFieldsAsync(IReadOnlyCollection<HistoryPersonalField> fields, CancellationToken ct)
        {
            store.Fields.UnionWith(fields);
            return Task.CompletedTask;
        }

        public Task<HistoryPurgePlan> PlanAsync(DateOnly before, IReadOnlyDictionary<string, DateOnly> sooner, CancellationToken ct)
        {
            store.Sooner = sooner;
            return Task.FromResult(new HistoryPurgePlan([.. store.Days.Keys.Where(d => d < before).Select(d => new HistoryPurgeDay("events", d))], store.FirstPurge));
        }

        public async Task<long> PurgeDayAsync(
            HistoryPurgeDay day, Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms, CancellationToken ct)
        {
            store.Purging?.Invoke(day.Day);
            if (store.FailsOn == day.Day)
            {
                throw new TimeoutException("secret text of the database");
            }

            var (references, rows) = store.Days[day.Day];
            foreach (var (reference, pseudonym) in await pseudonyms(references, ct))
            {
                store.Pseudonyms[$"{day.Day:MM-dd}/{reference}"] = pseudonym;
            }

            store.Days.Remove(day.Day);
            store.Purged.Add(day.Day);
            return rows;
        }

        public Task ForgetDroppedDaysAsync(CancellationToken ct)
        {
            store.DroppedForgotten++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class FakeVault : ISecretVault
{
    private readonly Dictionary<SecretId, (SecretMetadata Metadata, byte[] Value)> _secrets = [];

    public IReadOnlyList<string> Names => [.. _secrets.Values.Select(s => s.Metadata.Name).Order(StringComparer.Ordinal)];

    public Task<Result<SecretId>> CreateAsync(string name, SecretKind kind, SecretOwner owner, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        var id = SecretId.New();
        _secrets[id] = (new SecretMetadata(id, name, kind, owner, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, expiresAt, 1), value.ToArray());
        return Task.FromResult<Result<SecretId>>(id);
    }

    public Task<Result<SecretValue>> ReadAsync(SecretId id, SecretOwner caller, string purpose, CancellationToken ct) =>
        Task.FromResult<Result<SecretValue>>(SecretValue.Copy(_secrets[id].Value));

    public Task<Result> DeleteAsync(SecretId id, SecretOwner caller, CancellationToken ct)
    {
        _secrets.Remove(id);
        return Task.FromResult(Result.Success());
    }

    public Task<IReadOnlyList<SecretMetadata>> ListAsync(SecretOwner? owner, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SecretMetadata>>([.. _secrets.Values.Select(s => s.Metadata).Where(m => owner is null || m.Owner == owner)]);

    public Task<Result> ReplaceAsync(SecretId id, SecretOwner caller, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<SecretMetadata>> GetMetadataAsync(SecretId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<int>> RewrapAllAsync(CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>A failure of the database that passes.</summary>
internal sealed class PassingDbException : System.Data.Common.DbException
{
    public override bool IsTransient => true;
}

internal sealed class RecordingAudit : IAuditSink
{
    public List<AuditRecord> Records { get; } = [];

    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        Records.Add(record);
        return ValueTask.CompletedTask;
    }
}
