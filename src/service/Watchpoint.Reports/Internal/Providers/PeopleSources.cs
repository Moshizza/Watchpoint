using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Rights.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Reports.Internal.Providers;

/// <summary><c>operators.performance</c>: how many alarms each person acknowledged, and how fast. About named people: a permission of its own, every run is audited.</summary>
internal sealed class OperatorsSource(IAlarmHistoryReader alarms, IUserNames users, IUserGroupService? userGroups = null) : IReportDataSource
{
    public DataSourceDescriptor Descriptor { get; } = new("operators.performance", [AlarmPermissions.View, ReportPermissions.Operators],
        [SourceArguments.Range, SourceArguments.Locations, SourceArguments.Users, SourceArguments.UserGroups],
        [
            new("operator", DataType.Text), new("acknowledged", DataType.WholeNumber), new("closed", DataType.WholeNumber), new("acknowledgeMean", DataType.Duration),
            new("acknowledgeP90", DataType.Duration), new("acknowledgeMax", DataType.Duration), new("closeMean", DataType.Duration), new("closeP90", DataType.Duration),
        ], Aggregated: true, Sensitive: true);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        var people = SourceArguments.PeopleOf(arguments, userGroups);
        var query = new AlarmStatsQuery(new AlarmHistoryQuery(from, to, LocationsSubtree: SourceArguments.LocationsOf(arguments)), null, context.TimeZone, [HistoryAlarmGroup.AcknowledgedBy]);
        return (await alarms.StatsAsync(context.Reader, query, ct).ConfigureAwait(false)).Map(rows =>
        {
            var name = SourceArguments.Distinct(rows.Select(r => (r.AcknowledgedBy, Name(r.AcknowledgedBy))));
            return new DataSet(Descriptor.Columns,
                [.. rows.Where(r => r.AcknowledgedBy is { } id && people?.Contains(UserId.From(id)) != false).OrderByDescending(r => r.Acknowledged).Select(r => new object?[]
                {
                    name(r.AcknowledgedBy, Name(r.AcknowledgedBy)), r.Acknowledged, r.Closed, r.AcknowledgeMean, r.AcknowledgeP90, r.AcknowledgeMax, r.CloseMean, r.CloseP90,
                })], rows.Count == AlarmStatsQuery.MaxRows);
        });
    }

    private string? Name(Guid? user) => users.NameOf(user is { } id ? UserId.From(id) : null);
}

/// <summary><c>commands.list</c>: the own commands, and those of others with <c>commands.viewAll</c>, newest first.</summary>
internal sealed class CommandListSource(ICommandHistoryReader commands, IUserNames users, IUserGroupService? userGroups = null) : IReportDataSource
{
    // Nobody needs a permission to see the own commands (CMD §9).
    public DataSourceDescriptor Descriptor { get; } = new("commands.list", [], [SourceArguments.Range, SourceArguments.Locations, SourceArguments.Users, SourceArguments.UserGroups],
        [
            new("time", DataType.Time), new("source", DataType.Text), new("command", DataType.Term), new("user", DataType.Text, Person: true), new("reason", DataType.Text),
            new("state", DataType.Term, [.. Enum.GetNames<CommandHistoryState>().Select(State)]), new("completedAt", DataType.Time), new("count", DataType.WholeNumber),
        ]);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct) =>
        (await PagesAsync(commands, userGroups, arguments, context, context.RowLimit, ct).ConfigureAwait(false)).Map(r => new DataSet(Descriptor.Columns,
            [.. r.Rows.Select(c => new object?[]
            {
                c.RequestedAt, c.DeviceName, Command(c.Path), users.NameOf(c.IssuerUser is { } id ? UserId.From(id) : null), c.Reason, State(c.State.ToString()), c.CompletedAt, 1L,
            })], r.More));

    internal static string State(string state) => "commands.status." + state switch
    {
        nameof(CommandHistoryState.AwaitingApproval) => "waitingApproval",
        nameof(CommandHistoryState.Dispatched) => "sent",
        _ => Terms.Camel(state),
    };

    /// <summary>The name of a command: <c>doorMode.unlock</c> is the command <c>unlock</c> of the capability <c>doorMode</c>.</summary>
    internal static string Command(string path) => path.Split('.') is [var capability, var command] ? $"capabilities.{capability}.commands.{command}.name" : path;

    internal static async Task<Result<(List<CommandHistoryRow> Rows, bool More)>> PagesAsync(ICommandHistoryReader commands, IUserGroupService? groups, IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context,
        int most, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        var query = new CommandHistoryQuery(from, to, LocationsSubtree: SourceArguments.LocationsOf(arguments), Issuers: SourceArguments.PeopleOf(arguments, groups)?.ToList());
        List<CommandHistoryRow> rows = [];
        string? cursor = null;
        do
        {
            var page = await commands.QueryAsync(context.Reader, query, mine: false, new PageRequest(Math.Min(PageRequest.MaxLimit, most + 1 - rows.Count), cursor), ct).ConfigureAwait(false);
            if (!page.TryGetValue(out var part, out var error))
            {
                return error;
            }

            rows.AddRange(part.Items);
            cursor = part.NextCursor;
        }
        while (cursor is not null && rows.Count <= most);

        return rows.Count > most ? (rows[..most], true) : (rows, false);
    }
}

/// <summary><c>commands.stats</c>: numbers of commands per command, device, user or state.</summary>
internal sealed class CommandStatsSource(ICommandHistoryReader commands, IUserNames users, IUserGroupService? userGroups = null) : IReportDataSource
{
    /// <summary>The most commands counted: they are sent by people, a few hundred a day.</summary>
    public const int MaxCommands = 50_000;

    private static readonly IReadOnlyList<string> _groups = ["command", "source", "user", "state"];

    public DataSourceDescriptor Descriptor { get; } = new("commands.stats", [],
        [
            SourceArguments.Range, SourceArguments.Locations, new(SourceArguments.GroupByName, ParameterKind.Enum, Options: _groups),
            new(SourceArguments.ThenByName, ParameterKind.Enum, Options: _groups), SourceArguments.Users, SourceArguments.UserGroups,
        ],
        [
            new("command", DataType.Term), new("source", DataType.Text), new("user", DataType.Text, Person: true), new("state", DataType.Term, [.. Enum.GetNames<CommandHistoryState>().Select(CommandListSource.State)]),
            new("count", DataType.WholeNumber), new("failed", DataType.WholeNumber), new("unverified", DataType.WholeNumber),
        ], Aggregated: true);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var groups = SourceArguments.GroupsOf(arguments);
        return (await CommandListSource.PagesAsync(commands, userGroups, arguments, context, MaxCommands, ct).ConfigureAwait(false)).Map(r =>
        {
            var device = SourceArguments.Distinct(r.Rows.Select(c => ((Guid?)c.DeviceId, c.DeviceName)));
            return new DataSet(Descriptor.Columns,
                [.. r.Rows.GroupBy(c => (
                        Command: groups.Contains("command") ? c.Path : null, Device: groups.Contains("source") ? c.DeviceId : (Guid?)null, User: groups.Contains("user") ? c.IssuerUser : null,
                        State: groups.Contains("state") ? c.State : (CommandHistoryState?)null))
                    .Select(g => new object?[]
                    {
                        g.Key.Command is { } path ? CommandListSource.Command(path) : null, g.Key.Device is null ? null : device(g.Key.Device, g.First().DeviceName), users.NameOf(g.Key.User is { } id ? UserId.From(id) : null),
                        g.Key.State is { } state ? CommandListSource.State(state.ToString()) : null, (long)g.Count(),
                        (long)g.Count(c => c.State is CommandHistoryState.Failed or CommandHistoryState.TimedOut or CommandHistoryState.Rejected),
                        (long)g.Count(c => c.State == CommandHistoryState.Unverified),
                    })
                    .OrderByDescending(row => (long)row[4]!).ThenBy(row => row[0] as string, StringComparer.Ordinal)], r.More);
        });
    }
}

/// <summary><c>audit.list</c>: the audit trail, newest first. Every run is audited.</summary>
internal sealed class AuditSource(IAuditQuery audit, ReportTexts texts) : IReportDataSource
{
    public DataSourceDescriptor Descriptor { get; } = new("audit.list", [AuditEndpoints.ViewPermission], [SourceArguments.Range, new("action", ParameterKind.Text)],
        [
            new("time", DataType.Time), new("user", DataType.Text), new("action", DataType.Term), new("object", DataType.Text), new("outcome", DataType.Term), new("reason", DataType.Text),
            new("count", DataType.WholeNumber),
        ], Sensitive: true);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        var query = new AuditQuery(from, to, ActionPrefixes: SourceArguments.TextOf(arguments, "action") is { Length: > 0 } action ? [action] : null)
        {
            Reader = new AuditReader(context.Reader.UserId.Value, context.Culture),
        };
        var words = texts.For(ReportTexts.LanguageOf(context.Culture));
        List<AuditEntry> entries = [];
        string? cursor = null;
        do
        {
            var page = await audit.QueryAsync(query, new PageRequest(Math.Min(PageRequest.MaxLimit, context.RowLimit + 1 - entries.Count), cursor), ct).ConfigureAwait(false);
            if (!page.TryGetValue(out var part, out var error))
            {
                return error;
            }

            entries.AddRange(part.Items);
            cursor = part.NextCursor;
        }
        while (cursor is not null && entries.Count <= context.RowLimit);

        return new DataSet(Descriptor.Columns,
            [.. entries.Take(context.RowLimit).Select(e => new object?[]
            {
                e.OccurredAt, e.Actor.DisplayName, "audit.action." + e.Action.Value, string.Join(", ", e.Objects.Select(o => o.Deleted ? words.Of("config.audit.deletedObject", ("name", o.Label!)) : o.Label ?? o.Type)), "config.audit.outcome." + Terms.Camel(e.Outcome.ToString()), e.Reason, 1L,
            })], entries.Count > context.RowLimit);
    }
}

/// <summary><c>maintenance.periods</c>: maintenance periods, for who may start them or read the audit trail.</summary>
internal sealed class MaintenanceSource(IMaintenanceService maintenance, LocationNames locations, IUserNames users) : IReportDataSource
{
    public DataSourceDescriptor Descriptor { get; } = new("maintenance.periods", ["config.maintenance", AuditEndpoints.ViewPermission], [SourceArguments.Range],
        [
            new("startedAt", DataType.Time), new("endedAt", DataType.Time), new("duration", DataType.Duration), new("location", DataType.Text), new("user", DataType.Text), new("reason", DataType.Text),
        ], AnyPermission: true);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        List<MaintenancePeriod> periods = [];
        string? cursor = null;
        do
        {
            var page = await maintenance.HistoryAsync(from, to, new PageRequest(Math.Min(PageRequest.MaxLimit, context.RowLimit + 1 - periods.Count), cursor), ct).ConfigureAwait(false);
            periods.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null && periods.Count <= context.RowLimit);

        return new DataSet(Descriptor.Columns,
            [.. periods.Take(context.RowLimit).Select(p => new object?[]
            {
                p.StartedAt, p.EndedAt, ((p.EndedAt ?? context.Now) - p.StartedAt).TotalSeconds,
                p.Scope.WholeSite ? locations.Site.Resolve(context.Culture) : string.Join(", ", (p.Scope.Locations ?? []).Select(l => locations.NameOf(l.Value, context.Culture)).OfType<string>()),
                users.NameOf(p.StartedBy), p.Reason,
            })], periods.Count > context.RowLimit);
    }
}
