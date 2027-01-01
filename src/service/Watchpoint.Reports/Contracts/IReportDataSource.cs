using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Reports.Contracts;

/// <summary>
/// A source of report data (spec RPT §5). It answers for the person in <see cref="ReportContext.Reader"/> and shows nothing that this person
/// could not see in the application: it asks the module that owns the data, which applies its own rules.
/// </summary>
public interface IReportDataSource
{
    /// <summary>Gets what the source offers.</summary>
    DataSourceDescriptor Descriptor { get; }

    /// <summary>Reads the data.</summary>
    /// <param name="arguments">The arguments, checked against the descriptor.</param>
    /// <param name="context">For whom, and how much.</param>
    /// <param name="ct">Cancellation: the time is up, or nobody waits any more.</param>
    /// <returns>The rows, at most <see cref="ReportContext.RowLimit"/> unless they are aggregated.</returns>
    Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct);
}

/// <summary>What a data source offers.</summary>
/// <param name="Key">The key.</param>
/// <param name="Permissions">What the reader must hold, all of them unless <paramref name="AnyPermission"/>; none when everybody sees something.</param>
/// <param name="Arguments">The arguments.</param>
/// <param name="Columns">The columns.</param>
/// <param name="Aggregated">Whether the rows are numbers of a limited size of their own: <see cref="ReportContext.RowLimit"/> does not cut them, only what a table shows of them.</param>
/// <param name="Sensitive">Whether each run is audited: personal data, or the work of named people.</param>
/// <param name="AnyPermission">Whether one of the permissions is enough.</param>
public sealed record DataSourceDescriptor(string Key, IReadOnlyList<string> Permissions, IReadOnlyList<DataArgument> Arguments, IReadOnlyList<DataColumn> Columns, bool Aggregated = false, bool Sensitive = false, bool AnyPermission = false)
{
    /// <summary>Gets the translation key of the name.</summary>
    public string LabelKey => "reports.sources." + Key + ".label";
}

/// <summary>An argument of a data source.</summary>
/// <param name="Name">The name.</param>
/// <param name="Kind">The kind of value, as for a parameter.</param>
/// <param name="Required">Whether it is needed.</param>
/// <param name="Options">The values of an <see cref="ParameterKind.Enum"/>.</param>
public sealed record DataArgument(string Name, ParameterKind Kind, bool Required = false, IReadOnlyList<string>? Options = null);

/// <summary>A column.</summary>
/// <param name="Name">The name.</param>
/// <param name="Type">The type of its values.</param>
/// <param name="Values">The values in their natural order when there are few and known ones, e.g. the priority bands: charts keep that order and colour.</param>
/// <param name="Person">Whether it names who did the work. It may be shown; to group, split or chart by it is a report about named people and needs <see cref="ReportPermissions.Operators"/>.</param>
public sealed record DataColumn(string Name, DataType Type, IReadOnlyList<string>? Values = null, bool Person = false)
{
    /// <summary>Gets the colours (<c>#rrggbb</c>) of values that have one of their own on the screens of the site, e.g. the priority bands; the others take the palette.</summary>
    public IReadOnlyDictionary<string, string>? Colours { get; init; }

    /// <summary>Gets whether a chart or a key figure can use it.</summary>
    public bool Numeric => Type is DataType.WholeNumber or DataType.Number or DataType.Percent or DataType.Duration;
}

/// <summary>The types of values; <see langword="null"/> is allowed in all.</summary>
public enum DataType
{
    /// <summary><see cref="string"/>: always shown as text, whatever it holds.</summary>
    Text,

    /// <summary>A translation key (<see cref="string"/>) of the module, e.g. an alarm state.</summary>
    Term,

    /// <summary><see cref="long"/>.</summary>
    WholeNumber,

    /// <summary><see cref="double"/>.</summary>
    Number,

    /// <summary><see cref="double"/>, 0 to 1.</summary>
    Percent,

    /// <summary>Seconds as <see cref="double"/>.</summary>
    Duration,

    /// <summary><see cref="DateTimeOffset"/>, shown in the time zone of the report.</summary>
    Time,

    /// <summary><see cref="DateTimeOffset"/>: the start of a period; the day is shown.</summary>
    Date,

    /// <summary><see cref="bool"/>.</summary>
    Boolean,
}

/// <summary>For whom data is read, and how much.</summary>
/// <param name="Reader">The person; its rights are the ones of now.</param>
/// <param name="Culture">The language.</param>
/// <param name="TimeZone">The IANA time zone.</param>
/// <param name="Now">The time of the run.</param>
/// <param name="RowLimit">The most rows.</param>
public sealed record ReportContext(ICurrentUser Reader, string Culture, string TimeZone, DateTimeOffset Now, int RowLimit);

/// <summary>Rows of data.</summary>
/// <param name="Columns">The columns.</param>
/// <param name="Rows">The rows, one value per column.</param>
/// <param name="Truncated">Whether there were more; the report says so.</param>
/// <param name="Periods">The start of every period of the range when the rows are per period, also of those without a row: a chart shows them empty.</param>
/// <param name="Notes">Translation keys of what the reader must know about the rows; the report says each once.</param>
/// <param name="BlockNotes">What is said at each block that shows the rows.</param>
public sealed record DataSet(IReadOnlyList<DataColumn> Columns, IReadOnlyList<object?[]> Rows, bool Truncated = false, IReadOnlyList<DateTimeOffset>? Periods = null, IReadOnlyList<string>? Notes = null,
    IReadOnlyList<BlockNote>? BlockNotes = null)
{
    /// <summary>The position of a column.</summary>
    /// <param name="name">Its name.</param>
    /// <returns>The index, or -1.</returns>
    public int IndexOf(string name)
    {
        for (var i = 0; i < Columns.Count; i++)
        {
            if (string.Equals(Columns[i].Name, name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}

/// <summary>What the reader must know about rows, said at a block.</summary>
/// <param name="Key">The translation key.</param>
/// <param name="Column">Only a block that shows this column says it; <see langword="null"/> for every block.</param>
public sealed record BlockNote(string Key, string? Column = null);
