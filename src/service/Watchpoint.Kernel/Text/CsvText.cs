namespace Watchpoint.Kernel.Text;

/// <summary>Text in CSV files (RFC 4180): the one place where text from users and devices goes into one.</summary>
public static class CsvText
{
    /// <summary>
    /// Quotes a text when it needs it. A text that a spreadsheet would run as a formula (<c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, tab or return
    /// at the start) gets an apostrophe in front. Not for numbers: write those as they are.
    /// </summary>
    /// <param name="value">The text.</param>
    /// <returns>The field; empty for none.</returns>
    public static string Field(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
    }
}
