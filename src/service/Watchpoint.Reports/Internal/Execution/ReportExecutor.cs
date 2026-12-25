using System.Collections.Concurrent;
using System.Text.Json;
using NodaTime;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Catalogue;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Rendering;

namespace Watchpoint.Reports.Internal.Execution;

/// <summary>Reads the data of a report as its reader may see it at this moment (spec RPT §6.1).</summary>
internal sealed class ReportExecutor(DataSourceCatalogue catalogue, TemplateValidator validator, IReportNames names, ReportTexts texts, TimeProvider time, IOpeningHours? hours = null)
{
    /// <summary>How many sources are asked at the same time.</summary>
    public const int MaxParallel = 4;

    public TimeSpan SourceTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The first source the reader may not use (or <c>reports.operators</c> when only that is missing), or <see langword="null"/>.</summary>
    public async Task<string?> ForbiddenSourceAsync(ReportTemplate template, ICurrentUser reader, CancellationToken ct) =>
        await ForbiddenAsync(SourcesOf(template), reader, ct).ConfigureAwait(false) ?? (IsByPerson(template) && !await MaySeePeopleAsync(reader, ct).ConfigureAwait(false) ? ReportPermissions.Operators : null);

    /// <summary>Whether the reader may see what a report made earlier holds; a source that does not exist any more is for nobody.</summary>
    /// <param name="sources">Its sources.</param>
    /// <param name="byPerson">Whether it arranges its data by person.</param>
    /// <param name="reader">The reader.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<bool> MayUseAsync(IReadOnlyCollection<string> sources, bool byPerson, ICurrentUser reader, CancellationToken ct) =>
        sources.All(s => catalogue.Find(s) is not null) && await ForbiddenAsync(sources, reader, ct).ConfigureAwait(false) is null
            && (!byPerson || await MaySeePeopleAsync(reader, ct).ConfigureAwait(false));

    /// <summary>The sources of a template.</summary>
    public static IReadOnlyList<string> SourcesOf(ReportTemplate template) => [.. Sources(template.Blocks).Distinct(StringComparer.Ordinal)];

    /// <summary>Whether a template arranges what the reader may see by person: that is a report about these people (RPT §5).</summary>
    public bool IsByPerson(ReportTemplate template) => catalogue.ByPerson(template.Blocks).Any();

    /// <summary>The sources of a template whose runs are audited.</summary>
    public IReadOnlyList<string> SensitiveSources(ReportTemplate template)
    {
        var byPerson = IsByPerson(template);
        return [.. SourcesOf(template).Where(s => catalogue.Find(s)?.Descriptor is { } d && (d.Sensitive || (byPerson && d.Columns.Any(c => c.Person))))];
    }

    /// <summary>Whether a report never goes to somebody outside the users: it has a sensitive source or is about persons (spec RPT §8.2).</summary>
    public bool StaysInside(ReportTemplate template) => StaysInside(SourcesOf(template), IsByPerson(template));

    /// <summary>The same for a report made earlier; a source that does not exist any more stays inside.</summary>
    public bool StaysInside(IReadOnlyCollection<string> sources, bool byPerson) => byPerson || sources.Any(s => catalogue.Find(s) is not { Descriptor.Sensitive: false });

    /// <summary>The first problem of a template, or <see langword="null"/>.</summary>
    public Error? ProblemOf(ReportTemplate? template) => validator.Validate(template) is [var problem, ..] ? ReportErrors.TemplateInvalid(problem.Path, problem.Reason) : null;

    /// <summary>The values of the parameters at a time (spec RPT §6.1).</summary>
    public Result<IReadOnlyDictionary<string, JsonElement>> Resolve(ReportTemplate template, IReadOnlyDictionary<string, JsonElement> given, DateTimeOffset now, DateTimeZone zone) =>
        ParameterResolver.Resolve(template, given, now, zone, hours);

    public async Task<Result<ReportData>> RunAsync(ReportRequest request, ICurrentUser reader, CancellationToken ct)
    {
        var template = request.Template;
        if (ProblemOf(template) is { } problem)
        {
            return problem;
        }

        if (DateTimeZoneProviders.Tzdb.GetZoneOrNull(request.TimeZone) is not { } zone)
        {
            return ReportErrors.ParameterInvalid("timeZone", "unknown");
        }

        if (await ForbiddenSourceAsync(template, reader, ct).ConfigureAwait(false) is { } forbidden)
        {
            return ReportErrors.SourceForbidden(forbidden);
        }

        var now = time.GetUtcNow();
        if (!Resolve(template, request.Parameters, now, zone).TryGetValue(out var parameters, out var parameterError))
        {
            return parameterError;
        }

        var keys = new BindingKeys(catalogue, parameters);
        var bindings = keys.All(template.Blocks).DistinctBy(b => b.Key, StringComparer.Ordinal).ToList();
        var context = new ReportContext(reader, request.Culture, request.TimeZone, now, request.RowLimit);
        var data = new ConcurrentDictionary<string, DataSet>(StringComparer.Ordinal);
        Error? failure = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await Parallel.ForEachAsync(bindings, new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = stop.Token }, async (binding, token) =>
            {
                var result = await ReadAsync(binding, context, token).ConfigureAwait(false);
                if (result.TryGetValue(out var set, out var error))
                {
                    data[binding.Key] = set;
                }
                else if (Interlocked.CompareExchange(ref failure, error, null) is null)
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (failure is not null && !ct.IsCancellationRequested)
        {
            // Another source failed: its error is the answer.
        }

        if (failure is not null)
        {
            return failure;
        }

        var format = new ValueFormatter(request.Culture, request.TimeZone, texts.For(request.Culture));
        var range = template.Parameters.Where(p => p.Kind == ParameterKind.TimeRange && parameters.ContainsKey(p.Name)).Select(p => Times(parameters[p.Name])).FirstOrDefault();
        var shown = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in template.Parameters)
        {
            shown[parameter.Name] = parameters.TryGetValue(parameter.Name, out var value)
                ? await TextAsync(parameter, value, format, reader, ct).ConfigureAwait(false)
                : string.Empty;
        }

        return new ReportData(template, request.Culture, request.TimeZone, now, parameters, shown, range, names.Site.Resolve(request.Culture), request.RowLimit, data, keys);
    }

    private async Task<string?> ForbiddenAsync(IEnumerable<string> sources, ICurrentUser reader, CancellationToken ct)
    {
        foreach (var source in sources)
        {
            if (catalogue.Find(source)?.Descriptor is { } descriptor && !await MayReadAsync(descriptor, reader, ct).ConfigureAwait(false))
            {
                return source;
            }
        }

        return null;
    }

    private static async Task<bool> MaySeePeopleAsync(ICurrentUser reader, CancellationToken ct) =>
        await reader.HasPermissionAsync(PermissionCode.FromTrusted(ReportPermissions.Operators), ct).ConfigureAwait(false);

    private static async Task<bool> MayReadAsync(DataSourceDescriptor source, ICurrentUser reader, CancellationToken ct)
    {
        foreach (var permission in source.Permissions)
        {
            if (await reader.HasPermissionAsync(PermissionCode.FromTrusted(permission), ct).ConfigureAwait(false) == source.AnyPermission)
            {
                return source.AnyPermission;
            }
        }

        // None was missing, or none of several was held.
        return !source.AnyPermission;
    }

    /// <summary>The first range among the values of the parameters.</summary>
    public static (DateTimeOffset From, DateTimeOffset To)? RangeOf(IEnumerable<JsonElement> values) => values.Select(v => v.ValueKind == JsonValueKind.Object ? Times(v) : null).FirstOrDefault(r => r is not null);

    private static (DateTimeOffset From, DateTimeOffset To)? Times(JsonElement value) => ReportRange.Parse(value) is { From: { } from, To: { } to } ? (from, to) : null;

    private static IEnumerable<string> Sources(IEnumerable<ReportBlock> blocks) => blocks.SelectMany(b => b switch
    {
        KpiBlock kpi => kpi.Items.Select(i => i.Data.Source),
        TableBlock table => [table.Data.Source],
        ChartBlock chart => [chart.Data.Source],
        GroupBlock group => Sources(group.Blocks).Prepend(group.Data.Source),
        _ => Enumerable.Empty<string>(),
    });

    private async Task<Result<DataSet>> ReadAsync(ResolvedBinding binding, ReportContext context, CancellationToken ct)
    {
        using var clock = new CancellationTokenSource(SourceTimeout, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, clock.Token);
        try
        {
            var result = await binding.Source.ReadAsync(binding.Arguments, context, limit.Token).ConfigureAwait(false);
            return result.TryGetValue(out var set, out _) && !binding.Source.Descriptor.Aggregated && set.Rows.Count > context.RowLimit
                ? set with { Rows = [.. set.Rows.Take(context.RowLimit)], Truncated = true }
                : result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ReportErrors.Timeout((int)SourceTimeout.TotalSeconds);
        }
    }

    private async Task<string> TextAsync(ReportParameter parameter, JsonElement value, ValueFormatter format, ICurrentUser reader, CancellationToken ct)
    {
        switch (parameter.Kind)
        {
            case ParameterKind.TimeRange:
                return Times(value) is { } range ? format.Range(range.From, range.To) : string.Empty;
            case ParameterKind.Scope:
                return string.Join(", ", await names.LocationsAsync([.. ParameterValues.Ids(value)!.Select(LocationId.From)], reader, format.Culture, ct).ConfigureAwait(false));
            case ParameterKind.Devices:
                return string.Join(", ", await names.DevicesAsync([.. ParameterValues.Ids(value)!.Select(DeviceId.From)], reader, format.Culture, ct).ConfigureAwait(false));
            case ParameterKind.Users or ParameterKind.UserGroups:
                return format.Number(value.GetArrayLength(), DataType.WholeNumber);
            case ParameterKind.Boolean:
                return format.Format(value.GetBoolean(), DataType.Boolean);
            case ParameterKind.Number or ParameterKind.Priority:
                return format.Number(value.GetDouble(), DataType.Number);
            default:
                return value.GetString() ?? string.Empty;
        }
    }
}
