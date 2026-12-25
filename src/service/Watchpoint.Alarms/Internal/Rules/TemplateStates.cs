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

    /// <summary>Records that the site rule of a template was installed from this version of the template.</summary>
    /// <param name="template">The template.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public Task InstalledAsync(AlarmRule template, CancellationToken ct) =>
        UpdateAsync(template.Key, s => s with { Hash = Hash(template) }, ct);

    /// <summary>Records that a user deleted the site rule of a template: the template is not installed again.</summary>
    /// <param name="templateKey">The template key.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public Task DismissAsync(string templateKey, CancellationToken ct) => UpdateAsync(templateKey, s => s with { Dismissed = true }, ct);

    /// <summary>Another node changed the alarm settings: the states are read again when they are needed next.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task ForgetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        _states = null;
        _gate.Release();
    }

    private async Task UpdateAsync(string key, Func<TemplateState, TemplateState> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var states = await LoadAsync(ct).ConfigureAwait(false);
            var next = change(states.GetValueOrDefault(key) ?? new TemplateState(null, false));
            if (states.GetValueOrDefault(key) == next)
            {
                return;
            }

            states[key] = next;
            await store.SetSettingAsync(SettingKey, JsonSerializer.Serialize(states, AlarmJson.Info<Dictionary<string, TemplateState>>()), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, TemplateState>> LoadAsync(CancellationToken ct)
    {
        if (_states is null)
        {
            var json = await store.GetSettingAsync(SettingKey, ct).ConfigureAwait(false);
            _states = json is null
                ? new Dictionary<string, TemplateState>(StringComparer.Ordinal)
                : new Dictionary<string, TemplateState>(JsonSerializer.Deserialize(json, AlarmJson.Info<Dictionary<string, TemplateState>>()) ?? [], StringComparer.Ordinal);
        }

        return _states;
    }
}
