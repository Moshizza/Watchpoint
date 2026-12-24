using System.Globalization;
using System.Runtime.CompilerServices;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;

namespace Watchpoint.Scheduling.Internal.Configuration;

/// <summary>
/// The live <c>scheduling.*</c> documents and their rules beyond the schema (spec CFG §4, SCH §3): readable dates, known time zone, ranges
/// that end after they start and do not overlap, unique key, and a calendar other objects use is neither deleted nor renamed.
/// </summary>
/// <param name="calendars">The calendars in force.</param>
/// <param name="uses">Who uses the calendars.</param>
internal sealed class SchedulingConfigDocuments(CalendarService calendars, CalendarUses uses) : IConfigModuleDocuments
{
    /// <inheritdoc />
    public string Module => SchedulingDocuments.Module;

    /// <summary>The document of a calendar.</summary>
    /// <param name="calendar">The calendar.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Document(Calendar calendar)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        return new(new ConfigObjectRef(SchedulingDocuments.CalendarType, calendar.Id.Value), calendar.Version, SchedulingDocuments.Of(calendar));
    }

    /// <summary>The document of a holiday set.</summary>
    /// <param name="set">The holiday set.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Document(HolidaySet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        return new(new ConfigObjectRef(SchedulingDocuments.HolidaySetType, set.Id.Value), set.Version, SchedulingDocuments.Of(set));
    }

    /// <inheritdoc />
    public Task<ConfigDocument?> LoadAsync(string type, Guid id, CancellationToken ct) => Task.FromResult(type switch
    {
        SchedulingDocuments.CalendarType when calendars.Find(CalendarId.From(id)) is { } calendar => Document(calendar),
        SchedulingDocuments.HolidaySetType when calendars.FindHolidaySet(HolidaySetId.From(id)) is { } set => Document(set),
        _ => null,
    });

    /// <inheritdoc />
    public async IAsyncEnumerable<ConfigDocument> ListAsync(string type, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        var documents = type switch
        {
            SchedulingDocuments.CalendarType => calendars.Calendars.OrderBy(c => c.Id.Value).Select(Document),
            SchedulingDocuments.HolidaySetType => calendars.HolidaySets.OrderBy(h => h.Id.Value).Select(Document),
            _ => [],
        };
        foreach (var document in documents)
        {
            ct.ThrowIfCancellationRequested();
            yield return document;
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(draft);
        if (entry.Operation == EntryOperation.Delete)
        {
            // Holiday sets are referred to by documents: CFG checks them.
            return entry.Ref.Type == SchedulingDocuments.CalendarType && calendars.Find(CalendarId.From(entry.Ref.Id)) is { } gone
                ? await GoneAsync(gone, null, draft, ct).ConfigureAwait(false)
                : [];
        }

        if (entry.Content is not { } content)
        {
            return [];
        }

        try
        {
            if (entry.Ref.Type == SchedulingDocuments.HolidaySetType)
            {
                SchedulingDocuments.ReadHolidaySet(entry.Ref.Id, 0, content);
                return [];
            }

            var calendar = SchedulingDocuments.ReadCalendar(entry.Ref.Id, 0, content);
            List<Problem> problems = [.. Check(calendar).Select(p => Problem(p.Error, p.Path))];
            if (await KeyTakenAsync(calendar, draft, ct).ConfigureAwait(false))
            {
                problems.Add(Problem(SchedulingErrors.CalendarKeyTaken(calendar.Key), "/key"));
            }

            if (calendars.Find(calendar.Id) is { } live && live.Key != calendar.Key)
            {
                problems.AddRange(await GoneAsync(live, "/key", draft, ct).ConfigureAwait(false));
            }

            return problems;
        }
        catch (DocumentValueException ex)
        {
            return [Problem(CommonErrors.InvalidFormat(ex.Expected), ex.Path)];
        }
    }

    /// <summary>The rules of one calendar, whatever the others are.</summary>
    /// <param name="calendar">The calendar.</param>
    /// <returns>The errors with the JSON pointers of the values.</returns>
    public static IReadOnlyList<(Error Error, string Path)> Check(Calendar calendar)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        List<(Error, string)> errors = [];
        if (calendar.TimeZone is { } zone && !SiteTimeZone.FromIana(zone).IsSuccess)
        {
            errors.Add((SchedulingErrors.TimezoneInvalid(zone), "/timeZone"));
        }

        foreach (var (day, ranges) in calendar.Weekly)
        {
            AddRanges(errors, ranges, "/weekly/" + day.ToString().ToLowerInvariant());
        }

        var dates = new HashSet<DateOnly>();
        for (var i = 0; i < calendar.Exceptions.Count; i++)
        {
            var exception = calendar.Exceptions[i];
            var at = "/exceptions/" + i.ToString(CultureInfo.InvariantCulture);
            if (!dates.Add(exception.Date))
            {
                errors.Add((Error.Create(ErrorKind.Validation, CommonErrorCodes.ValueDuplicate.Value, ("value", SchedulingDocuments.DateText(exception.Date))), at + "/date"));
            }

            AddCustom(errors, exception.Mode, exception.Ranges, at);
        }

        for (var i = 0; i < calendar.HolidaySets.Count; i++)
        {
            AddCustom(errors, calendar.HolidaySets[i].Mode, calendar.HolidaySets[i].Ranges, "/holidaySets/" + i.ToString(CultureInfo.InvariantCulture));
        }

        if (calendar.ValidFrom is { } from && calendar.ValidUntil is { } until && until < from)
        {
            errors.Add((SchedulingErrors.RangeInvalid(SchedulingDocuments.DateText(from), SchedulingDocuments.DateText(until)), "/validUntil"));
        }

        return errors;
    }

    /// <summary>The problems of a key that goes: an error while objects use it, those the draft itself creates or changes included; a warning for users' own settings.</summary>
    private async ValueTask<IReadOnlyList<Problem>> GoneAsync(Calendar calendar, string? path, IDraftView draft, CancellationToken ct)
    {
        var users = await uses.UsersAsync(calendar.Key, draft.Entries, ct).ConfigureAwait(false);
        var blocking = users.Where(u => u.PersonalTo is null).Select(u => new ObjectUse(u.Kind, u.Id, u.Name, u.Permission)).ToList();
        List<Problem> problems = blocking.Count == 0 ? [] : [ObjectsInUse.Problem(SchedulingErrors.CalendarInUseCode, path, blocking, ("calendar", calendar.Key))];

        // Nobody but the user can change these: how many, not whose.
        if (users.Select(u => u.PersonalTo).OfType<Guid>().Distinct().Count() is > 0 and var personal)
        {
            problems.Add(new Problem(ProblemSeverity.Warning, SchedulingErrors.CalendarQuietHoursCode,
                new Dictionary<string, object?> { ["calendar"] = calendar.Key, ["count"] = personal }, null, path, []));
        }

        return problems;
    }

    private static void AddCustom(List<(Error, string)> errors, ExceptionMode mode, IReadOnlyList<TimeRange>? ranges, string path)
    {
        if (mode != ExceptionMode.Custom)
        {
            return;
        }

        if (ranges is null or { Count: 0 })
        {
            errors.Add((Error.Create(ErrorKind.Validation, CommonErrorCodes.ValueRequired.Value), path + "/ranges"));
            return;
        }

        AddRanges(errors, ranges, path + "/ranges");
    }

    private static void AddRanges(List<(Error, string)> errors, IReadOnlyList<TimeRange> ranges, string path)
    {
        var sorted = ranges.Select((r, i) => (Range: r, Path: $"{path}/{i.ToString(CultureInfo.InvariantCulture)}")).OrderBy(r => r.Range.Start).ToList();
        for (var i = 0; i < sorted.Count; i++)
        {
            var (start, end) = SchedulingDocuments.RangeText(sorted[i].Range);
            if (!sorted[i].Range.Validate().IsSuccess)
            {
                errors.Add((SchedulingErrors.RangeInvalid(start, end), sorted[i].Path));
            }
            else if (i > 0 && (sorted[i - 1].Range.IsEndMidnightNextDay || sorted[i - 1].Range.End > sorted[i].Range.Start))
            {
                var previous = SchedulingDocuments.RangeText(sorted[i - 1].Range);
                errors.Add((SchedulingErrors.RangeOverlap($"{previous.Start}–{previous.End}", $"{start}–{end}"), sorted[i].Path));
            }
        }
    }

    private static Problem Problem(Error error, string? path) => new(ProblemSeverity.Error, error.Code.Value, error.Args, null, path, []);

    /// <summary>Whether a live calendar has the key and keeps it in the draft. Two calendars created with one key are refused by the applier.</summary>
    private async ValueTask<bool> KeyTakenAsync(Calendar calendar, IDraftView draft, CancellationToken ct)
    {
        if (!calendars.Get(calendar.Key).TryGetValue(out var holder, out _) || holder.Id == calendar.Id)
        {
            return false;
        }

        var state = await draft.GetAsync(new ConfigObjectRef(SchedulingDocuments.CalendarType, holder.Id.Value), ct).ConfigureAwait(false);
        return state.Source switch
        {
            DraftObjectSource.Deleted or DraftObjectSource.Missing => false,
            DraftObjectSource.Draft => SchedulingDocuments.KeyOf(state.Document?.Content) == calendar.Key,
            _ => true,
        };
    }
}
