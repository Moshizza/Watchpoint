using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>An event as expression variable <c>event</c>: <c>payload.&lt;field&gt;</c>, <c>kind</c>, <c>severity</c>, <c>sourceTime</c>.</summary>
/// <param name="kind">The kind.</param>
/// <param name="severity">The severity.</param>
/// <param name="time">The time of the source.</param>
/// <param name="payload">The fields.</param>
/// <param name="personal">The names of the personal fields; asked only when the title of an alarm is made.</param>
internal sealed class PayloadObject(string kind, string severity, DateTimeOffset time, IReadOnlyDictionary<string, WpValue> payload, Func<IReadOnlyCollection<string>> personal) : IExprObject
{
    /// <summary>Whether a field is personal: conditions may look at it, the text of an alarm never has it (spec ALM §6, MOD §4.4).</summary>
    /// <param name="field">The field.</param>
    /// <returns>Whether it is.</returns>
    public bool IsPersonal(string field) => personal().Contains(field);

    public bool TryGetMember(string name, out WpValue value)
    {
        switch (name)
        {
            case "kind":
                value = WpValue.String(kind);
                return true;
            case "severity":
                value = WpValue.String(severity);
                return true;
            case "sourceTime":
                value = WpValue.Timestamp(time);
                return true;
        }

        if (name.StartsWith("payload.", StringComparison.Ordinal) && payload.TryGetValue(name["payload.".Length..], out value))
        {
            return true;
        }

        value = WpValue.Null;
        return false;
    }

    public bool HasMember(string name) => TryGetMember(name, out var v) && v.Kind != WpValueKind.Null;

    public bool TryCallMethod(string name, IReadOnlyList<WpValue> arguments, out WpValue result)
    {
        result = WpValue.Null;
        return false;
    }
}
