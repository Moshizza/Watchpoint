using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres.History;

internal sealed partial class PostgresHistoryStore
{
    public Task<HistoryKnown> QueryKnownAsync(HistoryKnownRequest request, TimeSpan timeout, CancellationToken ct) => throw new NotSupportedException();

    public Task WriteGapsAsync(IReadOnlyList<HistoryGapEnd> ends, IReadOnlyList<HistoryGap> gaps, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<(Guid EntityId, string Path)>> GetOpenGapsAsync(CancellationToken ct) => throw new NotSupportedException();

    public Task RecordedAsync(DateTimeOffset until, DateTimeOffset runningSince, TimeSpan tolerance, CancellationToken ct) => throw new NotSupportedException();
}
