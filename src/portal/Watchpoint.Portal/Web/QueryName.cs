namespace Watchpoint.Portal.Web;

/// <summary>A value of an enumeration in an address: by its name as in the answers, not by number.</summary>
internal static class QueryName
{
    /// <summary>False when there is a text and it names nothing.</summary>
    public static bool TryRead<T>(string? text, out T? value)
        where T : struct, Enum
    {
        value = Enum.TryParse<T>(text, ignoreCase: true, out var known) && text.All(char.IsAsciiLetter) ? known : null;
        return text is null || value is not null;
    }
}
