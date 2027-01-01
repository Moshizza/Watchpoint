using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>What an error says to the script (SCR §7): the text the UI has for its code, in the language of the identity.</summary>
internal sealed partial class ScriptErrorTexts
{
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> _languages = new(StringComparer.Ordinal);

    /// <summary>The text of an error. Details meant for developers are not part of it: they may name what the script must not know.</summary>
    /// <param name="error">The error.</param>
    /// <param name="language">The language.</param>
    /// <returns>The text; the code when it has none.</returns>
    public string Of(Error error, string language)
    {
        ArgumentNullException.ThrowIfNull(error);
        var neutral = language.Split('-')[0];
        var texts = _languages.GetOrAdd(SupportedCultures.IsSupported(neutral) ? neutral : SupportedCultures.Default, Read);
        var code = error.Code.Value;

        // A text with a plural or a choice needs the formatter of the UI.
        if (!texts.TryGetValue(code, out var text) || text.Contains(", plural,", StringComparison.Ordinal) || text.Contains(", select,", StringComparison.Ordinal))
        {
            return code;
        }

        text = Argument().Replace(text, m => error.Args.TryGetValue(m.Groups[1].Value, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty : "…");
        return code == ScriptErrors.ApiInvalidArguments && error.FieldErrors.Count > 0
            ? text + " (" + string.Join(", ", error.FieldErrors.Select(f => $"{f.Path}: {f.Code.Value}")) + ")"
            : text;
    }

    private static Dictionary<string, string> Read(string language)
    {
        using var stream = typeof(ScriptErrorTexts).Assembly.GetManifestResourceStream($"Watchpoint.Scripting.errors.{language}.json")!;
        using var document = JsonDocument.Parse(stream);
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        Add(document.RootElement, string.Empty);
        return texts;

        void Add(JsonElement node, string path)
        {
            foreach (var member in node.EnumerateObject())
            {
                var key = path.Length == 0 ? member.Name : path + "." + member.Name;
                if (member.Value.ValueKind == JsonValueKind.Object)
                {
                    Add(member.Value, key);
                }
                else
                {
                    texts[key] = member.Value.GetString()!;
                }
            }
        }
    }

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex Argument();
}
