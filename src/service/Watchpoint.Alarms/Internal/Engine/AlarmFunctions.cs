using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>The functions the alarm environment adds to the expression language (spec ALM §6).</summary>
internal static class AlarmFunctions
{
    /// <summary>The name of the linked state function.</summary>
    public const string LinkedState = "linkedState";

    /// <summary>
    /// Gets the declarations: <c>linkedState("&lt;linkKind&gt;", "&lt;cap&gt;.&lt;prop&gt;")</c> returns the list of current values of that property on
    /// the devices linked to the source device by that link kind.
    /// </summary>
    public static IReadOnlyDictionary<string, ExprFunction> Declared { get; } = new Dictionary<string, ExprFunction>(StringComparer.Ordinal)
    {
        [LinkedState] = new ExprFunction(2, new ExprType(ExprTypeKind.List, ExprType.Unknown)),
    };

    /// <summary>
    /// Gets the partition of the alarms of a system-scope rule (no device): <c>Partitioning.Of(rule.Id)</c> (spec ALM §5), so that the
    /// worker that consumes the <c>WP_SYS</c> records posts them to the partition that owns the rule's alarms.
    /// </summary>
    /// <param name="rule">The rule.</param>
    /// <returns>The partition.</returns>
    public static int SystemPartition(AlarmRuleId rule) => Partitioning.Of(rule.Value);
}
