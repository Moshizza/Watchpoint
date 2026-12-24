using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NodaTime;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.Scheduling.Internal;
using Watchpoint.Scheduling.Internal.Configuration;
using Watchpoint.Scheduling.Internal.Storage;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Scheduling.Tests;

/// <summary>The <c>scheduling.*</c> configuration documents and their applier (spec CFG §4, T3.02b2), on SQLite.</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class SchedulingConfigTests : IDisposable
{
    private static readonly HolidaySetId _france = HolidaySetId.From(Guid.Parse("0f000000-0000-7000-8000-000000000001"));
    private static readonly CalendarId _office = CalendarId.From(Guid.Parse("0c000000-0000-7000-8000-000000000001"));
    private static readonly CalendarId _night = CalendarId.From(Guid.Parse("0c000000-0000-7000-8000-000000000002"));

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly FakeReferences _references = new();
    private readonly CalendarService _calendars = new(NullLogger<CalendarService>.Instance);
    private readonly List<string> _changed = [];
    private readonly Contexts _contexts;
    private readonly EfCalendarStore _store;
    private readonly SchedulingConfigDocuments _documents;
    private readonly CalendarUses _uses;
    private readonly SchedulingConfigApplier _applier;

    public SchedulingConfigTests()
    {
        _connection.Open();
        _contexts = new Contexts(_connection, TestTime.CreateProvider());
        _store = new EfCalendarStore(_contexts);
        _uses = new CalendarUses(_calendars, () => [_references], NullLogger<CalendarUses>.Instance);
        _documents = new SchedulingConfigDocuments(_calendars, _uses);
        _applier = new SchedulingConfigApplier(_calendars, _documents, _store, _uses);
        _calendars.Changed += (_, e) => _changed.Add(e.CalendarKey);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void CFG_U_080_Scheduling_documents_hold_the_whole_object()
    {
        var calendar = Office() with
        {
            Name = new LocalizedName("Office", new Dictionary<string, string> { ["fr"] = "Bureau" }),
            TimeZone = "Europe/Paris",
            Exceptions =
            [
                new CalendarException(new DateOnly(2026, 12, 24), ExceptionMode.Custom, [new TimeRange(new LocalTime(8, 0), new LocalTime(12, 30, 15))], "Christmas eve"),
                new CalendarException(new DateOnly(2026, 12, 26), ExceptionMode.Open, null, null),
            ],
            HolidaySets = [new HolidaySetUse(_france, ExceptionMode.Closed, null)],
            ValidFrom = new DateOnly(2026, 1, 1),
            ValidUntil = new DateOnly(2027, 12, 31),
        };
        var set = new HolidaySet(_france, LocalizedName.Of("France"), "FR", [new Holiday(new DateOnly(2026, 7, 14), LocalizedName.Of("Bastille Day"), true)], 3);

        var document = SchedulingDocuments.Of(calendar);
        document.GetProperty("weekly").GetProperty("monday")[1].GetProperty("end").GetString().ShouldBe("24:00");
        var read = SchedulingDocuments.ReadCalendar(_office.Value, calendar.Version, document);

        read.Key.ShouldBe("office");
        read.Name.Resolve("fr").ShouldBe("Bureau");
        read.TimeZone.ShouldBe("Europe/Paris");
        read.Weekly[IsoDayOfWeek.Monday].ShouldBe(calendar.Weekly[IsoDayOfWeek.Monday]);
        read.Exceptions[0].Ranges!.ShouldBe(calendar.Exceptions[0].Ranges!);
        read.Exceptions[0].Note.ShouldBe("Christmas eve");
        read.Exceptions[1].ShouldBe(calendar.Exceptions[1]);
        read.HolidaySets.ShouldBe(calendar.HolidaySets);
        read.ValidFrom.ShouldBe(calendar.ValidFrom);
        read.ValidUntil.ShouldBe(calendar.ValidUntil);
        JsonElement.DeepEquals(SchedulingDocuments.Of(read), document).ShouldBeTrue();

        var holidays = SchedulingDocuments.Of(set);
        var readSet = SchedulingDocuments.ReadHolidaySet(_france.Value, 3, holidays);
        readSet.CountryCode.ShouldBe("FR");
        readSet.Holidays.Single().RecursYearly.ShouldBeTrue();
        JsonElement.DeepEquals(SchedulingDocuments.Of(readSet), holidays).ShouldBeTrue();

        // A day without a name is named by its date.
        SchedulingDocuments.ReadHolidaySet(_france.Value, 1, Json("""{"name":{"default":"X"},"days":[{"date":"2026-05-01"}]}""")).Holidays.Single().Name.Default.ShouldBe("2026-05-01");
    }

    [Theory]
    [InlineData("""{"key":"a1","name":{"default":"A"},"timeZone":"Mars/Base"}""", "/timeZone", SchedulingErrors.TimezoneInvalidCode)]
    [InlineData("""{"key":"a1","name":{"default":"A"},"weekly":{"monday":[{"start":"18:00","end":"08:00"}]}}""", "/weekly/monday/0", SchedulingErrors.RangeInvalidCode)]
    [InlineData("""{"key":"a1","name":{"default":"A"},"weekly":{"friday":[{"start":"10:00","end":"12:00"},{"start":"08:00","end":"10:01"}]}}""", "/weekly/friday/0", SchedulingErrors.RangeOverlapCode)]
    [InlineData("""{"key":"a1","name":{"default":"A"},"exceptions":[{"date":"2026-02-30","mode":"closed"}]}""", "/exceptions/0/date", "common.value.invalid_format")]
    [InlineData("""{"key":"a1","name":{"default":"A"},"exceptions":[{"date":"2026-02-20","mode":"open"},{"date":"2026-02-20","mode":"closed"}]}""", "/exceptions/1/date", "common.value.duplicate")]
    [InlineData("""{"key":"a1","name":{"default":"A"},"exceptions":[{"date":"2026-02-20","mode":"custom"}]}""", "/exceptions/0/ranges", "common.value.required")]
    [InlineData("""{"key":"a1","name":{"default":"A"},"validFrom":"2026-02-20","validUntil":"2026-02-19"}""", "/validUntil", SchedulingErrors.RangeInvalidCode)]
    [InlineData("""{"key":"a1","name":{"default":"A","translations":{"fr":3}}}""", "/name/translations/fr", "common.value.invalid_format")]
    public async Task CFG_U_081_Calendar_rules_are_problems_at_the_value(string json, string path, string code)
    {
        var problem = (await _documents.ValidateAsync(Entry(_night, EntryOperation.Create, json), new View(), Ct)).Single();

        problem.Path.ShouldBe(path);
        problem.Code.ShouldBe(code);
    }

    [Fact]
    public async Task CFG_U_081_SCH_U_029_A_key_is_unique_and_a_calendar_in_use_is_neither_deleted_nor_renamed()
    {
        await PublishAsync(Entry(_office, EntryOperation.Create, OfficeJson()));
        var sameKey = Entry(_night, EntryOperation.Create, OfficeJson());
        var office = new ConfigObjectRef(SchedulingDocuments.CalendarType, _office.Value);
        var rename = Entry(_office, EntryOperation.Update, OfficeJson("renamed"), 1);
        var delete = Entry(_office, EntryOperation.Delete, null, 1);
        var live = new View { [office] = new(DraftObjectSource.Live, SchedulingConfigDocuments.Document(_calendars.Find(_office)!), 1) };

        (await _documents.ValidateAsync(sameKey, live, Ct)).Select(p => (p.Code, p.Path)).ShouldBe([(SchedulingErrors.CalendarKeyTakenCode, "/key")]);

        // The key is free when the draft deletes or renames its holder.
        (await _documents.ValidateAsync(sameKey, new View { [office] = new(DraftObjectSource.Deleted, null, 1) }, Ct)).ShouldBeEmpty();
        (await _documents.ValidateAsync(sameKey, new View { [office] = new(DraftObjectSource.Draft, new ConfigDocument(office, 2, Json(OfficeJson("renamed"))), 1) }, Ct)).ShouldBeEmpty();

        (await _documents.ValidateAsync(rename, live, Ct)).ShouldBeEmpty();
        (await _documents.ValidateAsync(delete, live, Ct)).ShouldBeEmpty();
        var rule = Guid.CreateVersion7();
        _references.Live.Add(FakeReferences.Rule("office", rule, "Forced door"));
        var used = (await _documents.ValidateAsync(rename, live, Ct)).Single();
        used.Code.ShouldBe(SchedulingErrors.CalendarInUseCode);
        used.Path.ShouldBe("/key");
        (await _documents.ValidateAsync(delete, live, Ct)).Single().Args["count"].ShouldBe(1);
        (await _documents.ValidateAsync(Entry(_office, EntryOperation.Update, OfficeJson(), 1), live, Ct)).ShouldBeEmpty("editing it without renaming it is allowed");

        // The draft itself takes the last user away, lets it use another calendar, or adds one.
        View With(params DraftEntry[] entries) => new() { [office] = live[office], Entries = entries };
        (await _documents.ValidateAsync(delete, With(delete, RuleEntry(rule, EntryOperation.Delete)), Ct)).ShouldBeEmpty();
        (await _documents.ValidateAsync(delete, With(delete, RuleEntry(rule, EntryOperation.Update, "night")), Ct)).ShouldBeEmpty();
        (await _documents.ValidateAsync(delete, With(delete, RuleEntry(rule, EntryOperation.Update, "office")), Ct)).Single().Args["count"].ShouldBe(1);
        (await _documents.ValidateAsync(delete, With(delete, RuleEntry(rule, EntryOperation.Delete), RuleEntry(Guid.CreateVersion7(), EntryOperation.Create, "office")), Ct))
            .Single().Args["count"].ShouldBe(1);

        // The applier refuses what a draft could not see.
        (await RefusedAsync(delete)).ShouldBe(SchedulingErrors.CalendarInUseCode);
        (await RefusedAsync(rename)).ShouldBe(SchedulingErrors.CalendarInUseCode);
        (await RefusedAsync(Entry(_night, EntryOperation.Create, OfficeJson("twice")), Entry(CalendarId.New(), EntryOperation.Create, OfficeJson("twice"))))
            .ShouldBe(SchedulingErrors.CalendarKeyTakenCode);

        // It sees what the other modules publish with it.
        await PublishAsync(delete, RuleEntry(rule, EntryOperation.Delete));
        _calendars.Get("office").IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task SCH_U_032_A_deletion_and_a_new_use_of_a_calendar_never_both_succeed()
    {
        await PublishAsync(Entry(_office, EntryOperation.Create, OfficeJson()));
        var delete = Entry(_office, EntryOperation.Delete, null, 1);
        var usage = _uses;

        // The use comes first: it is refused while the rule is being saved, and after it by the rule.
        var saving = usage.Begin(["office"], []).Value;
        (await RefusedAsync(delete)).ShouldBe(SchedulingErrors.CalendarInUseCode);
        _references.Live.Add(FakeReferences.Rule("office", Guid.CreateVersion7(), "Forced door"));
        saving.Dispose();
        saving.Dispose();
        (await RefusedAsync(delete)).ShouldBe(SchedulingErrors.CalendarInUseCode);
        _references.Live.Clear();

        // The deletion comes first: nobody starts to use the calendar from the prepare on, whether it succeeds...
        var context = Context();
        await using (var transaction = await _connection.BeginTransactionAsync(Ct))
        {
            (await _applier.PrepareApplyAsync([delete], _connection, transaction, context, Ct)).IsSuccess.ShouldBeTrue();
            usage.Begin(["office"], []).Error.Code.Value.ShouldBe(SchedulingErrors.CalendarNotFoundCode);
            await transaction.RollbackAsync(Ct);
        }

        // ...or is given up, which gives the calendar back.
        await _applier.AbortApplyAsync(context, Ct);
        usage.Begin(["office"], []).Value.Dispose();
        await PublishAsync(delete);
        usage.Begin(["office"], []).Error.Args["calendar"].ShouldBe("office");

        // A calendar and its first user may come in one publish; a refused deletion holds nothing back.
        usage.Begin(["office"], [Entry(_night, EntryOperation.Create, OfficeJson())]).Value.Dispose();
        await PublishAsync(Entry(_night, EntryOperation.Create, OfficeJson()));
        usage.Exists("office", []).ShouldBeTrue();
        usage.Exists("office", [Entry(_night, EntryOperation.Delete, null, 1)]).ShouldBeFalse();
        usage.Exists("office", [Entry(_night, EntryOperation.Update, OfficeJson("late"), 1)]).ShouldBeFalse();
        usage.Exists("late", [Entry(_night, EntryOperation.Update, OfficeJson("late"), 1)]).ShouldBeTrue();
    }

    [Fact]
    public async Task SCH_U_032_Many_deletions_and_uses_at_once()
    {
        for (var round = 0; round < 200; round++)
        {
            _references.Live.Clear();
            _calendars.Upsert(Office()).IsSuccess.ShouldBeTrue();
            using var start = new Barrier(2);
            var use = Task.Run(() =>
            {
                start.SignalAndWait(Ct);
                if (!((ICalendarUsage)_uses).Begin(["office"], []).TryGetValue(out var lease, out _))
                {
                    return false;
                }

                using (lease)
                {
                    _references.Live.Add(FakeReferences.Rule("office", Guid.CreateVersion7(), "Forced door"));
                }

                return true;
            }, Ct);
            var delete = Task.Run(async () =>
            {
                start.SignalAndWait(Ct);
                if (!(await _uses.CloseAsync(["office"], [], Ct)).TryGetValue(out var lease, out _))
                {
                    return false;
                }

                _calendars.ApplyCommitted(new SchedulingWrite([], [], [], [_office]));
                lease.Dispose();
                return true;
            }, Ct);

            // Both are awaited, so that no deletion runs on into the next round.
            var succeeded = await Task.WhenAll(use, delete);
            succeeded.Count(s => s).ShouldBe(1, "round " + round);
        }
    }

    [Fact]
    public async Task SCH_U_032_A_calendar_stays_closed_until_the_last_of_two_deletions_lets_go()
    {
        // A publish gives up after the next one has prepared: its abort must not open the calendar that the next one deletes.
        _calendars.Upsert(Office()).IsSuccess.ShouldBeTrue();
        var first = (await _uses.CloseAsync(["office"], [], Ct)).Value;
        var second = (await _uses.CloseAsync(["office"], [], Ct)).Value;

        first.Dispose();
        first.Dispose();
        ((ICalendarUsage)_uses).Begin(["office"], []).IsSuccess.ShouldBeFalse();

        second.Dispose();
        ((ICalendarUsage)_uses).Begin(["office"], []).Value.Dispose();
    }

    [Fact]
    public async Task SCH_U_035_Writers_at_once_never_leave_half_a_calendar()
    {
        for (var round = 0; round < 5_000; round++)
        {
            _calendars.Upsert(Office()).IsSuccess.ShouldBeTrue();
            using var start = new Barrier(2);
            void Together(Action write)
            {
                start.SignalAndWait(Ct);
                write();
            }

            await Task.WhenAll(
                Task.Run(() => Together(() => _calendars.ApplyCommitted(new SchedulingWrite([], [], [], [_office]))), Ct),
                Task.Run(() => Together(() => _calendars.Upsert(Office())), Ct));

            _calendars.Get("office").IsSuccess.ShouldBe(_calendars.Find(_office) is not null, "round " + round);
        }
    }

    [Fact]
    public async Task SCH_U_034_Users_own_settings_warn_and_do_not_keep_a_calendar()
    {
        await PublishAsync(Entry(_office, EntryOperation.Create, OfficeJson()));
        var (ann, bob) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        CalendarReference Own(Guid user, string kind) => new("office", kind, Guid.CreateVersion7(), "Somebody", "config.notifications.view") { PersonalTo = user };
        _references.Live.AddRange([Own(ann, "notifications.userSettings"), Own(ann, "notifications.subscription"), Own(bob, "notifications.subscription")]);
        var delete = Entry(_office, EntryOperation.Delete, null, 1);

        var warning = (await _documents.ValidateAsync(delete, new View(), Ct)).ShouldHaveSingleItem();

        (warning.Severity, warning.Code).ShouldBe((ProblemSeverity.Warning, SchedulingErrors.CalendarQuietHoursCode));
        warning.Args.ShouldBe(new Dictionary<string, object?> { ["calendar"] = "office", ["count"] = 2 }, ignoreOrder: true);
        _references.Live.Add(FakeReferences.Rule("office", Guid.CreateVersion7(), "Forced door"));
        (await _documents.ValidateAsync(delete, new View(), Ct)).Select(p => p.Code).ShouldBe([SchedulingErrors.CalendarInUseCode, SchedulingErrors.CalendarQuietHoursCode]);
        _references.Live.RemoveAt(3);
        await PublishAsync(delete);
        (await _uses.FindAsync(Ct)).ShouldBeEmpty("quiet hours without a calendar count as none");
    }

    [Fact]
    public async Task SCH_U_033_Objects_whose_calendar_does_not_exist_are_found_and_logged_once()
    {
        await PublishAsync(Entry(_office, EntryOperation.Create, OfficeJson()));
        var logs = new LogCollector();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        var uses = new CalendarUses(_calendars, () => [_references], factory.CreateLogger<CalendarUses>());
        var rule = FakeReferences.Rule("gone", Guid.CreateVersion7(), "Forced door");
        _references.Live.AddRange([rule, FakeReferences.Rule("office", Guid.CreateVersion7(), "Other")]);

        (await uses.FindAsync(Ct)).ShouldBe([rule]);
        await uses.FindAsync(Ct);
        logs.WithEventId(2356).Count().ShouldBe(1);

        await PublishAsync(Entry(_night, EntryOperation.Create, OfficeJson("gone")));
        (await uses.FindAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_082_Entries_are_written_in_the_transaction_and_take_effect_after_the_commit()
    {
        var monday = new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.Zero);
        var context = Context();
        IReadOnlyList<AppliedEntry> applied;
        await using (var transaction = await _connection.BeginTransactionAsync(Ct))
        {
            applied = (await _applier.PrepareApplyAsync([FranceEntry(), Entry(_office, EntryOperation.Create, OfficeJson(holidays: true))], _connection, transaction, context, Ct)).Value;
            _calendars.Get("office").IsSuccess.ShouldBeFalse("nothing is in force before the commit");
            await transaction.CommitAsync(Ct);
        }

        await _applier.CompleteApplyAsync(applied, context, Ct);

        applied.Select(a => (a.Ref.Type, a.NewVersion)).ShouldBe([(SchedulingDocuments.HolidaySetType, 1L), (SchedulingDocuments.CalendarType, 1L)]);
        applied.ShouldAllBe(a => a.Before == null && a.After != null);
        _calendars.IsActive("office", monday).ShouldBeTrue();
        _calendars.IsActive("office", monday.AddDays(1)).ShouldBeFalse("14 July is in the holiday set");
        _changed.ShouldBe(["office"]);

        // A changed holiday set changes the calendars that use it.
        _changed.Clear();
        var update = (await PublishAsync(Entry(_france, EntryOperation.Update, """{"name":{"default":"France"},"country":"FR","days":[]}""", 1))).Single();
        update.NewVersion.ShouldBe(2);
        update.Before!.Value.GetProperty("days").GetArrayLength().ShouldBe(1);
        _calendars.IsActive("office", monday.AddDays(1)).ShouldBeTrue();
        _changed.ShouldBe(["office"]);

        // Two calendars exchange their keys; then one is deleted and its key taken again, in one publish.
        await PublishAsync(Entry(_night, EntryOperation.Create, OfficeJson("night")));
        await PublishAsync(Entry(_office, EntryOperation.Update, OfficeJson("night"), 1), Entry(_night, EntryOperation.Update, OfficeJson("office"), 1));
        _calendars.Get("night").Value.Id.ShouldBe(_office);
        _calendars.Get("office").Value.Id.ShouldBe(_night);
        var third = CalendarId.New();
        await PublishAsync(Entry(third, EntryOperation.Create, OfficeJson("office")), Entry(_night, EntryOperation.Delete, null, 2));
        _calendars.Get("office").Value.Id.ShouldBe(third);
        _calendars.Find(_night).ShouldBeNull();

        var (stored, _) = await _store.LoadAsync(Ct);
        stored.Select(c => (c.Id, c.Key, c.Version)).ShouldBe([(_office, "night", 2L), (third, "office", 1L)], ignoreOrder: true);
    }

    [Fact]
    public async Task CFG_U_082_A_rolled_back_publish_leaves_nothing()
    {
        await PublishAsync(Entry(_office, EntryOperation.Create, OfficeJson()));
        _changed.Clear();
        var context = Context();
        await using (var transaction = await _connection.BeginTransactionAsync(Ct))
        {
            (await _applier.PrepareApplyAsync([Entry(_office, EntryOperation.Update, OfficeJson("renamed"), 1)], _connection, transaction, context, Ct)).IsSuccess.ShouldBeTrue();
            await _applier.AbortApplyAsync(context, Ct);
            await transaction.RollbackAsync(Ct);
        }

        await _applier.CompleteApplyAsync([], context, Ct);

        _calendars.Get("office").Value.Version.ShouldBe(1);
        _changed.ShouldBeEmpty();
        (await _store.LoadAsync(Ct)).Calendars.Single().Key.ShouldBe("office");
        (await PublishAsync(Entry(_office, EntryOperation.Update, OfficeJson("renamed"), 1))).Single().NewVersion.ShouldBe(2);
    }

    [Fact]
    public async Task CFG_U_082_Entries_that_do_not_fit_the_live_objects_are_refused()
    {
        await PublishAsync(Entry(_office, EntryOperation.Create, OfficeJson()));

        (await RefusedAsync(Entry(_office, EntryOperation.Create, OfficeJson("other")))).ShouldBe(ConfigurationErrors.EntryInvalid);
        (await RefusedAsync(Entry(_night, EntryOperation.Update, OfficeJson("other"), 1))).ShouldBe(SchedulingErrors.CalendarNotFoundCode);
        (await RefusedAsync(Entry(_france, EntryOperation.Delete, null, 1))).ShouldBe(SchedulingErrors.HolidaySetNotFoundCode);
        (await RefusedAsync(Entry(_night, EntryOperation.Create, """{"key":"night"}"""))).ShouldBe(ConfigurationErrors.EntryInvalid);

        // Another node wrote the calendar and this one has not reloaded yet: the row version stops the write.
        await using (var db = _contexts.CreateDbContext())
        {
            await db.Calendars.ExecuteUpdateAsync(c => c.SetProperty(x => x.RowVersion, 7L), Ct);
        }

        await using var transaction = await _connection.BeginTransactionAsync(Ct);
        var conflict = await Should.ThrowAsync<StorageException>(() =>
            _applier.PrepareApplyAsync([Entry(_office, EntryOperation.Update, OfficeJson(), 1)], _connection, transaction, Context(), Ct));
        conflict.Error.Code.Value.ShouldBe("storage.concurrency.conflict");
    }

    [Fact]
    public async Task CFG_U_083_Reload_reads_what_another_node_published()
    {
        await PublishAsync(FranceEntry(), Entry(_office, EntryOperation.Create, OfficeJson(holidays: true)));
        var other = new CalendarService(NullLogger<CalendarService>.Instance);
        var changed = new List<string>();
        other.Changed += (_, e) => changed.Add(e.CalendarKey);
        var uses = new CalendarUses(other, () => [], NullLogger<CalendarUses>.Instance);
        var applier = new SchedulingConfigApplier(other, new SchedulingConfigDocuments(other, uses), _store, uses);
        ConfigObjectRef[] objects = [new(SchedulingDocuments.CalendarType, _office.Value)];

        await applier.ReloadAsync(objects, Ct);
        other.Get("office").Value.HolidaySets.Single().Set.ShouldBe(_france);
        other.FindHolidaySet(_france)!.Version.ShouldBe(1);
        changed.ShouldBe(["office"]);

        await applier.ReloadAsync(objects, Ct);
        changed.ShouldBe(["office"], "an unchanged calendar is not announced again");

        await PublishAsync(Entry(_office, EntryOperation.Delete, null, 1));
        await applier.ReloadAsync(objects, Ct);
        other.Get("office").IsSuccess.ShouldBeFalse();
        changed.ShouldBe(["office", "office"]);
    }

    public void Dispose() => _connection.Dispose();

    private static ConfigApplyContext Context(params DraftEntry[] entries) => new(UserId.New(), ChangeSetId.New(), 1, null) { Entries = entries };

    private static DraftEntry RuleEntry(Guid id, EntryOperation operation, string? calendar = null) =>
        Entry(new ConfigObjectRef(FakeReferences.RuleType, id), operation, calendar is null ? null : $$"""{"calendar":"{{calendar}}"}""", operation == EntryOperation.Create ? null : 1);

    private static DraftEntry[] Own(DraftEntry[] entries) => [.. entries.Where(e => e.Ref.Type != FakeReferences.RuleType)];

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static Calendar Office() => new(_office, "office", LocalizedName.Of("Office"), null,
        new Dictionary<IsoDayOfWeek, IReadOnlyList<TimeRange>>
        {
            [IsoDayOfWeek.Monday] = [new TimeRange(new LocalTime(8, 0), new LocalTime(18, 0)), TimeRange.UntilMidnight(new LocalTime(22, 0))],
        },
        [], [], null, null, 4);

    private static string OfficeJson(string key = "office", bool holidays = false)
    {
        var uses = holidays ? $$"""[{"set":"{{_france.Value}}","mode":"closed"}]""" : "[]";
        return $$"""
            {"key":"{{key}}","name":{"default":"Office"},"weekly":{"monday":[{"start":"08:00","end":"18:00"}],"tuesday":[{"start":"08:00","end":"18:00"}]},"holidaySets":{{uses}}}
            """;
    }

    private static DraftEntry FranceEntry() => Entry(_france, EntryOperation.Create,
        """{"name":{"default":"France"},"country":"FR","days":[{"date":"2020-07-14","name":{"default":"Bastille Day"},"yearly":true}]}""");

    private static DraftEntry Entry(CalendarId id, EntryOperation operation, string? json, long? baseVersion = null) =>
        Entry(new ConfigObjectRef(SchedulingDocuments.CalendarType, id.Value), operation, json, baseVersion);

    private static DraftEntry Entry(HolidaySetId id, EntryOperation operation, string? json, long? baseVersion = null) =>
        Entry(new ConfigObjectRef(SchedulingDocuments.HolidaySetType, id.Value), operation, json, baseVersion);

    private static DraftEntry Entry(ConfigObjectRef reference, EntryOperation operation, string? json, long? baseVersion) =>
        new(Guid.CreateVersion7(), reference, operation, baseVersion, json is null ? null : Json(json), default);

    private async Task<IReadOnlyList<AppliedEntry>> PublishAsync(params DraftEntry[] entries)
    {
        var context = Context(entries);
        IReadOnlyList<AppliedEntry> applied;
        await using (var transaction = await _connection.BeginTransactionAsync(Ct))
        {
            var result = await _applier.PrepareApplyAsync(Own(entries), _connection, transaction, context, Ct);
            result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
            applied = result.Value;
            await transaction.CommitAsync(Ct);
        }

        await _applier.CompleteApplyAsync(applied, context, Ct);
        return applied;
    }

    private async Task<string> RefusedAsync(params DraftEntry[] entries)
    {
        await using var transaction = await _connection.BeginTransactionAsync(Ct);
        var result = await _applier.PrepareApplyAsync(Own(entries), _connection, transaction, Context(entries), Ct);
        result.IsSuccess.ShouldBeFalse();
        return result.Error.Code.Value;
    }

    private sealed class View : Dictionary<ConfigObjectRef, DraftObjectState>, IDraftView
    {
        public IReadOnlyCollection<DraftEntry> Entries { get; init; } = [];

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) =>
            ValueTask.FromResult(TryGetValue(reference, out var state) ? state : new DraftObjectState(DraftObjectSource.Missing, null, null));
    }

    /// <summary>A module whose rules, <c>{ "calendar": key }</c>, use calendars.</summary>
    private sealed class FakeReferences : ICalendarReferenceProvider
    {
        public const string RuleType = "alarms.rule";

        public List<CalendarReference> Live { get; } = [];

        public static CalendarReference Rule(string calendar, Guid id, string name) => new(calendar, RuleType, id, name, "config.alarms.view");

        public ValueTask<IReadOnlyList<CalendarReference>> GetReferencesAsync(CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<CalendarReference>>([.. Live]);

        public IReadOnlyList<CalendarReference> ReferencesIn(DraftEntry entry) =>
            entry.Ref.Type == RuleType && entry.Content is { } content ? [Rule(content.GetProperty("calendar").GetString()!, entry.Ref.Id, "Edited")] : [];
    }

    private sealed class Contexts : IDbContextFactory<SchedulingDbContext>
    {
        private readonly DbContextOptions _options;
        private readonly StorageContextInfo _info;

        public Contexts(SqliteConnection connection, TimeProvider time)
        {
            _options = new DbContextOptionsBuilder().UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options;
            _info = new StorageContextInfo(SchedulingDbContext.ModuleName, StorageNaming.TablePrefixes, time);
            using var db = CreateDbContext();
            db.Database.EnsureCreated();
        }

        public SchedulingDbContext CreateDbContext() => new(_options, _info);
    }
}
