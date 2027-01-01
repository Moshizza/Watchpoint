using System.Globalization;
using Watchpoint.Kernel.Time;

namespace Watchpoint.Kernel.Text;

/// <summary>
/// An argument of an error or a message as text (spec K §5.4), for the ways that carry texts only: between nodes, in a stored
/// record, in an answer of the API. A time keeps the one form that the reader's client knows as a time.
/// </summary>
public static class ArgumentText
{
    /// <summary>Writes an argument down.</summary>
    /// <param name="value">The argument (allowed types in spec K §5.4).</param>
    /// <returns>A time as <c>yyyy-MM-ddTHH:mm:ss.fffZ</c>, a list with commas, anything else in the invariant culture; <see langword="null"/> for none.</returns>
    public static string? Of(object? value) => value switch
    {
        null => null,
        string text => text,
        DateTimeOffset time => UtcDateTimeOffsetConverter.Format(time),
        IReadOnlyList<string> list => string.Join(", ", list),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };
}
