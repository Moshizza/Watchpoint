using System.Text.Json;
using System.Text.Json.Serialization;

namespace Watchpoint.Kernel.Json;

/// <summary>
/// Writes the values of an enum as <see cref="WatchpointJson"/> does, as camelCase text, and reads them whatever their case. A source-generated context names it for each of its
/// enums: its <c>UseStringEnumConverter</c> writes the names as they are in the code, whatever the naming policy of the properties.
/// </summary>
/// <typeparam name="TEnum">The enum.</typeparam>
public sealed class CamelCaseEnumConverter<TEnum> : JsonStringEnumConverter<TEnum>
    where TEnum : struct, Enum
{
    /// <summary>Initializes a new instance of the <see cref="CamelCaseEnumConverter{TEnum}"/> class.</summary>
    public CamelCaseEnumConverter()
        : base(JsonNamingPolicy.CamelCase)
    {
    }
}
