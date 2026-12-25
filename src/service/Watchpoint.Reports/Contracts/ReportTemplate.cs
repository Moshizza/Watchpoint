using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Reports.Contracts;

/// <summary>A report template (spec RPT §4): parameters and blocks bound to data sources of the catalogue.</summary>
/// <param name="Key">The key, unique on the site; <c>std.*</c> for the standard templates.</param>
/// <param name="Name">The name.</param>
/// <param name="Description">What it shows.</param>
/// <param name="Parameters">What the user chooses when it runs.</param>
/// <param name="Blocks">The content, in order.</param>
/// <param name="Page">The page for PDF.</param>
public sealed record ReportTemplate(string Key, LocalizedName Name, LocalizedName? Description, IReadOnlyList<ReportParameter> Parameters, IReadOnlyList<ReportBlock> Blocks, PageSetup Page);

/// <summary>A parameter of a template.</summary>
/// <param name="Name">The name (<c>^[a-z][a-zA-Z0-9]{0,31}$</c>), used in <c>{{param.name}}</c>.</param>
/// <param name="Kind">The kind.</param>
/// <param name="Label">The label.</param>
/// <param name="Default">The value when none is given.</param>
/// <param name="Required">Whether a value is needed.</param>
/// <param name="Options">The values of an <see cref="ParameterKind.Enum"/>.</param>
public sealed record ReportParameter(string Name, ParameterKind Kind, LocalizedName Label, JsonElement? Default = null, bool Required = false, IReadOnlyList<string>? Options = null);

/// <summary>The kinds of parameters.</summary>
public enum ParameterKind
{
    /// <summary>A start and an end, or a relative range.</summary>
    TimeRange,

    /// <summary>Locations.</summary>
    Scope,

    /// <summary>Users.</summary>
    Users,

    /// <summary>User groups.</summary>
    UserGroups,

    /// <summary>A priority, 1 to 1000.</summary>
    Priority,

    /// <summary>A text of at most 200 characters.</summary>
    Text,

    /// <summary>A number.</summary>
    Number,

    /// <summary>Yes or no.</summary>
    Boolean,

    /// <summary>One of the options.</summary>
    Enum,

    /// <summary>One to eight devices.</summary>
    Devices,

    /// <summary>The path of a property. Only an argument of a data source is one: which properties there are depends on the devices.</summary>
    Property,
}

/// <summary>A block of a report.</summary>
/// <param name="Id">The id, unique in the template.</param>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TitleBlock), "title")]
[JsonDerivedType(typeof(TextBlock), "text")]
[JsonDerivedType(typeof(KpiBlock), "kpi")]
[JsonDerivedType(typeof(TableBlock), "table")]
[JsonDerivedType(typeof(ChartBlock), "chart")]
[JsonDerivedType(typeof(GroupBlock), "group")]
[JsonDerivedType(typeof(PageBreakBlock), "pageBreak")]
public abstract record ReportBlock(string Id);

/// <summary>A heading.</summary>
/// <param name="Id">The id.</param>
/// <param name="Text">The text, with placeholders.</param>
/// <param name="Level">1 to 3.</param>
public sealed record TitleBlock(string Id, LocalizedName Text, int Level = 1) : ReportBlock(Id);

/// <summary>A text in Markdown (no HTML, links or images), with placeholders.</summary>
/// <param name="Id">The id.</param>
/// <param name="Markdown">The text.</param>
public sealed record TextBlock(string Id, LocalizedName Markdown) : ReportBlock(Id);

/// <summary>Key figures.</summary>
/// <param name="Id">The id.</param>
/// <param name="Items">The figures.</param>
public sealed record KpiBlock(string Id, IReadOnlyList<KpiItem> Items) : ReportBlock(Id);

/// <summary>A key figure: the aggregate of one column.</summary>
/// <param name="Label">The label.</param>
/// <param name="Data">The data.</param>
/// <param name="Column">The numeric column.</param>
/// <param name="Aggregate">How the rows become one number.</param>
/// <param name="Compare">Whether the period before, of the same length, is shown too.</param>
public sealed record KpiItem(LocalizedName Label, DataBinding Data, string Column, Aggregate Aggregate = Aggregate.Sum, bool Compare = false);

/// <summary>How rows become one number.</summary>
public enum Aggregate
{
    /// <summary>The sum.</summary>
    Sum,

    /// <summary>The mean of the rows that have a value.</summary>
    Average,

    /// <summary>The smallest.</summary>
    Min,

    /// <summary>The largest.</summary>
    Max,

    /// <summary>The value of the first row.</summary>
    First,
}

/// <summary>A table.</summary>
/// <param name="Id">The id.</param>
/// <param name="Data">The data.</param>
/// <param name="Columns">The columns shown; none for all.</param>
/// <param name="Title">The title; also the name of the sheet in XLSX.</param>
/// <param name="MaxRows">The most rows shown.</param>
/// <param name="Totals">The columns summed in the last row.</param>
public sealed record TableBlock(string Id, DataBinding Data, IReadOnlyList<TableColumn>? Columns = null, LocalizedName? Title = null, int? MaxRows = null, IReadOnlyList<string>? Totals = null)
    : ReportBlock(Id);

/// <summary>A column of a table.</summary>
/// <param name="Name">The column of the data source.</param>
/// <param name="Label">Another heading than the one of the source.</param>
public sealed record TableColumn(string Name, LocalizedName? Label = null);

/// <summary>A chart.</summary>
/// <param name="Id">The id.</param>
/// <param name="Data">The data.</param>
/// <param name="Kind">The kind.</param>
/// <param name="X">The column of the categories or times.</param>
/// <param name="Series">The numeric columns.</param>
/// <param name="SplitBy">A column whose values become the series of the one column in <paramref name="Series"/>.</param>
/// <param name="Title">The title.</param>
public sealed record ChartBlock(string Id, DataBinding Data, ChartKind Kind, string X, IReadOnlyList<string> Series, string? SplitBy = null, LocalizedName? Title = null) : ReportBlock(Id);

/// <summary>The kinds of charts.</summary>
public enum ChartKind
{
    /// <summary>Bars side by side.</summary>
    Bar,

    /// <summary>Bars on top of each other.</summary>
    StackedBar,

    /// <summary>Lines.</summary>
    Line,

    /// <summary>A filled line.</summary>
    Area,

    /// <summary>Shares of a whole.</summary>
    Pie,

    /// <summary>Colours in a grid.</summary>
    Heatmap,
}

/// <summary>Blocks repeated for each value of a column.</summary>
/// <param name="Id">The id.</param>
/// <param name="Data">The data.</param>
/// <param name="By">The column.</param>
/// <param name="Blocks">The blocks; those with the same data show only the rows of the value.</param>
public sealed record GroupBlock(string Id, DataBinding Data, string By, IReadOnlyList<ReportBlock> Blocks) : ReportBlock(Id);

/// <summary>A new page.</summary>
/// <param name="Id">The id.</param>
public sealed record PageBreakBlock(string Id) : ReportBlock(Id);

/// <summary>A data source with its arguments.</summary>
/// <param name="Source">The key of the source, e.g. <c>alarms.stats</c>.</param>
/// <param name="Arguments">The arguments; a value <c>"{{param.name}}"</c> is the value of that parameter.</param>
public sealed record DataBinding(string Source, IReadOnlyDictionary<string, JsonElement> Arguments);

/// <summary>The page for PDF.</summary>
/// <param name="Size">The paper.</param>
/// <param name="Orientation">The orientation.</param>
/// <param name="Footer">A text at the foot of each page.</param>
public sealed record PageSetup(PaperSize Size = PaperSize.A4, PageOrientation Orientation = PageOrientation.Portrait, LocalizedName? Footer = null);

/// <summary>Paper sizes.</summary>
public enum PaperSize
{
    /// <summary>210 × 297 mm.</summary>
    A4,

    /// <summary>8.5 × 11 in.</summary>
    Letter,
}

/// <summary>Page orientations.</summary>
public enum PageOrientation
{
    /// <summary>Upright.</summary>
    Portrait,

    /// <summary>On its side.</summary>
    Landscape,
}
