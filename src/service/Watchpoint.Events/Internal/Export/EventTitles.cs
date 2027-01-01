using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>
/// The titles of one export in one language (spec EVT §9): device events from the type translations, system events from the
/// app translations of the UI (embedded), English when the language lacks a text, else the key.
/// </summary>
internal sealed partial class EventTitles : IDisposable
{
    private const string Fallback = "en";

    private readonly List<JsonDocument> _bundles = [];

    public EventTitles(ITypeResources? resources, string language)
    {
        var culture = language.Split('-')[0].ToLowerInvariant();
        foreach (var candidate in culture == Fallback ? [Fallback] : new[] { culture, Fallback })
        {
            if (resources is not null)
            {
                _bundles.Add(JsonDocument.Parse(resources.GetTranslationBundle(candidate, out _)));
            }

            if (typeof(EventTitles).Assembly.GetManifestResourceStream($"Watchpoint.Events.i18n.{candidate}.json") is { } app)
            {
                using (app)
                {
                    _bundles.Add(JsonDocument.Parse(app));
                }
            }
        }
    }

    /// <summary>
    /// The title of an event; a placeholder is filled from the title arguments, else from the (masked) payload. When one has no
    /// value, such as an erased name, the title is the <c>titlePlain</c> beside it (SCM §3.2); a package from before that text
    /// has the name of the event type, and without a name the value is "…".
    /// </summary>
    public string Of(JournalEvent e) => Of(e.Title, e.Payload);

    /// <summary>The same for any title.</summary>
    public string Of(Message title, IReadOnlyDictionary<string, WpValue> payload)
    {
        if (Find(title.Key) is not { } text)
        {
            return title.Key;
        }

        if (Placeholder().Matches(text).Any(m => string.IsNullOrEmpty(Argument(title, payload, m.Groups[1].Value))))
        {
            text = Find(title.Key + "Plain")
                ?? (title.Key.EndsWith(".title", StringComparison.Ordinal) ? Find(title.Key[..^"title".Length] + "name") : null)
                ?? text;
        }

        return Placeholder().Replace(text, m => Argument(title, payload, m.Groups[1].Value) is { Length: > 0 } value ? value : "…");
    }

    public void Dispose()
    {
        foreach (var bundle in _bundles)
        {
            bundle.Dispose();
        }
    }

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex Placeholder();

    private static string? Argument(Message title, IReadOnlyDictionary<string, WpValue> payload, string name)
    {
        if (title.Args.TryGetValue(name, out var arg) && arg is not null)
        {
            return arg is System.Collections.IEnumerable list and not string
                ? string.Join(", ", list.Cast<object?>().Select(i => Convert.ToString(i, CultureInfo.InvariantCulture)))
                : Convert.ToString(arg, CultureInfo.InvariantCulture);
        }

        return payload.TryGetValue(name, out var value) ? PayloadJson.Text(value) : null;
    }

    private string? Find(string key)
    {
        var parts = key.Split('.');
        foreach (var bundle in _bundles)
        {
            var node = bundle.RootElement;
            var found = true;
            foreach (var part in parts)
            {
                if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(part, out node))
                {
                    found = false;
                    break;
                }
            }

            if (found && node.ValueKind == JsonValueKind.String)
            {
                return node.GetString();
            }
        }

        return null;
    }
}
