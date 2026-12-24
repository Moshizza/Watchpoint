using System.Runtime.CompilerServices;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Tests.Fakes;

/// <summary>An archive store in memory: one table whose rows are an id, a version and a text.</summary>
internal sealed class FakeArchiveStore : IHistoryArchiveStore
{
    public static HistoryArchiveTable Alarms { get; } = new(
        "alarms",
        [new("time", HistoryArchiveType.Time), new("id", HistoryArchiveType.Uuid), new("seq", HistoryArchiveType.Whole), new("report", HistoryArchiveType.Text)],
        "id",
        "seq");

    public IReadOnlyList<HistoryArchiveTable> Tables { get; } = [Alarms];

    public SortedDictionary<DateOnly, List<(Guid Id, long Seq, string? Text)>> Days { get; } = [];

    public SortedDictionary<DateOnly, List<(Guid Id, long Seq, string? Text)>> Waiting { get; } = [];

    public Dictionary<DateOnly, (long? Rows, List<HistoryArchiveFile> Files)> Notes { get; } = [];

    /// <summary>Days with personal data.</summary>
    public HashSet<DateOnly> Unpurged { get; } = [];

    public Guid? Target { get; set; }

    public bool Prepared { get; private set; }

    public DateTimeOffset? LastProgress { get; set; }

    public Task<IHistoryArchiveSession?> TryBeginArchiveAsync(CancellationToken ct) => Task.FromResult<IHistoryArchiveSession?>(new Session(this));

    private sealed class Session(FakeArchiveStore store) : IHistoryArchiveSession
    {
        public Task<Guid?> GetTargetAsync(CancellationToken ct) => Task.FromResult(store.Target);

        public Task SetTargetAsync(Guid id, CancellationToken ct)
        {
            store.Target = id;
            return Task.CompletedTask;
        }

        public Task<HistoryArchivePlan> PlanAsync(IReadOnlyDictionary<string, TimeSpan> retentionByTable, DateTimeOffset now, CancellationToken ct)
        {
            var cutoff = DateOnly.FromDateTime((now - retentionByTable["alarms"]).UtcDateTime);
            return Task.FromResult(new HistoryArchivePlan([.. store.Days.Keys.Where(d => d < cutoff).Select(d => new HistoryArchivePart("alarms", d, d.AddDays(1)))], store.LastProgress));
        }

        public Task<bool> SealAsync(HistoryArchivePart part, CancellationToken ct)
        {
            store.Notes.TryAdd(part.From, (null, []));
            return Task.FromResult(!store.Unpurged.Contains(part.From));
        }

        public Task<IReadOnlyList<(DateOnly Day, long Rows)>> CountAsync(HistoryArchivePart part, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(DateOnly, long)>>([(part.From, store.Days[part.From].Count)]);

        public Task<HistoryArchivedDay> GetDayAsync(string table, DateOnly day, CancellationToken ct) =>
            Task.FromResult(store.Notes.TryGetValue(day, out var note) ? new HistoryArchivedDay(note.Rows, [.. note.Files]) : new HistoryArchivedDay(null, []));

        public async IAsyncEnumerable<HistoryArchiveRows> ReadAsync(string table, DateOnly day, bool waiting, int batch, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var time = day.ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc);
            foreach (var rows in (waiting ? store.Waiting : store.Days)[day].Chunk(batch))
            {
                yield return new HistoryArchiveRows(
                    rows.Length,
                    [rows.Select(_ => (DateTime?)time).ToArray(), rows.Select(r => (Guid?)r.Id).ToArray(), rows.Select(r => (long?)r.Seq).ToArray(), rows.Select(r => r.Text).ToArray()]);
            }
        }

        public Task RecordAsync(string table, DateOnly day, HistoryArchiveFile? file, long rows, CancellationToken ct)
        {
            Note(day, rows, file);
            return Task.CompletedTask;
        }

        public Task<bool> DropAsync(HistoryArchivePart part, CancellationToken ct)
        {
            store.Days.Remove(part.From);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<(string Table, DateOnly Day)>> PrepareWaitingAsync(
            Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms, CancellationToken ct)
        {
            store.Prepared = true;
            return Task.FromResult<IReadOnlyList<(string, DateOnly)>>([.. store.Waiting.Keys.Select(d => ("alarms", d))]);
        }

        public Task RecordWaitingAsync(string table, DateOnly day, HistoryArchiveFile? file, CancellationToken ct)
        {
            Note(day, null, file);
            store.Waiting.Remove(day);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void Note(DateOnly day, long? rows, HistoryArchiveFile? file)
        {
            var (known, files) = store.Notes.TryGetValue(day, out var note) ? note : (null, []);
            if (file is not null)
            {
                files.Add(file);
            }

            store.Notes[day] = (rows ?? known, files);
        }
    }
}
