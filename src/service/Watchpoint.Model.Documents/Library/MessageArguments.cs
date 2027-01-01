namespace Watchpoint.Model.Documents.Library;

/// <summary>Finds the arguments that an ICU message names, also inside the branches of a <c>select</c> or <c>plural</c>.</summary>
internal static class MessageArguments
{
    /// <summary>Gets the names, each once, in the order of the text.</summary>
    /// <param name="text">The ICU message.</param>
    public static IReadOnlyCollection<string> Of(string text)
    {
        var names = new List<string>();
        var at = 0;
        Message(text, ref at, names);
        return [.. names.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Reads text up to the brace that closes it, or to the end.</summary>
    private static void Message(string text, ref int at, List<string> names)
    {
        while (at < text.Length && text[at] != '}')
        {
            if (text[at] == '\'' && at + 1 < text.Length && text[at + 1] is '{' or '}')
            {
                // Quoted: a brace that is only text.
                var end = text.IndexOf('\'', at + 1);
                at = end < 0 ? text.Length : end + 1;
            }
            else if (text[at++] == '{')
            {
                Argument(text, ref at, names);
            }
        }
    }

    /// <summary>Reads <c>name}</c> or <c>name, kind, branches}</c>; every brace within is a message of its own.</summary>
    private static void Argument(string text, ref int at, List<string> names)
    {
        var end = text.IndexOfAny([',', '}'], at);
        if (end < 0)
        {
            at = text.Length;
            return;
        }

        names.Add(text[at..end].Trim());
        for (at = end; at < text.Length && text[at] != '}'; at++)
        {
            if (text[at] == '{')
            {
                at++;
                Message(text, ref at, names);
            }
        }

        at = Math.Min(at + 1, text.Length);
    }
}
