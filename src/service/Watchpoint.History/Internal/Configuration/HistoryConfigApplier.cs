using System.Collections.Concurrent;
using System.Data.Common;
using Watchpoint.Configuration.Contracts;
using Watchpoint.History.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.History.Internal.Configuration;

/// <summary>
/// Applies the published <c>history.*</c> entries (spec CFG §7.1): the rows are written in the publish transaction, and after the commit the
/// history service reads them again, instead of at its next refresh. Nothing is kept in memory here: the database has the live documents.
/// </summary>
/// <param name="documents">The live documents.</param>
/// <param name="store">The stored configuration.</param>
/// <param name="signal">Tells the history service.</param>
internal sealed class HistoryConfigApplier(HistoryConfigDocuments documents, HistoryConfigStore store, HistoryConfigSignal signal) : IConfigApplier
{
    private readonly ConcurrentDictionary<ChangeSetId, IReadOnlyList<ConfigObjectRef>> _prepared = new();

    /// <inheritdoc />
    public string Module => HistoryDocuments.Module;

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);
        List<PolicyOverrideRecord> written = [];
        List<(Guid Id, long Version)> replaced = [];
        (IReadOnlyDictionary<string, int> Days, long Version)? retention = null;
        List<AppliedEntry> applied = [];
        foreach (var entry in entries)
        {
            if (HistoryConfigDocuments.Refusal(entry) is { } refused)
            {
                return refused;
            }

            var before = await documents.LoadAsync(entry.Ref.Type, entry.Ref.Id, ct).ConfigureAwait(false);
            if (Misfit(entry, before) is { } reason)
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", reason), ("type", entry.Ref.Type), ("id", entry.Ref.Id));
            }

            var version = (before?.Version ?? 0) + 1;
            ConfigDocument? after = null;
            if (entry.Ref.Type == HistoryDocuments.SettingsType)
            {
                var (days, errors) = HistoryDocuments.ReadSettings(entry.Content!.Value);
                if (errors.Count > 0)
                {
                    return errors[0].Error;
                }

                retention = (days, version);
                after = HistoryDocuments.Settings(days, version);
            }
            else
            {
                if (before is not null)
                {
                    replaced.Add((entry.Ref.Id, before.Version));
                }

                if (entry.Operation != EntryOperation.Delete)
                {
                    var (row, errors) = HistoryDocuments.ReadOverride(entry.Ref.Id, version, entry.Content!.Value);
                    if (errors.Count > 0)
                    {
                        return errors[0].Error;
                    }

                    written.Add(row);
                    after = HistoryDocuments.Override(row);
                }
            }

            applied.Add(new AppliedEntry(entry.Ref, entry.Operation, after?.Version ?? 0, before?.Content, after?.Content));
        }

        var gone = replaced.Select(r => r.Id).ToHashSet();
        var targets = (await store.GetOverridesAsync(ct).ConfigureAwait(false)).Where(o => !gone.Contains(o.Id)).Select(HistoryConfigDocuments.Target).ToHashSet();
        if (written.FirstOrDefault(row => !targets.Add(HistoryConfigDocuments.Target(row))) is { } twice)
        {
            return HistoryConfigDocuments.Duplicate(twice);
        }

        await store.WriteAsync(new HistoryConfigWrite(written, replaced, retention), connection, transaction, ct).ConfigureAwait(false);
        _prepared[context.ChangeSet] = [.. entries.Select(e => e.Ref)];
        return applied;
    }

    /// <inheritdoc />
    public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return _prepared.TryRemove(context.ChangeSet, out var objects) ? ReloadAsync(objects, ct) : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        _prepared.TryRemove(context.ChangeSet, out _);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(objects);
        if (objects.Any(o => o.Type == HistoryDocuments.OverrideType))
        {
            signal.PoliciesChanged();
        }

        if (objects.Any(o => o.Type == HistoryDocuments.SettingsType))
        {
            signal.RetentionChanged();
        }

        return ValueTask.CompletedTask;
    }

    private static string? Misfit(DraftEntry entry, ConfigDocument? live) => entry.Operation switch
    {
        EntryOperation.Create when live is not null => "id_taken",
        EntryOperation.Update or EntryOperation.Delete when live is null => "not_found",
        EntryOperation.Create or EntryOperation.Update when entry.Content is null => "content_required",
        _ => null,
    };
}
