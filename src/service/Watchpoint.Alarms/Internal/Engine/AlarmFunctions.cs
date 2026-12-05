using Watchpoint.Expressions.Contracts;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>The functions the alarm environment adds to the expression language (spec ALM §6).</summary>
public static class AlarmFunctions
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
}
