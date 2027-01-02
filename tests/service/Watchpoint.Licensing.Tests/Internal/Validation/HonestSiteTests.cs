using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Enforcement;
using Watchpoint.Licensing.Internal.Notices;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Activation;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Xunit;
using static Watchpoint.Licensing.Contracts.LicenceIssueKind;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>A site with a right licence is never restricted by mistake (#1030; spec LIC §7, §9, §10).</summary>
[Trait("layer", "U")]
[Trait("spec", "LIC")]
public sealed class HonestSiteTests
{
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);

    private static readonly string[] _otherTypes = ["registry.location", "alarms.rule", "automations.automation"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(LicensedSite Site, SiteNode Node)> WithQuotasAsync(string quotas)
    {
        var (site, node) = await LicensedSite.CreateAsync();
        site.MoreQuotas = quotas;
        site.Time.Advance(_day);
        await node.RenewAsync();
        return (site, node);
    }

    private static async Task<LicenceStatus> RunAsync(LicensedSite site, SiteNode node, TimeSpan time, TimeSpan step)
    {
        for (var left = time; left > TimeSpan.Zero; left -= step)
        {
            site.Time.Advance(step);
            await node.EvaluateAsync();
        }

        return node.Validator.Cached!;
    }

    private static Task<Watchpoint.Kernel.Results.Result> SignInAsync(SiteNode node, User user, ClientKind kind, AdmissionPhase phase = AdmissionPhase.SignIn) =>
        node.Seats.AdmitAsync(user, new ClientContext(kind, "client-" + Guid.NewGuid()), phase, Ct).AsTask();

    [Fact]
    public async Task LIC_U_254_Seats_above_the_limit_are_shown_and_never_restrict_a_site()
    {
        var (site, node) = await WithQuotasAsync(""", "desktopSeats": 1""");
        using var _ = site;
        foreach (var client in new[] { "one", "two", "three" })
        {
            site.Sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Desktop, client, site.Users.Add().Id));
        }

        var status = await RunAsync(site, node, 120 * _day, 12 * _hour);

        status.State.ShouldBe(LicenceState.Licensed);
        var issue = status.Issues.ShouldHaveSingleItem();
        issue.Kind.ShouldBe(QuotaExceeded);
        issue.GraceUntil.ShouldBeNull();
        issue.Details["quota"].ShouldBe("desktopSeats");
        issue.Details["used"].ShouldBe(3);
        LicenceDue.Of(status, status.EvaluatedAt).ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_255_The_seat_more_of_an_administrator_and_the_break_glass_account_are_no_overuse()
    {
        var (site, node) = await WithQuotasAsync(""", "desktopSeats": 1, "webSeats": 1""");
        using var _ = site;
        foreach (var kind in new[] { ClientKind.Desktop, ClientKind.Web })
        {
            site.Sessions.Active.Add(FakeSessionRegistry.Make(kind, "operator", site.Users.Add().Id));
            site.Sessions.Active.Add(FakeSessionRegistry.Make(kind, "administrator", site.Users.Add(administrator: true).Id));
            site.Sessions.Active.Add(FakeSessionRegistry.Make(kind, "break-glass", site.Users.Add(kind: UserKind.BreakGlass).Id));
        }

        var status = await node.EvaluateAsync();
        status.Issues.ShouldBeEmpty();
        status.Usage.DesktopSeats.ShouldBe(3);

        site.Sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Web, "another", site.Users.Add(administrator: true).Id));
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Details["quota"].ShouldBe("webSeats");
    }

    [Fact]
    public async Task LIC_U_256_A_new_mobile_user_above_the_limit_is_refused_and_a_known_one_is_not()
    {
        var (site, node) = await WithQuotasAsync(""", "mobileUsers": 1""");
        using var _ = site;
        var known = site.Users.Add();
        (await SignInAsync(node, known, ClientKind.Mobile)).IsSuccess.ShouldBeTrue();
        site.Sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Mobile, "phone", known.Id));
        await node.EvaluateAsync();
        site.Sessions.Active.Clear();
        site.Time.Advance(10 * _day);

        var refused = await SignInAsync(node, site.Users.Add(administrator: true), ClientKind.Mobile);

        refused.Error.Code.Value.ShouldBe(LicensingErrors.MobileUsersExhausted);
        refused.Error.Args.ShouldBeEmpty("no numbers and no names");
        (await SignInAsync(node, known, ClientKind.Mobile)).IsSuccess.ShouldBeTrue();
        (await SignInAsync(node, site.Users.Add(), ClientKind.Mobile, AdmissionPhase.Refresh)).IsSuccess.ShouldBeTrue();
        (await SignInAsync(node, site.Users.Add(kind: UserKind.BreakGlass), ClientKind.Mobile)).IsSuccess.ShouldBeTrue();

        // Who can repair it always gets in another way.
        (await SignInAsync(node, site.Users.Add(administrator: true), ClientKind.Desktop)).IsSuccess.ShouldBeTrue();
        (await SignInAsync(node, site.Users.Add(administrator: true), ClientKind.Web)).IsSuccess.ShouldBeTrue();

        // Thirty days after the known one was seen last, there is room again.
        site.Time.Advance(21 * _day);
        (await SignInAsync(node, site.Users.Add(), ClientKind.Mobile)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_U_257_A_mobile_user_who_is_switched_off_or_deleted_frees_the_place_at_once()
    {
        var (site, node) = await WithQuotasAsync(""", "mobileUsers": 2""");
        using var _ = site;
        var (off, deleted) = (site.Users.Add(), site.Users.Add());
        foreach (var user in new[] { off, deleted })
        {
            site.Sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Mobile, user.Id.ToString(), user.Id));
        }

        await node.EvaluateAsync();
        site.Sessions.Active.Clear();
        (await SignInAsync(node, site.Users.Add(), ClientKind.Mobile)).IsSuccess.ShouldBeFalse();

        site.Users.Users[off.Id] = off with { Enabled = false };
        (await SignInAsync(node, site.Users.Add(), ClientKind.Mobile)).IsSuccess.ShouldBeTrue();
        site.Users.Users.Remove(deleted.Id);
        (await node.EvaluateAsync()).Usage.MobileUsers.ShouldBe(0);
    }

    [Fact]
    public async Task LIC_U_258_Mobile_users_above_the_limit_stay_signed_in_and_never_restrict_a_site()
    {
        var (site, node) = await WithQuotasAsync(""", "mobileUsers": 0""");
        using var _ = site;
        site.Sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Mobile, "phone", site.Users.Add().Id));

        var status = await RunAsync(site, node, 100 * _day, 12 * _hour);

        status.State.ShouldBe(LicenceState.Licensed);
        status.Issues.ShouldHaveSingleItem().Kind.ShouldBe(QuotaExceeded);
        site.Sessions.Active.Clear();
        (await RunAsync(site, node, 31 * _day, 12 * _hour)).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_259_A_mobile_user_seen_while_the_clock_was_ahead_counts_no_longer_than_any_other()
    {
        var (site, node) = await WithQuotasAsync(""", "mobileUsers": 1""");
        using var _ = site;
        site.Mobile.LastSeen[site.Users.Add().Id.Value] = site.Time.GetUtcNow() + (400 * _day);
        (await node.EvaluateAsync()).Usage.MobileUsers.ShouldBe(1);

        (await RunAsync(site, node, 31 * _day, 12 * _hour)).Usage.MobileUsers.ShouldBe(0);
    }

    [Fact]
    public async Task LIC_U_260_When_the_mobile_users_cannot_be_counted_the_sign_in_is_allowed()
    {
        var (site, node) = await WithQuotasAsync(""", "mobileUsers": 0""");
        using var _ = site;
        (await SignInAsync(node, site.Users.Add(), ClientKind.Mobile)).IsSuccess.ShouldBeFalse();
        var seats = new SeatGuard(node.Guard, () => site.Sessions, () => throw new InvalidOperationException("The database is away."));

        (await seats.AdmitAsync(site.Users.Add(), new ClientContext(ClientKind.Mobile, "phone"), AdmissionPhase.SignIn, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_U_261_Use_above_a_limit_that_is_only_shown_refuses_no_change_of_the_configuration()
    {
        var (site, node) = await WithQuotasAsync(""", "mobileUsers": 0, "desktopSeats": 1""");
        using var _ = site;
        site.Sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Mobile, "phone", site.Users.Add().Id));
        site.Sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Desktop, "one", site.Users.Add().Id));
        site.Sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Desktop, "two", site.Users.Add().Id));
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Kind.ShouldBe(QuotaExceeded);
        using var content = JsonDocument.Parse("""{"name":"a"}""");
        DraftEntry[] draft = [.. _otherTypes.Select(type =>
            new DraftEntry(Guid.CreateVersion7(), new ConfigObjectRef(type, Guid.CreateVersion7()), EntryOperation.Create, null, content.RootElement.Clone(), site.Time.GetUtcNow()))];

        (await new PublishGuard(node.Guard, node.Usage, site.Classes, () => null).ProjectAsync(draft, new Nothing(), Ct)).ShouldBeEmpty();

        node.Guard.Closed.ShouldBeFalse();
        new LicenceGate(node.Validator, node.Clock).ReportSchedulesPaused.ShouldBeFalse();
        new HistoryWindowGuard(node.Guard, node.Clock).OldestShown.ShouldBeNull();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(40)]
    public async Task LIC_U_262_A_finding_about_seats_of_an_older_version_ends_with_the_update(int days)
    {
        var (site, node) = await WithQuotasAsync(""", "desktopSeats": 1""");
        using var _ = site;
        await node.Records.UpdateAsync(r => OldVersionFinds(r, "node-old", r.Time - (days * _day)), Ct);
        (await node.Records.CheckAsync(Ct)).Findings.ShouldHaveSingleItem().Kind.ShouldBe(nameof(TemporaryOveruse));

        var status = await node.EvaluateAsync();

        status.State.ShouldBe(LicenceState.Licensed);
        status.Issues.ShouldBeEmpty();

        // An overuse of devices that begins now has its whole time, not what was left of the other.
        await site.UseAsync(LicensedSite.Units + 1);
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().GraceUntil!.Value.ShouldBe(status.EvaluatedAt + (30 * _day), _hour);
    }

    [Fact]
    public async Task LIC_U_263_Nodes_of_two_versions_that_open_and_close_a_finding_in_turn_tell_nobody_each_time()
    {
        var (site, node) = await WithQuotasAsync(""", "desktopSeats": 1""");
        using var _ = site;
        var (told, here) = (new HashSet<Guid>(), new HashSet<Guid>());
        for (var round = 0; round < 6 * 24 * 3; round++)
        {
            site.Time.Advance(TimeSpan.FromMinutes(10));
            var record = await node.Records.UpdateAsync(r => OldVersionFinds(r, "node-old", r.Time), Ct);
            var found = record.Findings.ShouldHaveSingleItem();
            told.UnionWith(LicenceDue.Of(new LicenceStatus(LicenceState.Grace, [new LicenceIssue(TemporaryOveruse, found.Since, found.GraceUntil, new Dictionary<string, object?>())], null,
                Usage.Empty(record.Time), record.Time), record.Time).Select(n => n.Id));
            var status = await node.EvaluateAsync();
            status.State.ShouldBe(LicenceState.Licensed);
            here.UnionWith(LicenceDue.Of(status, status.EvaluatedAt).Select(n => n.Id));
        }

        told.Count.ShouldBe(1, "the node of the older version tells it once, as it did alone");
        here.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Tampered, 0)]
    [InlineData(Tampered, 3)]
    [InlineData(Tampered, 48)]
    [InlineData(Tampered, -3)]
    [InlineData(Tampered, -480)]
    [InlineData(RecordsLost, 3)]
    [InlineData(RecordsLost, 48)]
    [InlineData(RecordsLost, -3)]
    [InlineData(RecordsLost, -480)]
    public async Task LIC_U_264_A_new_licence_ends_what_only_a_licence_ends_whatever_the_clock_of_the_server_says(LicenceIssueKind kind, int ahead)
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        node.Clock.Ahead = ahead * _hour;
        await RunAsync(site, node, 30 * _hour, _hour);
        await Reason.Of(kind).BeginAsync(node);
        (await node.EvaluateAsync()).Issues.ShouldContain(i => i.Kind == kind);
        site.Time.Advance(2 * _hour);

        await node.RenewAsync();

        (await node.EvaluateAsync()).Issues.ShouldNotContain(i => i.Kind == kind);
        (await RunAsync(site, node, 20 * _day, 12 * _hour)).State.ShouldBe(LicenceState.Licensed);
    }

    [Fact]
    public async Task LIC_U_265_A_clock_that_was_ahead_and_is_now_a_little_behind_starts_the_time_again_with_a_new_licence()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TermExpired));
        using var _ = site;
        await node.WrongClockAsync(400 * _day);
        (await node.EvaluateAsync()).Issues.ShouldContain(i => i.Kind == TermExpired);
        node.Clock.Ahead = -3 * _hour;

        await node.RenewAsync();

        var status = await node.EvaluateAsync();
        status.State.ShouldBe(LicenceState.Licensed);
        status.EvaluatedAt.ShouldBe(site.Time.GetUtcNow(), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task LIC_U_266_A_clock_more_than_a_day_behind_does_not_start_the_time_again()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        await node.WrongClockAsync(400 * _day);
        await node.EvaluateAsync();
        node.Clock.Ahead = -2 * _day;

        await node.RenewAsync();

        (await node.EvaluateAsync()).EvaluatedAt.ShouldBeGreaterThan(site.Time.GetUtcNow() + (390 * _day));
    }

    [Theory]
    [InlineData(-400)]
    [InlineData(-20)]
    [InlineData(35)]
    public async Task LIC_U_267_A_clock_that_is_put_right_leaves_a_trial_its_thirty_days_of_use(int ahead)
    {
        using var site = new ImportHarness(trial: true);

        // Far behind at the installation and right an hour later; or right, ahead for more than a day, and right again.
        site.Clock.Ahead = ahead < 0 ? ahead * _day : TimeSpan.Zero;
        await site.Validator.ValidateAsync(Ct);
        await PassAsync(site, _hour);
        site.Clock.Ahead = ahead < 0 ? TimeSpan.Zero : ahead * _day;
        var used = _hour;
        for (; used < (29 * _day) + (12 * _hour); used += 6 * _hour)
        {
            await PassAsync(site, 6 * _hour);
            site.Clock.Ahead = used > 2 * _day ? TimeSpan.Zero : site.Clock.Ahead;
            site.Validator.Cached!.State.ShouldBe(LicenceState.Trial);
        }

        var end = site.Validator.Cached!.Licence!.ValidUntil!.Value;
        (end - site.Validator.Cached.EvaluatedAt).ShouldBe((30 * _day) - used, TimeSpan.FromHours(2));
        await PassAsync(site, _day);
        site.Validator.Cached.State.ShouldBe(LicenceState.Unlicensed);
    }

    [Fact]
    public async Task LIC_U_290_What_was_published_with_an_option_goes_on_after_the_trial_also_after_a_restart()
    {
        using var first = new ImportHarness(trial: true);
        await first.Validator.ValidateAsync(Ct);
        using (var gate = new LicenceGate(first.Validator, first.Clock))
        {
            (gate.IsAllowed("opt.scripting"), gate.MayGoOn("opt.scripting")).ShouldBe((true, true));
            for (var day = 0; day < 31; day++)
            {
                await PassAsync(first, _day);
            }

            (gate.Status.State, gate.IsAllowed("opt.scripting"), gate.MayGoOn("opt.scripting")).ShouldBe((LicenceState.Unlicensed, false, true));
        }

        using var again = new ImportHarness(first, trial: true);
        using var after = new LicenceGate(again.Validator, again.Clock);
        after.MayGoOn("opt.scripting").ShouldBeTrue("also before the first evaluation");
        await again.Validator.ValidateAsync(Ct);
        (after.Status.State, after.IsAllowed("opt.scripting"), after.MayGoOn("opt.scripting")).ShouldBe((LicenceState.Unlicensed, false, true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LIC_U_272_A_trial_that_has_ended_does_not_begin_again_when_its_end_moves(bool off)
    {
        using var first = new ImportHarness(trial: true);
        var (site, started) = (first, new List<ImportHarness>());
        await site.Validator.ValidateAsync(Ct);
        for (var day = 0; day < 29; day++)
        {
            await PassAsync(site, _day / 2);
            await PassAsync(site, _day / 2);
        }

        // Ten days without running, over the old end: the day that was left is still there, and no more.
        await JumpAsync(10 * _day);
        site.Validator.Cached!.State.ShouldBe(LicenceState.Trial);
        await PassAsync(site, _day / 2);
        site.Validator.Cached!.State.ShouldBe(LicenceState.Trial);
        await PassAsync(site, _day);
        site.Validator.Cached!.State.ShouldBe(LicenceState.Unlicensed);

        foreach (var days in new[] { 10, 400 })
        {
            await JumpAsync(days * _day);
            site.Validator.Cached!.State.ShouldBe(LicenceState.Unlicensed);
        }

        started.ForEach(s => s.Dispose());

        async Task JumpAsync(TimeSpan time)
        {
            if (off)
            {
                site.Time.Advance(time);
                site = new ImportHarness(first, trial: true);
                started.Add(site);
            }
            else
            {
                site.Clock.Ahead += time;
            }

            await PassAsync(site, _hour);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LIC_U_268_One_copy_of_the_record_that_does_not_verify_is_made_good_and_is_no_finding(bool row)
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TemporaryOveruse));
        using var _ = site;
        await site.UseAsync(LicensedSite.Units + 1);
        var before = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem();
        await DamageAsync(site, node, row, !row);
        node.Restart();
        site.Time.Advance(_hour);

        var status = await node.EvaluateAsync();

        status.Issues.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => i.Kind.ShouldBe(TemporaryOveruse), i => i.Since.ShouldBe(before.Since));
        await RunAsync(site, node, _day, _hour);
        var entry = node.Audit.Records.ShouldHaveSingleItem();
        entry.Action.Value.ShouldBe("licence.recordRepaired");
        entry.Details!.Value.GetProperty("copy").GetString().ShouldBe(row ? "site" : "node");
        var record = await OldVersion.ReadAsync(site.Database);
        record.Licences.Count.ShouldBe(1);
        record.Time.ShouldBe(site.Time.GetUtcNow(), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task LIC_U_269_Without_any_copy_that_verifies_a_changed_one_is_a_finding()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        await DamageAsync(site, node, row: true, file: true);
        node.Store.Values.TryRemove(RecordKeys.LocalRecord, out var _);
        node.Restart();

        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Kind.ShouldBe(Tampered);
    }

    [Fact]
    public async Task LIC_U_270_An_import_of_a_known_licence_that_was_interrupted_is_completed_by_the_next_evaluation()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        var first = site.Licence;
        site.Time.Advance(_day);
        var other = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(licenceId: "LIC-OTHER", quotasJson: """{"deviceUnits":20}""",
            issuedAt: site.Time.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        (await node.ImportAsync(other)).IsSuccess.ShouldBeTrue();
        site.Time.Advance(_day);
        node.StopNextImport();
        await Should.ThrowAsync<InvalidOperationException>(() => node.ImportAsync(first));
        node.Restart();

        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        node.Guard.DeviceUnitLimit.ShouldBe(LicensedSite.Units);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LIC_U_271_A_database_of_an_earlier_day_is_no_interrupted_import(bool clockWasAhead)
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        if (clockWasAhead)
        {
            // The id of a row holds the time of the system clock: this one looks younger than every later one.
            await using var db = site.Database.CreateDbContext();
            var row = await db.Licences.SingleAsync(Ct);
            await db.Licences.ExecuteDeleteAsync(Ct);
            row.Id = Guid.CreateVersion7(DateTimeOffset.UtcNow.AddYears(1));
            db.Licences.Add(row);
            await db.SaveChangesAsync(Ct);
            await node.EvaluateAsync();
        }

        site.Time.Advance(_day);
        (await node.ImportAsync(LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(licenceId: "LIC-OTHER", quotasJson: """{"deviceUnits":20}""",
            issuedAt: site.Time.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture))))).IsSuccess.ShouldBeTrue();

        await site.LoseLicencesAsync(kept: 1);

        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Kind.ShouldBe(LicenceOutdated);
    }

    private static async Task PassAsync(ImportHarness site, TimeSpan time)
    {
        site.Time.Advance(time);
        await site.Validator.ValidateAsync(Ct);
    }

    // What a node of the version before does with more desktop seats than the licence has: it opens the finding, or goes on with the one it knows, and keeps no quota.
    private static SiteRecord OldVersionFinds(SiteRecord record, string node, DateTimeOffset since)
    {
        var issue = new LicenceIssue(TemporaryOveruse, since, since + (30 * _day), new Dictionary<string, object?> { ["quota"] = "desktopSeats" });
        var known = record with { Past = [.. record.Past.Select(p => p with { Finding = p.Finding with { Quota = "desktopSeats" } })] };
        var found = Findings.Reconcile(known, node, [issue]);
        return found with
        {
            Findings = [.. found.Findings.Select(f => f with { Quota = null })],
            Past = [.. found.Past.Select(p => p with { Finding = p.Finding with { Quota = null } })],
        };
    }

    // A bit changes on the disk: the text can still be read, and its signature no longer fits.
    private static async Task DamageAsync(LicensedSite site, SiteNode node, bool row, bool file)
    {
        static string Changed(string text) => text.Replace("licences", "licencds", StringComparison.Ordinal);
        if (row)
        {
            await using var db = site.Database.CreateDbContext();
            var stored = await db.Records.AsTracking().SingleAsync(Ct);
            stored.Document = Changed(stored.Document);
            await db.SaveChangesAsync(Ct);
        }

        if (file)
        {
            await File.WriteAllTextAsync(node.RecordFile, Changed(await File.ReadAllTextAsync(node.RecordFile, Ct)), Ct);
        }
    }

    private sealed class Nothing : IDraftView
    {
        public ValueTask<ConfigDocument?> GetLiveAsync(ConfigObjectRef reference, CancellationToken ct) => ValueTask.FromResult<ConfigDocument?>(null);

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
    }
}
