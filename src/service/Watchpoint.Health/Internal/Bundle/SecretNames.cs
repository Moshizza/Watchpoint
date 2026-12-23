using System.Text.RegularExpressions;

namespace Watchpoint.Health.Internal.Bundle;

/// <summary>
/// The one list of names whose values are secrets, shared by the log redaction and the configuration export of a diagnostic
/// bundle (spec HLT §8). A name is compared ignoring case and the separators <c>_</c>, <c>-</c>, <c>.</c> and spaces, so
/// <c>api_key</c>, <c>api-key</c> and <c>ApiKey</c> are the same name.
/// </summary>
internal static partial class SecretNames
{
    /// <summary>Fragments that make a name secret wherever they appear in it (normalised: lower case, no separators).</summary>
    public static IReadOnlyList<string> Fragments { get; } =
    [
        "password", "passwd", "pwd", "passphrase", "secret", "token", "apikey", "authorization", "authkey", "privkey", "privatekey",
        "credential", "cookie", "community", "connectionstring", "bearer", "sessionid", "sessionkey",
    ];

    /// <summary>Words that make a name secret only as a whole word of it (<c>pin</c>, <c>userPin</c>, <c>pin_code</c>, a session <c>sid</c>; not <c>spinning</c>).</summary>
    public static IReadOnlyList<string> Words { get; } = ["pin", "sid"];

    /// <summary>Whether a property, field or parameter name holds a secret.</summary>
    /// <param name="name">The name as written (any case, with or without separators).</param>
    /// <returns><see langword="true"/> when its value must be masked.</returns>
    public static bool IsSecret(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var words = Word().Matches(name).Select(m => m.Value.ToLowerInvariant()).ToList();
        var normalized = string.Concat(words);
        return Fragments.Any(f => normalized.Contains(f, StringComparison.Ordinal)) || words.Any(w => Words.Contains(w, StringComparer.Ordinal));
    }

    // camelCase, PascalCase, ACRONYMS, snake_case, kebab-case and dotted names, split into words.
    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();
}
