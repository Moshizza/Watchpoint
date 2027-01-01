using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Privacy;
using Watchpoint.History.Internal.Retention;
using Watchpoint.History.Tests.Fakes;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.History.Tests;

/// <summary>The privacy purge and the writers' part in it (spec HIS §12, T5.02).</summary>
[Trait("layer", "U")]
[Trait("spec", "HIS")]
public sealed class HistoryPrivacyTests : IDisposable
{
    private readonly HistoryHarness _h = new(new HistorySettings { PrivacyRestMax = TimeSpan.Zero });
    private readonly FakeVault _vault = new();
    private readonly RecordingAudit _audit = new();
    private readonly HistoryPassLog _passes;
    private readonly PersonalDataLimit _limit = new();
    private readonly PrivacyPurger _purger;
    private readonly ILoggerFactory _loggers;

    public HistoryPrivacyTests()
    {
        _loggers = LoggerFactory.Create(b => b.AddProvider(_h.Logs));
        _passes = new HistoryPassLog(_h.Settings, _h.Time);
        _purger = new PrivacyPurger(
            _h.Store, new PersonalFields(_h.Catalog), new PseudonymKeys(_vault), _h.Settings, _h.Time, _audit, _passes, _loggers.CreateLogger<PrivacyPurger>(), _limit);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakePrivacyStore Store => _h.Store.PrivacyStore;

    /// <summary>The first day that keeps its personal data with the default limit of 90 days.</summary>
    private DateOnly Before => DateOnly.FromDateTime(_h.Time.GetUtcNow().UtcDateTime.AddDays(-90));

    public void Dispose()
    {
        _loggers.Dispose();
        _h.Dispose();
    }

    [Fact]
    public async Task HIS_U_100_Every_node_tells_its_live_state_the_limit_also_while_another_one_purges()
    {
        _limit.Limit.ShouldBeNull();
        Store.Busy = true;

        (await _purger.TickAsync(Ct)).ShouldBeTrue();

        _limit.Limit.ShouldBe(TimeSpan.FromDays(90));
        PersonalData.References.ShouldBe(HistoryPersonReferences.Fields, "the live state clears what the history replaces");
    }

    [Fact]
    public async Task HIS_U_049_Days_past_the_limit_are_purged_and_the_day_of_the_limit_is_kept()
    {
        foreach (var offset in new[] { -3, -1, 0, 1 })
        {
            Store.Days[Before.AddDays(offset)] = (["h-1"], 2);
        }

        (await _purger.TickAsync(Ct)).ShouldBeTrue();

        Store.Purged.ShouldBe([Before.AddDays(-3), Before.AddDays(-1)]);
        Store.Fields.ShouldContain(new HistoryPersonalField("credential.rejected", "name"));
    }

    [Fact]
    public async Task HIS_U_050_Pseudonyms_are_the_same_within_a_month_and_differ_between_months_and_installations()
    {
        var month = new DateOnly(Before.Year, Before.Month, 1).AddMonths(-3);
        Store.Days[month] = (["h-1", "h-2"], 1);
        Store.Days[month.AddDays(5)] = (["h-1"], 1);
        Store.Days[month.AddMonths(1)] = (["h-1"], 1);

        await _purger.TickAsync(Ct);

        var first = Store.Pseudonyms[$"{month:MM-dd}/h-1"];
        first.ShouldMatch("^pseudonym:[0-9a-f]{16}$");
        Store.Pseudonyms[$"{month.AddDays(5):MM-dd}/h-1"].ShouldBe(first);
        Store.Pseudonyms[$"{month:MM-dd}/h-2"].ShouldNotBe(first);
        Store.Pseudonyms[$"{month.AddMonths(1):MM-dd}/h-1"].ShouldNotBe(first);

        var other = await new PseudonymKeys(new FakeVault()).ReplaceAsync(month, ["h-1"], Ct);
        other["h-1"].ShouldNotBe(first);
    }

    [Fact]
    public async Task HIS_U_051_The_key_of_a_month_is_destroyed_once_the_month_is_purged()
    {
        var current = new DateOnly(Before.Year, Before.Month, 1);
        var last = current.AddMonths(-1);
        Store.Days[last] = (["h-1"], 1);
        Store.Days[last.AddDays(3)] = (["h-1"], 1);
        if (Before > current)
        {
            Store.Days[current] = (["h-1"], 1);
        }

        Store.FailsOn = last.AddDays(3);
        (await _purger.TickAsync(Ct)).ShouldBeFalse();
        _vault.Names.ShouldBe([$"history.pseudonyms.{last:yyyy-MM}"]);

        Store.FailsOn = null;
        (await _purger.TickAsync(Ct)).ShouldBeTrue();
        _vault.Names.ShouldBe(Before > current ? [$"history.pseudonyms.{current:yyyy-MM}"] : []);
    }

    [Fact]
    public async Task HIS_U_052_A_failed_pass_keeps_what_it_did_and_goes_on_from_there()
    {
        Store.Days[Before.AddDays(-2)] = (["h-1"], 5);
        Store.Days[Before.AddDays(-1)] = (["h-1"], 7);
        Store.FailsOn = Before.AddDays(-1);

        (await _purger.TickAsync(Ct)).ShouldBeFalse();
        var record = _audit.Records.ShouldHaveSingleItem();
        record.Details!.Value.GetProperty("rows").GetProperty("events").GetInt64().ShouldBe(5);
        _passes.Snapshot().ShouldHaveSingleItem().ConsecutiveFailures.ShouldBe(1);
        _h.Logs.Entries.ShouldAllBe(e => !e.ToString().Contains("secret text", StringComparison.Ordinal));

        Store.FailsOn = null;
        (await _purger.TickAsync(Ct)).ShouldBeTrue();
        Store.Purged.ShouldBe([Before.AddDays(-2), Before.AddDays(-1)]);
        _passes.Snapshot().ShouldHaveSingleItem().ConsecutiveFailures.ShouldBe(0);
    }

    [Fact]
    public async Task HIS_U_053_A_purge_is_audited_with_counts_only_and_not_when_it_changed_nothing()
    {
        Store.Days[Before.AddDays(-1)] = (["h-1"], 7);
        await _purger.TickAsync(Ct);

        var record = _audit.Records.ShouldHaveSingleItem();
        record.Action.Value.ShouldBe("privacy.personalDataPurged");
        var details = record.Details!.Value.GetRawText();
        details.ShouldContain($"\"before\":\"{Before:yyyy-MM-dd}\"");
        details.ShouldContain("\"events\":7");
        details.ShouldNotContain("h-1");
        details.ShouldNotContain("pseudonym");

        Store.Days[Before.AddDays(-1)] = ([], 0);
        await _purger.TickAsync(Ct);
        _audit.Records.Count.ShouldBe(1);
    }

    [Fact]
    public async Task HIS_U_054_The_first_purge_of_old_rows_is_not_late_and_a_purge_that_falls_behind_is()
    {
        List<TimeSpan?> late = [];
        Store.Purging = _ => late.Add(_passes.Snapshot().Single().Late);

        // Rows of before the first purge: due for a year, but there was no purge.
        Store.Days[Before.AddDays(-365)] = ([], 0);
        await _purger.TickAsync(Ct);
        late.ShouldBe([null]);

        // The day before the limit became due when the limit passed its end.
        Store.FirstPurge = _h.Time.GetUtcNow().AddDays(-30);
        Store.Days[Before.AddDays(-4)] = ([], 0);
        await _purger.TickAsync(Ct);
        late[1].ShouldNotBeNull().ShouldBeInRange(TimeSpan.FromDays(3), TimeSpan.FromDays(4));
        var done = _passes.Snapshot().Single();
        done.Late.ShouldBeNull();
        done.Interval.ShouldBe(TimeSpan.FromDays(1));
    }

    [Fact]
    public async Task HIS_U_055_A_dry_run_counts_the_rows_and_changes_nothing()
    {
        Store.Days[Before.AddDays(-1)] = (["h-1"], 7);

        var preview = await _purger.PreviewPurgeAsync(Ct);

        preview.Rows["events"].ShouldBe(7);
        DateOnly.FromDateTime(preview.Before.UtcDateTime).ShouldBe(Before);
        Store.Purged.ShouldBeEmpty();
        _vault.Names.ShouldBeEmpty();
        _audit.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task HIS_U_063_An_object_property_is_stored_without_the_personal_members_its_capability_declares()
    {
        using var json = System.Text.Json.JsonDocument.Parse("""{"result":"granted","name":"Ann Example","holderNote":"x"}""");
        await _h.PropertyWriter().WriteAsync(
            [
                _h.Property(1, "credential.last", WpValue.Object(json.RootElement.Clone())),
                _h.Property(2, "other.last", WpValue.Object(json.RootElement.Clone())),
                _h.Property(3, "unheard.last", WpValue.Object(json.RootElement.Clone())),
            ],
            Ct);

        var rows = _h.Store.PropertyWrites.ShouldHaveSingleItem();
        rows[0].VJson.ShouldNotBeNull().ShouldNotContain("Ann Example");
        rows[0].VJson.ShouldNotBeNull().ShouldContain("granted");
        rows[0].VJson.ShouldNotBeNull().ShouldNotContain("holderNote", customMessage: "a member no schema names");
        rows[1].VJson.ShouldNotBeNull().ShouldContain("Ann Example");
        rows[2].VJson.ShouldNotBeNull().ShouldNotContain("Ann Example", customMessage: "a property no type declares");
    }

    [Fact]
    public void HIS_U_064_An_event_of_an_unknown_device_keeps_no_personal_field_in_clear()
    {
        _h.Enrichment.Devices.Remove(HistoryHarness.Door);
        var body = new EventRecordBody("credential.rejected", new Dictionary<string, WpValue> { ["name"] = WpValue.String("Ann Example"), ["reason"] = WpValue.String("expired") }, Severity.Warning);

        var row = _h.EventMapper().Map(_h.Record(1, RecordKinds.Event, body), LogStream.Log).ShouldNotBeNull();

        row.PayloadJson.ShouldNotContain("Ann Example");
        row.TitleArgsJson.ShouldNotContain("Ann Example");
        row.PersonalJson.ShouldNotBeNull().ShouldContain("Ann Example");
    }

    [Fact]
    public async Task HIS_U_066_An_erase_goes_on_after_a_passing_failure_and_its_key_is_gone_with_it()
    {
        var privacy = new HistoryPrivacy(
            _h.Store, new PersonalFields(_h.Catalog), _purger, new HistorySettings { PrivacyRestMax = TimeSpan.Zero, RetryDelayMin = TimeSpan.Zero }, _h.Time,
            _loggers.CreateLogger<HistoryPrivacy>());
        HistoryPurgeDay[] days = [new("alarm_timeline", new(2026, 3, 1)), new("events", new(2026, 3, 1)), new("events", new(2026, 3, 9)), new("events", new(2026, 4, 1))];
        Store.PersonDays.AddRange(days);
        var failures = 2;
        Store.Erasing = day =>
        {
            if (day == days[2] && failures-- > 0)
            {
                throw new PassingDbException();
            }
        };
        List<(long Rows, int Percent)> progress = [];

        var erased = await privacy.EraseSubjectAsync("h-1", (e, percent) => progress.Add((e.Rows.Values.Sum(), percent)), Ct);

        erased.Days.ShouldBe(4);
        erased.Rows.ShouldBe(new Dictionary<string, long> { ["alarm_timeline"] = 2, ["events"] = 6 }, ignoreOrder: true);
        progress[^1].ShouldBe((8, 100));
        Store.Erased.Select(e => e.Day).ShouldBe(days);

        // One pseudonym for a month, over the tables and the failure; another one for the next month and for the next erase.
        Store.Erased.Take(3).Select(e => e.Pseudonym).Distinct().ShouldHaveSingleItem();
        Store.Erased[3].Pseudonym.ShouldNotBe(Store.Erased[0].Pseudonym);
        Store.PersonDays.Add(days[0]);
        await privacy.EraseSubjectAsync("h-1", (_, _) => { }, Ct);
        Store.Erased[4].Pseudonym.ShouldNotBe(Store.Erased[0].Pseudonym);
        _vault.Names.ShouldBeEmpty();
    }

    [Fact]
    public async Task HIS_U_067_An_erase_that_keeps_failing_ends_and_a_pass_of_the_purge_cleans_its_notes_at_the_end()
    {
        var privacy = new HistoryPrivacy(
            _h.Store, new PersonalFields(_h.Catalog), _purger, new HistorySettings { RetryDelayMin = TimeSpan.Zero }, _h.Time, _loggers.CreateLogger<HistoryPrivacy>());
        Store.PersonDays.Add(new("events", new(2026, 3, 1)));
        var attempts = 0;
        Store.Erasing = _ =>
        {
            attempts++;
            throw new PassingDbException();
        };

        await Should.ThrowAsync<PassingDbException>(() => privacy.EraseSubjectAsync("h-1", (_, _) => { }, Ct));
        attempts.ShouldBe(5);

        (await _purger.TickAsync(Ct)).ShouldBeTrue();
        Store.DroppedForgotten.ShouldBe(1);
    }
}
