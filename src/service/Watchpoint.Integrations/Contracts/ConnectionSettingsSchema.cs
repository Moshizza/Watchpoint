using System.Text.Json;

namespace Watchpoint.Integrations.Contracts;

/// <summary>What a client needs to edit the settings of a connection (spec IRT §4.2, §10).</summary>
/// <param name="ServerType">The connector's server type.</param>
/// <param name="Settings">The settings schema (parameter schema, SCM §5.4).</param>
/// <param name="Secrets">The secret fields.</param>
/// <param name="UiHints">The schema's <c>x-wp-ui</c> extension, when present.</param>
public sealed record ConnectionSettingsSchema(string ServerType, JsonElement Settings,
    IReadOnlyList<SecretFieldSchema> Secrets, JsonElement? UiHints);

/// <summary>A secret of a connection.</summary>
/// <param name="Id">The field id.</param>
/// <param name="Kind">The secret kind (<c>password</c>, <c>token</c>…).</param>
/// <param name="Required">Whether a connection cannot be created without it.</param>
/// <param name="Pattern">Whether <paramref name="Id"/> is a prefix: the connection holds secrets named <c>&lt;Id&gt;:&lt;name&gt;</c>.</param>
public sealed record SecretFieldSchema(string Id, string Kind, bool Required, bool Pattern = false)
{
    /// <summary>Whether a connection's secret field id is this field: equal, or <c>&lt;Id&gt;:&lt;name&gt;</c> for a pattern field.</summary>
    /// <param name="fieldId">The connection's field id.</param>
    /// <returns>Whether it matches.</returns>
    public bool Matches(string fieldId)
    {
        ArgumentNullException.ThrowIfNull(fieldId);
        if (!Pattern)
        {
            return fieldId == Id;
        }

        var name = fieldId.AsSpan();
        if (name.Length <= Id.Length + 1 || !name.StartsWith(Id, StringComparison.Ordinal) || name[Id.Length] != ':')
        {
            return false;
        }

        name = name[(Id.Length + 1)..];
        if (name.Length > 64)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }
}
