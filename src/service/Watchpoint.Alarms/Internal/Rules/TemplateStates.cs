using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>What the site knows of one template (spec ALM §4.4).</summary>
/// <param name="Hash">The hash of the template the site rule was created from; <see langword="null"/> before it was installed.</param>
/// <param name="Dismissed">A user deleted the site rule of the template: it is never created again.</param>
internal sealed record TemplateState(string? Hash, bool Dismissed);

/// <summary>
/// The state of the templates of the site, kept in the alarm settings (<c>templates</c>): the template each site rule was installed from (so a later
/// change of the template is flagged, and the rule is not modified) and the templates whose rule a user deleted (dismissed, never re-created).
/// </summary>
/// <param name="store">The store.</param>
internal sealed class TemplateStates(IAlarmRuleStore store) : IDisposable
{
    /// <summary>The setting key.</summary>
    public const string SettingKey = "templates";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, TemplateState>? _states;

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>The hash of a template: its document without id, version and the fields an installation sets.</summary>
    /// <param name="template">The template.</param>
    /// <returns>The lowercase hex SHA-256.</returns>
    public static string Hash(AlarmRule template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var normalised = template with { Id = default, Version = 0, TemplateKey = null, Enabled = true };
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(normalised, AlarmJson.Info<AlarmRule>()))));
    }

    /// <summary>Gets the state of every template the site knows.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The states by template key.</returns>
    public async Task<IReadOnlyDictionary<string, TemplateState>> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return new Dictionary<string, TemplateState>(await LoadAsync(ct).ConfigureAwait(false), StringComparer.Ordinal);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Whether the template changed since its site rule was installed.</summary>
    /// <param name="states">The states.</param>
    /// <param name="template">The template.</param>
    /// <returns><see langword="true"/> when the site rule was installed from another version of the template.</returns>
    public static bool Changed(IReadOnlyDictionary<string, TemplateState> states, AlarmRule template) =>
        states.TryGetValue(template.Key, out var state) && state.Hash is { } hash && hash != Hash(template);

    /// <summary>The stored document with some states changed: a state only adds to what is known of its template.</summary>
    /// <param name="stored">The stored document, or <see langword="null"/>.</param>
    /// <param name="changes">The changes by template key: a hash replaces the stored one, a dismissed template stays dismissed.</param>
    /// <returns>The document to store.</returns>
    public static string Merge(string? stored, IReadOnlyDictionary<string, TemplateState> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var states = Parse(stored);
        foreach (var (key, change) in changes)
        {
            var known = states.GetValueOrDefault(key);
            states[key] = new TemplateState(change.Hash ?? known?.Hash, change.Dismissed || known is { Dismissed: true });
        }

        return JsonSerializer.Serialize(states, AlarmJson.Info<Dictionary<string, TemplateState>>());
    }

    /// <summary>The alarm settings changed, here or on another node: the states are read again when they are needed next.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task ForgetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        _states = null;
        _gate.Release();
    }

    private static Dictionary<string, TemplateState> Parse(string? json) =>
        json is null ? new(StringComparer.Ordinal) : new(JsonSerializer.Deserialize(json, AlarmJson.Info<Dictionary<string, TemplateState>>()) ?? [], StringComparer.Ordinal);

    private async Task<Dictionary<string, TemplateState>> LoadAsync(CancellationToken ct) =>
        _states ??= Parse(await store.GetSettingAsync(SettingKey, ct).ConfigureAwait(false));
}
