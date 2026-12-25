using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Templates;

/// <summary>
/// Finds the template of a message: the site's override first, then the shipped default; the culture falls back from <c>fr-CA</c> to
/// <c>fr</c> to <c>en</c>, and a named template missing for a channel falls back to the default template of the kind.
/// </summary>
/// <param name="defaults">The shipped templates.</param>
internal sealed class TemplateCatalog(DefaultTemplates defaults)
{
    public DefaultTemplates Defaults => defaults;

    public NotificationTemplate? Find(Snapshot config, string? key, NotificationKind kind, ChannelKind channel, string culture)
    {
        ArgumentNullException.ThrowIfNull(config);
        var defaultKey = DefaultTemplates.KeyPrefix + kind.Value;
        foreach (var k in key is null || key == defaultKey ? [defaultKey] : new[] { key, defaultKey })
        {
            foreach (var c in Cultures(culture))
            {
                if (config.Templates.TryGetValue((k, channel, c), out var stored))
                {
                    return stored.Template;
                }

                if (defaults.Find(k, channel, c) is { } shipped)
                {
                    return shipped;
                }
            }
        }

        // A custom kind without its own template uses the custom one.
        return kind == NotificationKind.Custom ? null : Find(config, null, NotificationKind.Custom, channel, culture) is { } custom ? custom with { Kind = kind } : null;
    }

    /// <summary>The shipped template of a kind, whatever the site has.</summary>
    public NotificationTemplate? Shipped(NotificationKind kind, ChannelKind channel, string culture) =>
        Cultures(culture).Select(c => defaults.Find(DefaultTemplates.KeyPrefix + kind.Value, channel, c)).FirstOrDefault(t => t is not null)
        ?? (kind == NotificationKind.Custom ? null : Shipped(NotificationKind.Custom, channel, culture));

    private static IEnumerable<string> Cultures(string culture)
    {
        if (!string.IsNullOrEmpty(culture))
        {
            yield return culture;
            var language = DefaultTemplates.Language(culture);
            if (language != culture)
            {
                yield return language;
            }
        }

        if (culture != "en")
        {
            yield return "en";
        }
    }
}
