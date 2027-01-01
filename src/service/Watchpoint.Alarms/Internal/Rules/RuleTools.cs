using System.Globalization;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Api.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>A device the scope of a rule matches, as the scope preview lists it.</summary>
/// <param name="Id">The device.</param>
/// <param name="Name">Its name.</param>
/// <param name="Type">Its type.</param>
/// <param name="Location">Its location.</param>
internal sealed record ScopePreviewDevice(DeviceId Id, string Name, string Type, LocationId Location);

/// <summary>The devices a rule scope matches (spec ALM §8 <c>scope-preview</c>).</summary>
/// <param name="Count">How many devices match.</param>
/// <param name="Sample">The first <see cref="RuleTools.SampleSize"/> of them, by name.</param>
internal sealed record ScopePreview(int Count, IReadOnlyList<ScopePreviewDevice> Sample);

/// <summary>A diagnostic of a tested expression.</summary>
/// <param name="Severity">The severity (<c>error</c> or <c>warning</c>).</param>
/// <param name="Code">The code (EXP §7, or <c>expr.eval.*</c> when evaluation failed).</param>
/// <param name="Start">The start of the source span.</param>
/// <param name="Length">The length of the source span.</param>
/// <param name="Args">The arguments of the message.</param>
internal sealed record ConditionDiagnostic(string Severity, string Code, int Start, int Length, IReadOnlyDictionary<string, object?> Args);

/// <summary>An expression evaluated with the current values of a device (spec ALM §8 <c>test-condition</c>).</summary>
/// <param name="Value">The value, when the expression compiled and evaluated.</param>
/// <param name="Type">The static type of the expression (<c>bool</c>, <c>int</c>, <c>list&lt;string&gt;</c>…), when it compiled.</param>
/// <param name="Diagnostics">Compile diagnostics, and the evaluation error if there was one.</param>
internal sealed record ConditionTest(WpValue? Value, string? Type, IReadOnlyList<ConditionDiagnostic> Diagnostics);

/// <summary>The rule authoring helpers of the configuration UI: scope preview and condition test (spec ALM §8, UIF §9).</summary>
internal sealed class RuleTools(IDeviceFactsSource facts, IRuleEnvironment environment, RuleCompiler compiler, IAlarmDeviceSource devices, ICalendarProbe calendars,
    TimeProvider clock, Func<SiteTimeZone> zone)
{
    /// <summary>The most devices the preview lists.</summary>
    public const int SampleSize = 50;

    /// <summary>Counts the devices a scope matches and lists the first of them by name.</summary>
    /// <param name="scope">The scope.</param>
    /// <returns>The preview.</returns>
    public ScopePreview Preview(RuleScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var matching = facts.All().Where(f => ScopeResolver.Check(scope, f)).ToList();
        var sample = matching.Select(f => new ScopePreviewDevice(f.Id, f.Name ?? f.Id.ToString(), f.Types.Count > 0 ? f.Types[0].Value : string.Empty, f.Locations[0]))
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Id.Value).Take(SampleSize).ToList();
        return new ScopePreview(matching.Count, sample);
    }

    /// <summary>Compiles an expression against the type of a device and evaluates it with the device's current values.</summary>
    /// <param name="expression">The expression.</param>
    /// <param name="device">The device.</param>
    /// <param name="visible">The devices the caller may see: another is unknown, and gives no value as a linked one.</param>
    /// <param name="personalDataOf">The devices whose personal data the caller may see: on others it is not known (MOD §4.6).</param>
    /// <returns>The test, or <c>registry.device.not_found</c>.</returns>
    public Result<ConditionTest> Test(string expression, DeviceId device, IVisibleScope visible, IVisibleScope personalDataOf)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if ((!visible.IsEverything && visible.Devices?.Contains(device) != true) || facts.Find(device) is not { } f)
        {
            return Error.NotFound("registry.device.not_found", ("id", device.ToString()));
        }

        var types = f.Types.Count > 0 ? environment.TypesInScope(new RuleScope(Types: [f.Types[0]])) : [];
        var compiled = compiler.CompileExpression(expression, types);
        var diagnostics = compiled.Diagnostics.Select(d => new ConditionDiagnostic(d.Severity == DiagnosticSeverity.Error ? "error" : "warning", d.Code, d.Start, d.Length, d.Args))
            .ToList();
        if (!compiled.Success)
        {
            return new ConditionTest(null, null, diagnostics);
        }

        var now = clock.GetUtcNow();
        var seen = devices.SeenBy(visible, personalDataOf);
        var context = new EvaluationContext(now, zone(), device, seen.Find(device, now), null, calendars, seen);
        var result = compiled.Expression!.Evaluate(context);
        if (result.ErrorCode is { } error)
        {
            diagnostics.Add(new ConditionDiagnostic("error", error, 0, expression.Length, new Dictionary<string, object?>()));
            return new ConditionTest(null, TypeName(compiled.Expression.ResultType), diagnostics);
        }

        return new ConditionTest(result.Value, TypeName(compiled.Expression.ResultType), diagnostics);
    }

    /// <summary>The name of a type as the UI shows it: <c>bool</c>, <c>int</c>, <c>decimal</c>, <c>string</c>, <c>list&lt;string&gt;</c>…</summary>
    /// <param name="type">The type.</param>
    /// <returns>The name.</returns>
    public static string TypeName(ExprType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var name = type.Kind.ToString().ToLower(CultureInfo.InvariantCulture);
        return type.Kind == ExprTypeKind.List && type.ItemType is { } item ? $"{name}<{TypeName(item)}>" : name;
    }
}
