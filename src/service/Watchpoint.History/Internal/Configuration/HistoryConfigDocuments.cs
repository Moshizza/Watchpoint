using System.Runtime.CompilerServices;
using Watchpoint.Configuration.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Storage;
using Watchpoint.Kernel.Results;

namespace Watchpoint.History.Internal.Configuration;

/// <summary>The live <c>history.*</c> documents and their rules beyond the schema (spec CFG §4, HIS §6, §8).</summary>
/// <param name="store">The stored configuration.</param>
internal sealed class HistoryConfigDocuments(HistoryConfigStore store) : IConfigModuleDocuments
{
    /// <inheritdoc />
    public string Module => HistoryDocuments.Module;

    /// <inheritdoc />
    public async Task<ConfigDocument?> LoadAsync(string type, Guid id, CancellationToken ct)
    {
        switch (type)
        {
            case HistoryDocuments.SettingsType when id == HistoryDocuments.SettingsId:
                var (days, version) = await store.GetRetentionAsync(ct).ConfigureAwait(false);
                return HistoryDocuments.Settings(days, version);
            case HistoryDocuments.OverrideType:
                return (await store.GetOverridesAsync(ct).ConfigureAwait(false)).FirstOrDefault(o => o.Id == id) is { } row ? HistoryDocuments.Override(row) : null;
            default:
                return null;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ConfigDocument> ListAsync(string type, [EnumeratorCancellation] CancellationToken ct)
    {
        if (type == HistoryDocuments.SettingsType)
        {
            yield return (await LoadAsync(type, HistoryDocuments.SettingsId, ct).ConfigureAwait(false))!;
        }
        else if (type == HistoryDocuments.OverrideType)
        {
            foreach (var row in await store.GetOverridesAsync(ct).ConfigureAwait(false))
            {
                yield return HistoryDocuments.Override(row);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(draft);
        if (Refusal(entry) is { } refused)
        {
            return [Problem(refused, null)];
        }

        if (entry.Operation == EntryOperation.Delete || entry.Content is not { } content)
        {
            return [];
        }

        if (entry.Ref.Type == HistoryDocuments.SettingsType)
        {
            var (days, invalid) = HistoryDocuments.ReadSettings(content);
            return invalid.Count > 0 ? [.. invalid.Select(e => Problem(e.Error, e.Path))] : await ShortenedAsync(days, ct).ConfigureAwait(false);
        }

        var (row, errors) = HistoryDocuments.ReadOverride(entry.Ref.Id, 0, content);
        if (errors.Count > 0)
        {
            return [.. errors.Select(e => Problem(e.Error, e.Path))];
        }

        var holder = (await store.GetOverridesAsync(ct).ConfigureAwait(false)).FirstOrDefault(o => o.Id != row.Id && Target(o) == Target(row));
        return holder is not null && await KeepsTargetAsync(holder, draft, ct).ConfigureAwait(false) ? [Problem(Duplicate(row), "/path")] : [];
    }

    /// <summary>What an override is about: one policy per device or type and property.</summary>
    /// <param name="row">The override.</param>
    /// <returns>The target.</returns>
    public static (string Scope, string Key, string Path) Target(PolicyOverrideRecord row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return (row.Scope, row.Key, row.Path);
    }

    /// <summary>The refusal of a second override of the same target.</summary>
    /// <param name="row">The override.</param>
    /// <returns>The error.</returns>
    public static Error Duplicate(PolicyOverrideRecord row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return Error.Create(ErrorKind.Validation, CommonErrorCodes.ValueDuplicate.Value, ("value", $"{row.Key} {row.Path}"));
    }

    /// <summary>The refusal of an operation the type does not have: the settings are updated, never created or deleted.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The error, or <see langword="null"/>.</returns>
    public static Error? Refusal(DraftEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Ref.Type switch
        {
            HistoryDocuments.OverrideType => null,
            HistoryDocuments.SettingsType when entry.Operation == EntryOperation.Update && entry.Ref.Id == HistoryDocuments.SettingsId => null,
            _ => Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", entry.Ref.Type), ("module", HistoryDocuments.Module),
                ("operation", entry.Operation.ToString().ToLowerInvariant())),
        };
    }

    /// <summary>A warning per category that keeps less than now: the history service deletes the rest after the publish.</summary>
    private async ValueTask<IReadOnlyList<Problem>> ShortenedAsync(IReadOnlyDictionary<string, int> days, CancellationToken ct)
    {
        var live = HistoryDocuments.ReadSettings((await LoadAsync(HistoryDocuments.SettingsType, HistoryDocuments.SettingsId, ct).ConfigureAwait(false))!.Content).Days;
        return [.. days.Where(d => d.Value < live[d.Key]).Select(d =>
            Problem(HistoryErrors.RetentionShortened(d.Key, live[d.Key], d.Value), "/retentionDays/" + d.Key) with { Severity = ProblemSeverity.Warning })];
    }

    private static Problem Problem(Error error, string? path) => new(ProblemSeverity.Error, error.Code.Value, error.Args, null, path, []);

    private static async ValueTask<bool> KeepsTargetAsync(PolicyOverrideRecord holder, IDraftView draft, CancellationToken ct)
    {
        var state = await draft.GetAsync(new ConfigObjectRef(HistoryDocuments.OverrideType, holder.Id), ct).ConfigureAwait(false);
        return state.Source switch
        {
            DraftObjectSource.Draft => state.Document is { } edited && Target(HistoryDocuments.ReadOverride(holder.Id, 0, edited.Content).Row) == Target(holder),
            DraftObjectSource.Live => true,
            _ => false,
        };
    }
}
