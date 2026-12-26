using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Time;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Alarms.Internal.Service;

/// <inheritdoc cref="IAlarmHistoryReader"/>
internal sealed class AlarmHistoryReader(IHistoryQueries history, AlarmRuleService rules, IAlarmAuthorizer authorizer, AlarmActionRights rights, PriorityBands bands, IHistoryWindow? window = null) : IAlarmHistoryReader
{
    public IReadOnlyList<(string Name, int From)> Bands => [.. bands.Bands.Select(b => (b.Name, b.Min))];

    public LocalizedName? RuleName(string ruleKey) => rules.List().FirstOrDefault(r => string.Equals(r.Key, ruleKey, StringComparison.Ordinal))?.Name;

    public async Task<Result<Page<AlarmHistoryRow>>> QueryAsync(ICurrentUser reader, AlarmHistoryQuery query, PageRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var refused = window.Refuse(query.From);

        // One alarm asked for by id is shown while it is open, however old it is.
        if (refused is not null && query.Id is null)
        {
            return refused;
        }

        var result = Visible(reader, query) is { } visible
            ? await history.QueryAlarmsAsync(visible, page, ct).ConfigureAwait(false)
            : new Page<AlarmHistoryRow>([], null);
        return refused is not null && result.TryGetValue(out var found, out _) && found.Items.Any(a => a.ClosedAt is not null)
            ? refused
            : result;
    }

    public async Task<Result<IReadOnlyList<HistoryAlarmStatsRow>>> StatsAsync(ICurrentUser reader, AlarmStatsQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (window.Refuse(query.Alarms.From) is { } refused)
        {
            return refused;
        }

        return Visible(reader, query.Alarms) is { } visible
            ? await history.QueryAlarmStatsAsync(query with { Alarms = visible }, ct).ConfigureAwait(false)
            : Array.Empty<HistoryAlarmStatsRow>();
    }

    /// <summary>
    /// Adds what the reader may see (ALM §13) to the query, so that the database applies it: the places and priorities of <c>alarms.view</c>
    /// and the audience. History does not keep the audience of an alarm: it is the one the rule has today, and the alarms of a deleted rule are
    /// for users who see every device.
    /// </summary>
    /// <returns>The query, or <see langword="null"/> when nothing can be visible.</returns>
    private AlarmHistoryQuery? Visible(ICurrentUser reader, AlarmHistoryQuery query)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var workstation = AlarmEndpoints.Workstation(reader);
        return Restrict(query with { Reader = reader.UserId }, authorizer.SightOf(reader.UserId), rules.List(), r => rights.Admits(reader.UserId, workstation, r.Audience));
    }

    /// <summary>The query within what somebody may see.</summary>
    internal static AlarmHistoryQuery? Restrict(AlarmHistoryQuery query, IReadOnlyList<AlarmSight> sight, IReadOnlyList<AlarmRule> rules, Func<AlarmRule, bool> admits)
    {
        // Only the parts with a priority that was asked for.
        var parts = sight.Where(s => s.MinPriority <= (query.MaxPriority ?? 1000) && s.MaxPriority >= (query.MinPriority ?? 1)).Select(s => new HistoryPart(
            s.Devices is null ? null : new HistoryScope(null, [.. s.Devices], s.WithoutDevice),
            s.MinPriority > 1 ? s.MinPriority : null,
            s.MaxPriority < 1000 ? s.MaxPriority : null)).ToList();
        if (parts.Count == 0)
        {
            return null;
        }

        var everyDevice = sight.Any(s => s.Devices is null);
        var byAudience = rules.ToLookup(admits, r => r.Id.Value);
        return query with
        {
            Parts = parts,
            VisibleRules = everyDevice ? null : [.. byAudience[true]],
            HiddenRules = everyDevice ? [.. byAudience[false]] : null,
        };
    }
}
