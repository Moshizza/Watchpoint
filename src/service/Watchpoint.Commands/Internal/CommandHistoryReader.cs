using Watchpoint.Api.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;

namespace Watchpoint.Commands.Internal;

/// <inheritdoc cref="ICommandHistoryReader"/>
internal sealed class CommandHistoryReader(IHistoryQueries history, IHistoryWindow? window = null) : ICommandHistoryReader
{
    public async Task<Result<Page<CommandHistoryRow>>> QueryAsync(ICurrentUser reader, CommandHistoryQuery query, bool mine, PageRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(query);
        if (window.Refuse(query.From) is { } refused)
        {
            return refused;
        }

        var viewAll = PermissionCode.FromTrusted(CommandsEndpoints.ViewAllPermission);
        query = query with { Reader = reader.UserId, Scope = null, OwnUser = null };
        if (!mine && await reader.HasPermissionAsync(viewAll, ct).ConfigureAwait(false))
        {
            var scope = await reader.GetVisibleScopeAsync(viewAll, ct).ConfigureAwait(false);
            query = query with { Scope = scope.IsEverything ? null : new HistoryScope(null, [.. scope.Devices ?? new HashSet<DeviceId>()]), OwnUser = reader.UserId };
        }
        else
        {
            query = query with { IssuerUser = reader.UserId };
        }

        return await history.QueryCommandsAsync(query, page, ct).ConfigureAwait(false);
    }
}
