using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Reports.Internal.Providers;

/// <summary><c>alarms.stats</c>: numbers and times of alarms per period, rule, band, location or source.</summary>
internal sealed class AlarmStatsSource(IAlarmHistoryReader alarms, LocationNames locations) : IReportDataSource
{
    private static readonly IReadOnlyList<string> _groups = ["rule", "band", "location", "source"];

    public DataSourceDescriptor Descriptor { get; } = new("alarms.stats", [AlarmPermissions.View],
        [
            SourceArguments.Range, SourceArguments.Locations, SourceArguments.Period,
            new(SourceArguments.GroupByName, ParameterKind.Enum, Options: _groups), new(SourceArguments.ThenByName, ParameterKind.Enum, Options: _groups),
        ],
        [
            new("period", DataType.Date), new("rule", DataType.Text), new("band", DataType.Term), new("location", DataType.Text), new("source", DataType.Text),
            new("raised", DataType.WholeNumber), new("acknowledged", DataType.WholeNumber), new("closed", DataType.WholeNumber), new("falseAlarms", DataType.WholeNumber),
            new("acknowledgeMean", DataType.Duration), new("acknowledgeP90", DataType.Duration), new("acknowledgeMax", DataType.Duration),
            new("closeMean", DataType.Duration), new("closeP90", DataType.Duration),
        ], Aggregated: true);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        var period = SourceArguments.TextOf(arguments, SourceArguments.PeriodName);
        var groups = SourceArguments.GroupsOf(arguments);
        var bands = alarms.Bands;
        var query = new AlarmStatsQuery(new AlarmHistoryQuery(from, to, LocationsSubtree: SourceArguments.LocationsOf(arguments)), period, context.TimeZone,
            [.. groups.Select(g => Enum.Parse<HistoryAlarmGroup>(g, ignoreCase: true))], [.. bands.Select(b => b.From)], AlarmStatsQuery.MaxRows);
        if (!(await alarms.StatsAsync(context.Reader, query, ct).ConfigureAwait(false)).TryGetValue(out var rows, out var error))
        {
            return error;
        }

        var source = SourceArguments.Distinct(rows.Select(r => (r.SourceId, r.SourceName)));
        return new DataSet([.. Descriptor.Columns.Select(c => c.Name == "band" ? BandColumn(c, bands, locations) : c)],
            [.. rows.Select(r => new object?[]
            {
                r.Period, r.RuleKey is { } rule ? RuleName(alarms, rule, context) : null, r.Band is { } band ? BandKey(bands[band].Name) : null, locations.NameOf(r.LocationId, context.Culture),
                source(r.SourceId, r.SourceName), r.Raised, r.Acknowledged, r.Closed, r.FalseAlarms, r.AcknowledgeMean, r.AcknowledgeP90, r.AcknowledgeMax, r.CloseMean, r.CloseP90,
            })],
            rows.Count == AlarmStatsQuery.MaxRows, SourceArguments.PeriodsOf(period, from, to, context.TimeZone), await NotesAsync(context, ct).ConfigureAwait(false));
    }

    /// <summary>Who does not see everything does not see the alarms of deleted rules (ALM §13): the report says so, without a number.</summary>
    internal static async Task<IReadOnlyList<string>?> NotesAsync(ReportContext context, CancellationToken ct) =>
        (await context.Reader.GetVisibleScopeAsync(PermissionCode.FromTrusted(AlarmPermissions.View), ct).ConfigureAwait(false)).IsEverything ? null : ["reports.notes.deletedRules"];

    /// <summary>The bands in their order, those of the product in the colours the screens of the site have for them.</summary>
    internal static DataColumn BandColumn(DataColumn column, IReadOnlyList<(string Name, int From)> bands, LocationNames site)
    {
        var signals = site.Signals;
        return column with
        {
            Values = [.. bands.Select(b => BandKey(b.Name))],
            Colours = bands.Where(b => signals.ContainsKey("prio-" + b.Name)).ToDictionary(b => BandKey(b.Name), b => signals["prio-" + b.Name], StringComparer.Ordinal),
        };
    }

    internal static string BandKey(string band) => "alarms.bands." + band;

    internal static string RuleName(IAlarmHistoryReader alarms, string key, ReportContext context) => alarms.RuleName(key)?.Resolve(context.Culture) ?? key;
}

/// <summary><c>alarms.list</c>: the alarms with their times and outcome, newest first.</summary>
internal sealed class AlarmListSource(IAlarmHistoryReader alarms, LocationNames locations, IUserNames users) : IReportDataSource
{
    public DataSourceDescriptor Descriptor { get; } = new("alarms.list", [AlarmPermissions.View],
        [SourceArguments.Range, SourceArguments.Locations, new("maxPriority", ParameterKind.Priority), new("falseAlarms", ParameterKind.Boolean)],
        [
            new("raisedAt", DataType.Time), new("rule", DataType.Text), new("source", DataType.Text), new("location", DataType.Text), new("priority", DataType.WholeNumber),
            new("band", DataType.Term), new("state", DataType.Term), new("acknowledgedAt", DataType.Time), new("acknowledgedBy", DataType.Text, Person: true),
            new("timeToAcknowledge", DataType.Duration), new("closedAt", DataType.Time), new("closedBy", DataType.Text, Person: true), new("report", DataType.Text), new("falseAlarm", DataType.Boolean),
        ]);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        var query = new AlarmHistoryQuery(from, to, LocationsSubtree: SourceArguments.LocationsOf(arguments),
            MaxPriority: arguments.TryGetValue("maxPriority", out var max) ? max.GetInt32() : null,
            FalseAlarm: arguments.TryGetValue("falseAlarms", out var only) && only.GetBoolean() ? true : null);
        var bands = alarms.Bands;
        List<object?[]> rows = [];
        string? cursor = null;
        do
        {
            var page = await alarms.QueryAsync(context.Reader, query, new PageRequest(Math.Min(PageRequest.MaxLimit, context.RowLimit + 1 - rows.Count), cursor), ct).ConfigureAwait(false);
            if (!page.TryGetValue(out var alarmsOfPage, out var error))
            {
                return error;
            }

            rows.AddRange(alarmsOfPage.Items.Select(a => new object?[]
            {
                a.RaisedAt, AlarmStatsSource.RuleName(alarms, a.RuleKey, context), a.SourceName, locations.NameOf(a.LocationId, context.Culture), (long)a.FinalPriority,
                AlarmStatsSource.BandKey(bands.Last(b => b.From <= Math.Max(a.FinalPriority, bands[0].From)).Name), "alarms.states." + Terms.Camel(a.State.ToString()), a.AcknowledgedAt,
                Name(a.AcknowledgedBy), (a.AcknowledgedAt - a.RaisedAt)?.TotalSeconds, a.ClosedAt, Name(a.ClosedBy), a.Report, a.FalseAlarm,
            }));
            cursor = alarmsOfPage.NextCursor;
        }
        while (cursor is not null && rows.Count <= context.RowLimit);

        return new DataSet([.. Descriptor.Columns.Select(c => c.Name == "band" ? AlarmStatsSource.BandColumn(c, bands, locations) : c)],
            rows.Count > context.RowLimit ? rows[..context.RowLimit] : rows, rows.Count > context.RowLimit,
            Notes: await AlarmStatsSource.NotesAsync(context, ct).ConfigureAwait(false));
    }

    private string? Name(Guid? user) => users.NameOf(user is { } id ? UserId.From(id) : null);
}
