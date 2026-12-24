using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Alarms.Contracts;

/// <summary>
/// The alarms in history as one person may see them (spec ALM §13): scope and priority range of <c>alarms.view</c>, audience of the rules,
/// system alarms. The history endpoints and the reports read through it, so that the rule is written once. What a query asks for in
/// <c>Scope</c>, <c>VisibleRules</c>, <c>HiddenRules</c> or <c>Reader</c> is replaced.
/// </summary>
public interface IAlarmHistoryReader
{
    /// <summary>Gets the priority bands of the site, the most urgent first: the name and the first priority of each.</summary>
    IReadOnlyList<(string Name, int From)> Bands { get; }

    /// <summary>The name a rule has today.</summary>
    /// <param name="ruleKey">The key of the rule.</param>
    /// <returns>The name, or <see langword="null"/> when the rule was deleted.</returns>
    LocalizedName? RuleName(string ruleKey);

    /// <summary>Lists alarms.</summary>
    /// <param name="reader">Who reads.</param>
    /// <param name="query">Which alarms.</param>
    /// <param name="page">The page.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The page; empty when the reader may see nothing.</returns>
    Task<Result<Page<AlarmHistoryRow>>> QueryAsync(ICurrentUser reader, AlarmHistoryQuery query, PageRequest page, CancellationToken ct);

    /// <summary>Statistics of alarms.</summary>
    /// <param name="reader">Who reads.</param>
    /// <param name="query">Which alarms, and how they are grouped.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows; none when the reader may see nothing.</returns>
    Task<Result<IReadOnlyList<HistoryAlarmStatsRow>>> StatsAsync(ICurrentUser reader, AlarmStatsQuery query, CancellationToken ct);
}
