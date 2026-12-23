using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Scheduling.Internal.Configuration;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Scheduling.Internal.Storage;

/// <summary>The scheduling configuration a publish writes (spec CFG §7.1), with the versions the objects get.</summary>
/// <param name="HolidaySets">The holiday sets created or replaced.</param>
/// <param name="DeletedHolidaySets">The holiday sets deleted.</param>
/// <param name="Calendars">The calendars created or replaced.</param>
/// <param name="DeletedCalendars">The calendars deleted.</param>
internal sealed record SchedulingWrite(
    IReadOnlyList<HolidaySet> HolidaySets,
    IReadOnlyList<HolidaySetId> DeletedHolidaySets,
    IReadOnlyList<Calendar> Calendars,
    IReadOnlyList<CalendarId> DeletedCalendars);

/// <summary>The stored calendars and holiday sets (<c>wp_scheduling</c>, spec SCH §6).</summary>
internal interface ICalendarStore
{
    /// <summary>Reads every calendar and holiday set.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The calendars and the holiday sets.</returns>
    Task<(IReadOnlyList<Calendar> Calendars, IReadOnlyList<HolidaySet> HolidaySets)> LoadAsync(CancellationToken ct);

    /// <summary>Writes the changes within the publish transaction. A row whose version changed meanwhile fails the write.</summary>
    /// <param name="write">The changes.</param>
    /// <param name="connection">The configuration database connection.</param>
    /// <param name="transaction">The publish transaction.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task WriteAsync(SchedulingWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct);
}

/// <summary>Reads and writes <c>wp_scheduling.calendars</c> and <c>wp_scheduling.holiday_sets</c>.</summary>
/// <param name="factory">The context factory.</param>
internal sealed class EfCalendarStore(IDbContextFactory<SchedulingDbContext> factory) : ICalendarStore
{
    /// <inheritdoc />
    public async Task<(IReadOnlyList<Calendar> Calendars, IReadOnlyList<HolidaySet> HolidaySets)> LoadAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var calendars = await db.Calendars.ToListAsync(ct).ConfigureAwait(false);
        var sets = await db.HolidaySets.ToListAsync(ct).ConfigureAwait(false);
        return ([.. calendars.Select(ToCalendar)], [.. sets.Select(ToHolidaySet)]);
    }

    /// <inheritdoc />
    public async Task WriteAsync(SchedulingWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);

        // Deletes first: a calendar created in the same publish may take the key of one it deletes.
        if (write.DeletedCalendars.Count > 0)
        {
            await db.Calendars.Where(c => write.DeletedCalendars.Contains(c.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        if (write.DeletedHolidaySets.Count > 0)
        {
            await db.HolidaySets.Where(h => write.DeletedHolidaySets.Contains(h.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        foreach (var set in write.HolidaySets)
        {
            var row = await db.HolidaySets.AsTracking().FirstOrDefaultAsync(h => h.Id == set.Id, ct).ConfigureAwait(false);
            if (row is null)
            {
                row = new HolidaySetEntity { Id = set.Id, RowVersion = set.Version };
                db.HolidaySets.Add(row);
            }
            else
            {
                Expect(db, row, set.Version);
            }

            row.Name = set.Name;
            row.CountryCode = set.CountryCode;
            row.HolidaysJson = SchedulingDocuments.HolidaysJson(set).ToJsonString();
        }

        List<CalendarEntity> renamed = [];
        foreach (var calendar in write.Calendars)
        {
            var row = await db.Calendars.AsTracking().FirstOrDefaultAsync(c => c.Id == calendar.Id, ct).ConfigureAwait(false);
            if (row is null)
            {
                row = new CalendarEntity { Id = calendar.Id, RowVersion = calendar.Version };
                db.Calendars.Add(row);
            }
            else
            {
                Expect(db, row, calendar.Version);
                if (row.Key != calendar.Key)
                {
                    renamed.Add(row);
                }
            }

            row.Key = calendar.Key;
            row.Name = calendar.Name;
            row.TimeZone = calendar.TimeZone;
            row.WeeklyJson = SchedulingDocuments.WeeklyJson(calendar).ToJsonString();
            row.ExceptionsJson = SchedulingDocuments.ExceptionsJson(calendar).ToJsonString();
            row.HolidaySetsJson = SchedulingDocuments.HolidaySetsJson(calendar).ToJsonString();
            row.ValidFrom = calendar.ValidFrom;
            row.ValidUntil = calendar.ValidUntil;
        }

        // Keys are unique at every statement: renamed calendars leave theirs first, so that two calendars can exchange keys.
        foreach (var row in renamed)
        {
            var id = row.Id;
            var parked = "~" + id.Value.ToString("N");
            await db.Calendars.Where(c => c.Id == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Key, parked), ct).ConfigureAwait(false);
            db.Entry(row).Property(c => c.Key).OriginalValue = parked;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The row must still have the version before <paramref name="next"/>; it is written even when no column changed.</summary>
    private static void Expect(SchedulingDbContext db, IVersioned row, long next)
    {
        var entry = db.Entry(row);
        entry.State = EntityState.Modified;
        entry.Property(nameof(IVersioned.RowVersion)).OriginalValue = next - 1;
    }

    private static Calendar ToCalendar(CalendarEntity row)
    {
        using var weekly = JsonDocument.Parse(row.WeeklyJson);
        using var exceptions = JsonDocument.Parse(row.ExceptionsJson);
        using var sets = JsonDocument.Parse(row.HolidaySetsJson);
        return new Calendar(row.Id, row.Key, row.Name, row.TimeZone, SchedulingDocuments.ReadWeekly(weekly.RootElement, string.Empty),
            SchedulingDocuments.ReadExceptions(exceptions.RootElement, string.Empty), SchedulingDocuments.ReadHolidaySetUses(sets.RootElement, string.Empty),
            row.ValidFrom, row.ValidUntil, row.RowVersion);
    }

    private static HolidaySet ToHolidaySet(HolidaySetEntity row)
    {
        using var days = JsonDocument.Parse(row.HolidaysJson);
        return new HolidaySet(row.Id, row.Name, row.CountryCode, SchedulingDocuments.ReadHolidays(days.RootElement, string.Empty), row.RowVersion);
    }
}
