using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Automations.Internal.Configuration;

/// <summary>Writes the published automations in the publish transaction (spec CFG §7.1); after the commit they are in force.</summary>
/// <param name="store">The published automations.</param>
/// <param name="uses">The calendars of a document.</param>
/// <param name="calendars">Keeps a calendar from going while this publish starts to use it.</param>
/// <param name="catalog">The automations in force.</param>
/// <param name="time">The clock.</param>
/// <param name="hooks">The secrets of the webhooks.</param>
/// <param name="logger">The logger.</param>
internal sealed class AutomationApplier(IAutomationStore store, AutomationCalendars uses, ICalendarUsage calendars, AutomationCatalog catalog, TimeProvider time, AutomationHooks? hooks = null,
    ILogger<AutomationApplier>? logger = null) : IConfigApplier
{
    private readonly ConcurrentDictionary<ChangeSetId, IDisposable> _held = new();

    /// <inheritdoc />
    public string Module => AutomationDocuments.ModuleName;

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);
        var live = (await store.ListAsync(ct).ConfigureAwait(false)).ToDictionary(r => r.Id);
        List<AutomationRecord> written = [];
        List<(Guid Id, long Version)> replaced = [];
        List<AppliedEntry> applied = [];
        foreach (var entry in entries)
        {
            var before = live.GetValueOrDefault(entry.Ref.Id);
            var reason = entry.Operation switch
            {
                EntryOperation.Create when before is not null => "id_taken",
                EntryOperation.Update or EntryOperation.Delete when before is null => "not_found",
                EntryOperation.Create or EntryOperation.Update when AutomationReader.KeyOf(entry.Content) is null => "content_required",
                _ => null,
            };
            if (reason is not null)
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", reason), ("type", entry.Ref.Type), ("id", entry.Ref.Id));
            }

            if (before is not null)
            {
                replaced.Add((before.Id, before.Version));
            }

            var version = 0L;
            if (entry.Operation != EntryOperation.Delete)
            {
                version = (before?.Version ?? 0) + 1;
                written.Add(new AutomationRecord
                {
                    Id = entry.Ref.Id,
                    Key = AutomationReader.KeyOf(entry.Content)!,
                    Document = entry.Content!.Value.GetRawText(),
                    Version = version,
                    PublishedAt = time.GetUtcNow(),
                });
            }

            applied.Add(new AppliedEntry(entry.Ref, entry.Operation, version, before is null ? null : AutomationDocuments.Of(before).Content,
                entry.Operation == EntryOperation.Delete ? null : entry.Content));
        }

        var gone = replaced.Select(r => r.Id).ToHashSet();
        var keys = live.Values.Where(r => !gone.Contains(r.Id)).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        if (written.FirstOrDefault(r => !keys.Add(r.Key)) is { } twice)
        {
            return Error.Create(ErrorKind.Validation, AutomationErrors.KeyDuplicate, ("key", twice.Key));
        }

        var named = entries.Where(e => e.Operation != EntryOperation.Delete).SelectMany(uses.ReferencesIn).Select(r => r.Calendar).Distinct(StringComparer.Ordinal);
        if (!calendars.Begin(named, context.Entries).TryGetValue(out var lease, out var missing))
        {
            return missing;
        }

        try
        {
            await store.WriteAsync(new AutomationWrite(written, replaced), connection, transaction, ct).ConfigureAwait(false);
        }
        catch
        {
            lease.Dispose();
            throw;
        }

        _held[context.ChangeSet] = lease;
        return applied;
    }

    /// <inheritdoc />
    public async ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        try
        {
            await catalog.LoadAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await Release(context).ConfigureAwait(false);
        }

        ArgumentNullException.ThrowIfNull(applied);
        foreach (var gone in applied.Where(a => a.Operation == EntryOperation.Delete))
        {
            try
            {
                await (hooks?.ForgetAsync(AutomationId.From(gone.Ref.Id), ct) ?? Task.CompletedTask).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // It is published: a secret nobody can use any more does not undo that.
            catch (Exception ex) when (ex is not OperationCanceledException && logger is not null)
#pragma warning restore CA1031
            {
                AutomationsLog.HookSecretLeft(logger, gone.Ref.Id, ex);
            }
        }
    }

    /// <inheritdoc />
    public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct) => Release(context);

    /// <inheritdoc />
    public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct) => new(catalog.LoadAsync(ct));

    private ValueTask Release(ConfigApplyContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_held.TryRemove(context.ChangeSet, out var lease))
        {
            lease.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
