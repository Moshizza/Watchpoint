using System.Collections.Concurrent;
using System.Data.Common;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Scheduling.Internal.Storage;

namespace Watchpoint.Scheduling.Internal.Configuration;

/// <summary>
/// Applies the published <c>scheduling.*</c> entries (spec CFG §7.1): calendars and holiday sets are written in the publish transaction and
/// evaluated from the commit on. Publishing is the only writer of <c>wp_scheduling.calendars</c> and <c>holiday_sets</c>, and publishes are
/// serialised, so nothing is locked between the prepare and the complete; but nobody starts to use a calendar that is being deleted or renamed.
/// </summary>
/// <param name="calendars">The calendars in force.</param>
/// <param name="documents">The documents and their rules.</param>
/// <param name="store">The store.</param>
/// <param name="uses">Who uses the calendars.</param>
internal sealed class SchedulingConfigApplier(CalendarService calendars, SchedulingConfigDocuments documents, ICalendarStore store, CalendarUses uses) : IConfigApplier
{
    private readonly ConcurrentDictionary<ChangeSetId, (SchedulingWrite Write, IDisposable Closed)> _prepared = new();

    /// <inheritdoc />
    public string Module => SchedulingDocuments.Module;

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);
        List<HolidaySet> sets = [];
        List<HolidaySetId> deletedSets = [];
        List<Calendar> changed = [];
        List<CalendarId> deleted = [];
        List<AppliedEntry> applied = [];
        foreach (var entry in entries)
        {
            var before = await documents.LoadAsync(entry.Ref.Type, entry.Ref.Id, ct).ConfigureAwait(false);
            if (Refusal(entry, before) is { } refused)
            {
                return refused;
            }

            var version = (before?.Version ?? 0) + 1;
            ConfigDocument? after = null;
            try
            {
                switch (entry.Ref.Type, entry.Operation)
                {
                    case (SchedulingDocuments.CalendarType, EntryOperation.Delete):
                        deleted.Add(CalendarId.From(entry.Ref.Id));
                        break;
                    case (SchedulingDocuments.HolidaySetType, EntryOperation.Delete):
                        deletedSets.Add(HolidaySetId.From(entry.Ref.Id));
                        break;
                    case (SchedulingDocuments.CalendarType, _):
                        var calendar = SchedulingDocuments.ReadCalendar(entry.Ref.Id, version, entry.Content!.Value);
                        if (SchedulingConfigDocuments.Check(calendar) is [var first, ..])
                        {
                            return first.Error;
                        }

                        changed.Add(calendar);
                        after = SchedulingConfigDocuments.Document(calendar);
                        break;
                    default:
                        var set = SchedulingDocuments.ReadHolidaySet(entry.Ref.Id, version, entry.Content!.Value);
                        sets.Add(set);
                        after = SchedulingConfigDocuments.Document(set);
                        break;
                }
            }
            catch (DocumentValueException)
            {
                return Invalid(entry, "content_invalid");
            }

            applied.Add(new AppliedEntry(entry.Ref, entry.Operation, after?.Version ?? 0, before?.Content, after?.Content));
        }

        if (KeyTwice(changed, deleted) is { } conflict)
        {
            return conflict;
        }

        // The keys that go: from here to the complete or abort nobody starts to use them.
        var gone = deleted.Select(calendars.Find).Concat(changed.Select(c => calendars.Find(c.Id) is { } live && live.Key != c.Key ? live : null)).OfType<Calendar>().Select(c => c.Key).ToList();
        if (!(await uses.CloseAsync(gone, context.Entries, ct).ConfigureAwait(false)).TryGetValue(out var closed, out var used))
        {
            return used;
        }

        var kept = false;
        try
        {
            var write = new SchedulingWrite(sets, deletedSets, changed, deleted);
            await store.WriteAsync(write, connection, transaction, ct).ConfigureAwait(false);
            _prepared[context.ChangeSet] = (write, closed);
            kept = true;
            return applied;
        }
        finally
        {
            if (!kept)
            {
                closed.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_prepared.TryRemove(context.ChangeSet, out var prepared))
        {
            try
            {
                calendars.ApplyCommitted(prepared.Write);
            }
            finally
            {
                prepared.Closed.Dispose();
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_prepared.TryRemove(context.ChangeSet, out var prepared))
        {
            prepared.Closed.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(objects);
        if (objects.Count > 0)
        {
            var (stored, sets) = await store.LoadAsync(ct).ConfigureAwait(false);
            calendars.Load(stored, sets);
        }
    }

    private static Error? Refusal(DraftEntry entry, ConfigDocument? live) => (entry.Ref.Type, entry.Operation) switch
    {
        (not (SchedulingDocuments.CalendarType or SchedulingDocuments.HolidaySetType), _) =>
            Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", entry.Ref.Type), ("module", SchedulingDocuments.Module)),
        (_, EntryOperation.Create) when live is not null => Invalid(entry, "id_taken"),
        (SchedulingDocuments.CalendarType, EntryOperation.Update or EntryOperation.Delete) when live is null => SchedulingErrors.CalendarNotFound(CalendarId.From(entry.Ref.Id)),
        (_, EntryOperation.Update or EntryOperation.Delete) when live is null => SchedulingErrors.HolidaySetNotFound(HolidaySetId.From(entry.Ref.Id)),
        (_, EntryOperation.Create or EntryOperation.Update) when entry.Content is null => Invalid(entry, "content_required"),
        _ => null,
    };

    private static Error Invalid(DraftEntry entry, string reason) =>
        Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", reason), ("type", entry.Ref.Type), ("id", entry.Ref.Id));

    /// <summary>What only all the entries together decide: every key is still unique.</summary>
    private Error? KeyTwice(List<Calendar> changed, List<CalendarId> deleted)
    {
        var touched = changed.Select(c => c.Id).Concat(deleted).ToHashSet();
        var keys = calendars.Calendars.Where(c => !touched.Contains(c.Id)).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        return changed.Find(c => !keys.Add(c.Key)) is { } twice ? SchedulingErrors.CalendarKeyTaken(twice.Key) : null;
    }
}
