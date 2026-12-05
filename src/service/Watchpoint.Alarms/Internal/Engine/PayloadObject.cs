using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>An event as expression variable <c>event</c>: <c>payload.&lt;field&gt;</c>, <c>kind</c>, <c>severity</c>, <c>sourceTime</c>.</summary>
internal sealed class PayloadObject(string kind, string severity, DateTimeOffset time, IReadOnlyDictionary<string, WpValue> payload) : IExprObject
{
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
