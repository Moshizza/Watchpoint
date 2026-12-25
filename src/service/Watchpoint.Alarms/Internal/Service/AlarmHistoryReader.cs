using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Audience;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Time;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Alarms.Internal.Service;

/// <inheritdoc cref="IAlarmHistoryReader"/>
internal sealed class AlarmHistoryReader(IHistoryQueries history, AlarmRuleService rules, AudienceResolver audience, PriorityBands bands, IHistoryWindow? window = null) : IAlarmHistoryReader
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

        var result = await VisibleAsync(reader, query, ct).ConfigureAwait(false) is { } visible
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

        return await VisibleAsync(reader, query.Alarms, ct).ConfigureAwait(false) is { } visible
            ? await history.QueryAlarmStatsAsync(query with { Alarms = visible }, ct).ConfigureAwait(false)
            : Array.Empty<HistoryAlarmStatsRow>();
    }

    /// <summary>
    /// Adds what the reader may see (ALM §13) to the query, so that the database applies it: the scope of <c>alarms.view</c>, its priority
    /// range, and the audience. History does not keep the audience of an alarm: it is the one the rule has today, and the alarms of a
    /// deleted rule are for users who see everything.
    /// </summary>
    /// <returns>The query, or <see langword="null"/> when nothing can be visible.</returns>
    private async Task<AlarmHistoryQuery?> VisibleAsync(ICurrentUser reader, AlarmHistoryQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(query);
        var scope = await reader.GetVisibleScopeAsync(PermissionCode.FromTrusted(AlarmPermissions.View), ct).ConfigureAwait(false);
        return Restrict(query with { Reader = reader.UserId }, scope, audience.For(reader.UserId), AlarmEndpoints.Workstation(reader), rules.List());
    }

    /// <summary>The query within what a viewer may see.</summary>
    internal static AlarmHistoryQuery? Restrict(AlarmHistoryQuery query, IVisibleScope scope, AlarmViewer viewer, WorkstationId? workstation, IReadOnlyList<AlarmRule> rules)
    {
        var min = Math.Max(query.MinPriority ?? 1, viewer.MinPriority);
        var max = Math.Min(query.MaxPriority ?? 1000, viewer.MaxPriority);
        if (min > max)
        {
            return null;
        }

        var byAudience = rules.ToLookup(r => AudienceResolver.Admits(viewer, workstation, r.Audience), r => r.Id.Value);
        return query with
        {
            Scope = scope.IsEverything ? null : new HistoryScope(null, [.. scope.Devices ?? new HashSet<DeviceId>()], viewer.SystemAlarms),
            MinPriority = min > 1 ? min : null,
            MaxPriority = max < 1000 ? max : null,
            VisibleRules = scope.IsEverything ? null : [.. byAudience[true]],
            HiddenRules = scope.IsEverything ? [.. byAudience[false]] : null,
        };
    }
}
