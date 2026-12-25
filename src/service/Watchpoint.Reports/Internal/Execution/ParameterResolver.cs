using System.Text.Json;
using NodaTime;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Model;

namespace Watchpoint.Reports.Internal.Execution;

/// <summary>The values of the parameters of a run: given or default, checked, time ranges as two times (spec RPT §6.1).</summary>
internal static class ParameterResolver
{
    /// <summary>The calendar of a relative range has no period that ended.</summary>
    public const string NoPeriod = "no_period";

    public static Result<IReadOnlyDictionary<string, JsonElement>> Resolve(ReportTemplate template, IReadOnlyDictionary<string, JsonElement> given, DateTimeOffset now, DateTimeZone zone, IOpeningHours? hours)
    {
        if (given.Keys.FirstOrDefault(name => template.Parameters.All(p => p.Name != name)) is { } unknown)
        {
            return ReportErrors.ParameterInvalid(unknown, "unknown");
        }

        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var parameter in template.Parameters)
        {
            var value = given.TryGetValue(parameter.Name, out var own) && own.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? own : parameter.Default;
            if (value is not { ValueKind: not JsonValueKind.Null } set)
            {
                if (parameter.Required)
                {
                    return ReportErrors.ParameterInvalid(parameter.Name, "missing");
                }

                continue;
            }

            if (ParameterValues.Check(parameter.Kind, parameter.Options, set) is { } reason)
            {
                return ReportErrors.ParameterInvalid(parameter.Name, reason);
            }

            if (parameter.Kind == ParameterKind.TimeRange)
            {
                if (ReportRange.Parse(set)!.Resolve(now, zone, hours) is not { } range)
                {
                    return ReportErrors.ParameterInvalid(parameter.Name, NoPeriod);
                }

                var (from, to) = range;
                if (from >= to)
                {
                    return ReportErrors.ParameterInvalid(parameter.Name, "range");
                }

                set = ReportRange.ToJson(from, to);
            }

            values[parameter.Name] = set;
        }

        return values;
    }
}
