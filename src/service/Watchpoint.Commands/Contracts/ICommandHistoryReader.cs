using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Commands.Contracts;

/// <summary>
/// The commands in history as one person may see them (spec CMD §9): the own ones, and with <c>commands.viewAll</c> those of others within its
/// scope. The endpoint and the reports read through it. What a query asks for in <c>Scope</c>, <c>OwnUser</c> or <c>Reader</c> is replaced.
/// </summary>
public interface ICommandHistoryReader
{
    /// <summary>Lists commands.</summary>
    /// <param name="reader">Who reads.</param>
    /// <param name="query">Which commands.</param>
    /// <param name="mine">Only the own ones.</param>
    /// <param name="page">The page.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The page.</returns>
    Task<Result<Page<CommandHistoryRow>>> QueryAsync(ICurrentUser reader, CommandHistoryQuery query, bool mine, PageRequest page, CancellationToken ct);
}
