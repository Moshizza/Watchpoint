using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Notices;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Activation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Notices;

/// <summary>The notifications as the warnings see them: who can be reached, and what was handed over.</summary>
internal sealed class FakeWarningPort : ILicenceWarningPort
{
    public List<WarnedPerson> People { get; } = [];

    public List<WarningChannel> Channels { get; } = [new(WarningChannelKind.Email, "email"), new(WarningChannelKind.Sms, "sms")];

    public List<LicenceWarning> Sent { get; } = [];

    /// <summary>Gets what became of requests, those of the notices included.</summary>
    public List<WarningOutcome> Outcomes { get; } = [];

    public Exception? Failure { get; set; }

    public WarningRecipient Person(string name, WarningAddress email = WarningAddress.Usable, WarningAddress sms = WarningAddress.Missing, string? problem = null,
        WarningRecipientKind kind = WarningRecipientKind.Contact)
    {
        var recipient = new WarningRecipient(kind, Guid.CreateVersion7());
        People.Add(new WarnedPerson(recipient, name, problem, email, sms));
        return recipient;
    }

    public Task<IReadOnlyList<WarnedPerson>> PeopleAsync(IReadOnlyList<WarningRecipient> recipients, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WarnedPerson>>([.. People.Where(p => recipients.Contains(p.Recipient))]);

    public Task<IReadOnlyList<string>> NamesAsync(IReadOnlyList<WarningRecipient> recipients, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([.. recipients.Select(r => People.Find(p => p.Recipient == r)?.Name ?? string.Empty)]);

    public Task<IReadOnlyList<WarningChannel>> ChannelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WarningChannel>>([.. Channels]);

    public Task SendAsync(LicenceWarning warning, CancellationToken ct)
    {
        if (Failure is { } failure)
        {
            return Task.FromException(failure);
        }

        // As the notifications: a known id is not sent again.
        if (Sent.TrueForAll(s => s.Id != warning.Id))
        {
            Sent.Add(warning);
            Outcomes.Add(new WarningOutcome(warning.Id, warning.To?.Id, warning.Channel, warning.Webhook, WarningStatus.Sent, DateTimeOffset.UnixEpoch, null, null));
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WarningOutcome>> OutcomesAsync(IReadOnlyCollection<Guid> requests, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WarningOutcome>>([.. Outcomes.Where(o => requests.Contains(o.Request))]);
}

[Trait("layer", "U")]
[Trait("spec", "LIC")]
public sealed class LicenceWarningsTests : IDisposable
{
    private static readonly LicenceWarningSettings _default = LicenceWarningSettings.Default;

    private readonly FakeTimeProvider _time = TestTime.CreateProvider();
    private readonly TestLicensingDbContextFactory _database;
    private readonly RecordingAudit _audit = new();
    private readonly FakeWarningPort _port = new();
    private readonly Gate _gate;
    private readonly WarningSettingsStore _store;
    private readonly DateTimeOffset _start;

    public LicenceWarningsTests()
    {
        _database = new TestLicensingDbContextFactory(_time);
        _start = _time.GetUtcNow();
        _gate = new Gate(Term(40));
        _store = new WarningSettingsStore(_database, _audit, _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _database.Dispose();

    private LicenceWarnings Node() => new(_database, _store, _gate, _audit, _time, NullLogger<LicenceWarnings>.Instance, _port);

    private LicenceStatus Status(LicenceState state, LicenceModelKind model = LicenceModelKind.Subscription, DateTimeOffset? until = null, params LicenceIssue[] issues) =>
        new(state, issues, new LicenceSummary("L-1", 1, "standard", model, until, []), new Usage(0, 0, 0, 0, 1, 0, new HashSet<string>(), _start), _start);

    private LicenceStatus Term(double days, LicenceModelKind model = LicenceModelKind.Subscription) => Status(LicenceState.Licensed, model, _start.AddDays(days));

    private LicenceIssue Issue(LicenceIssueKind kind, double since, double grace) => new(kind, _start.AddDays(since), _start.AddDays(grace), new Dictionary<string, object?>());

    private async Task SaveAsync(LicenceWarningSettings settings) =>
        (await _store.SaveAsync(settings, null, UserId.New(), Ct)).IsSuccess.ShouldBeTrue();

    // The days on which a step is due that was not due the hour before.
    private string Days(Func<DateTimeOffset, LicenceStatus> status, LicenceWarningSettings settings, int days)
    {
        var seen = new HashSet<string>();
        return string.Join(' ', from hour in Enumerable.Range(0, (days * 24) + 1)
                                let at = _start.AddHours(hour)
                                from due in WarningDue.Of(status(at), at, settings)
                                where seen.Add(due.Cause + due.Step)
                                select $"{due.Kind}:{(hour / 24d).ToString(CultureInfo.InvariantCulture)}");
    }

    private async Task<List<string>> SentAfterAsync(TimeSpan time, LicenceWarnings node)
    {
        var before = _port.Sent.Count;
        _time.Advance(time);
        await node.RunOnceAsync(Ct);
        return [.. _port.Sent.Skip(before).Select(s => $"{_port.People.Single(p => p.Recipient == s.To).Name} {s.Channel} {s.Kind}")];
    }

    [Fact]
    public void LIC_U_243_The_end_of_a_term_is_told_on_the_days_the_site_chose()
    {
        Days(_ => Term(40), _default, 41).ShouldBe("Ending:10 Ending:26 Ending:33 Ending:39");
        Days(_ => Term(40), _default with { DaysBefore = [3, 20] }, 41).ShouldBe("Ending:20 Ending:37");
        Days(_ => Term(40, LicenceModelKind.Trial), _default, 41).ShouldBe("TrialEnding:26 TrialEnding:33 TrialEnding:39", "a trial begins thirty days before its end");
        Days(_ => Term(40), _default with { Tell = _default.Tell with { Term = false } }, 41).ShouldBeEmpty();
        Days(_ => Status(LicenceState.Unknown, until: _start.AddDays(3)), _default, 1).ShouldBeEmpty();

        // After days without the service: the present step, not those that were missed.
        WarningDue.Of(Term(5), _start, _default).ShouldHaveSingleItem().Step.ShouldBe("7");
    }

    [Fact]
    public void LIC_U_244_A_grace_period_is_told_every_day_or_at_its_start_and_its_end_and_the_restriction_once()
    {
        LicenceStatus At(DateTimeOffset at, LicenceIssueKind kind) => Status(at < _start.AddDays(5) ? LicenceState.Grace : LicenceState.Restricted, issues: Issue(kind, 0, 5));
        LicenceStatus Hardware(DateTimeOffset at) => At(at, LicenceIssueKind.FootprintMismatch);
        LicenceStatus CheckIn(DateTimeOffset at) => At(at, LicenceIssueKind.OnlineValidationOverdue);
        const string Daily = "Grace:0 Grace:1 Grace:2 Grace:3 Grace:4 Restricted:5";

        Days(Hardware, _default, 9).ShouldBe(Daily);
        Days(Hardware, _default with { DailyInGrace = false }, 9).ShouldBe("Grace:0 Grace:4 Restricted:5");
        Days(Hardware, _default with { Tell = _default.Tell with { Grace = false } }, 9).ShouldBe("Restricted:5");
        Days(Hardware, _default with { Tell = _default.Tell with { Restriction = false, CheckIn = false } }, 9).ShouldBe("Grace:0 Grace:1 Grace:2 Grace:3 Grace:4");
        Days(CheckIn, _default with { Tell = _default.Tell with { Grace = false } }, 9).ShouldBe(Daily);
        Days(CheckIn, _default with { Tell = _default.Tell with { CheckIn = false } }, 9).ShouldBe("Restricted:5");
        Days(_ => Status(LicenceState.Licensed, LicenceModelKind.Perpetual, issues: Issue(LicenceIssueKind.LicenceCopied, 0, 5)), _default, 3).ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_245_Each_step_is_told_once_to_each_person_by_all_nodes_and_after_a_restart()
    {
        var office = _port.Person("Office", sms: WarningAddress.Usable);
        await SaveAsync(_default with { Recipients = [office], Sms = true });
        var (one, two) = (Node(), Node());

        (await SentAfterAsync(TimeSpan.FromDays(9), one)).ShouldBeEmpty();
        (await SentAfterAsync(TimeSpan.FromDays(1), one)).ShouldBe(["Office Email Ending", "Office Sms Ending"]);
        (await SentAfterAsync(TimeSpan.Zero, two)).ShouldBeEmpty();
        (await SentAfterAsync(TimeSpan.FromDays(3), Node())).ShouldBeEmpty("the step is the same");
        _port.Sent[0].ShouldSatisfyAllConditions(s => s.LicenceId.ShouldBe("L-1"), s => s.Until.ShouldBe(_start.AddDays(40)), s => s.Problem.ShouldBeNull());

        // Other days do not repeat what was told since; somebody who is added gets the present step.
        var keeper = _port.Person("Keeper");
        await SaveAsync(_default with { Recipients = [office, keeper], Sms = true, DaysBefore = [40, 7] });
        (await SentAfterAsync(TimeSpan.Zero, two)).ShouldBe(["Keeper Email Ending"]);

        // Off for weeks: the last week is told, not the steps that were missed. A licence with another end begins anew.
        (await SentAfterAsync(TimeSpan.FromDays(25), one)).ShouldBe(["Office Email Ending", "Office Sms Ending", "Keeper Email Ending"]);
        _gate.Status = Term(38 + 20);
        (await SentAfterAsync(TimeSpan.Zero, two)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task LIC_U_246_While_nobody_can_be_reached_nothing_is_noted_and_it_goes_out_later()
    {
        _gate.Status = Term(5);
        var office = _port.Person("Office");
        var chief = _port.Person("Chief", WarningAddress.NotVerified, kind: WarningRecipientKind.User);
        _port.Channels.Clear();
        await SaveAsync(_default with { Recipients = [office, chief], Sms = true, Webhooks = ["erp"] });
        var node = Node();

        (await SentAfterAsync(TimeSpan.Zero, node)).ShouldBeEmpty();
        (await node.ViewAsync(Ct)).Views.ShouldAllBe(v => v.Target.Problem == "noChannel");

        // A quota that never lets one through: it is not handed over, so that it does not wait for nothing.
        _port.Channels.AddRange([new WarningChannel(WarningChannelKind.Email, "email", Room: false), new WarningChannel(WarningChannelKind.Webhook, "erp", Room: false)]);
        (await SentAfterAsync(TimeSpan.FromMinutes(1), node)).ShouldBeEmpty();
        (await node.ViewAsync(Ct)).Views.Select(v => v.Target.Problem).ShouldBe(["noRoom", "noChannel", "noRoom", "noChannel", "noRoom"]);
        _port.Channels.Clear();

        _port.Channels.Add(new WarningChannel(WarningChannelKind.Email, "email"));
        _port.Failure = new InvalidOperationException("no database");
        (await SentAfterAsync(TimeSpan.FromMinutes(1), node)).ShouldBeEmpty();
        _port.Failure = null;
        (await SentAfterAsync(TimeSpan.FromMinutes(1), node)).ShouldBe(["Office Email Ending"]);
        (await node.ViewAsync(Ct)).Views.Select(v => (v.Target.Channel, v.Target.Problem)).ShouldBe(
            [(WarningChannelKind.Email, null), (WarningChannelKind.Sms, "noChannel"), (WarningChannelKind.Email, "notVerified"), (WarningChannelKind.Sms, "noChannel"), (WarningChannelKind.Webhook, "noChannel")]);

        _port.Channels.Add(new WarningChannel(WarningChannelKind.Webhook, "erp"));
        await node.RunOnceAsync(Ct);
        _port.Sent[^1].ShouldSatisfyAllConditions(s => s.Webhook.ShouldBe("erp"), s => s.To.ShouldBeNull());
    }

    [Fact]
    public async Task LIC_U_247_Who_has_the_notice_of_a_step_is_not_warned_of_it_over_the_same_channel()
    {
        _gate.Status = Term(5);
        var admin = _port.Person("Admin", sms: WarningAddress.Usable, kind: WarningRecipientKind.User);
        await SaveAsync(_default with { Recipients = [admin], Sms = true });
        var notice = LicenceDue.Of(_gate.Status, _start).Single().Id;
        _port.Outcomes.Add(new WarningOutcome(notice, admin.Id, WarningChannelKind.Email, null, WarningStatus.Waiting, _start, null, "timeout"));

        var node = Node();
        (await SentAfterAsync(TimeSpan.Zero, node)).ShouldBe(["Admin Sms Ending"]);

        // The page shows what became of the notice.
        (await node.ViewAsync(Ct)).Views.Select(v => v.Warning?.Error).ShouldBe(["timeout", null]);
    }

    [Fact]
    public async Task LIC_U_248_A_warning_is_no_longer_due_when_the_licence_is_renewed()
    {
        _gate.Status = Term(5);
        await SaveAsync(_default with { Recipients = [_port.Person("Office")] });
        var node = Node();
        await node.RunOnceAsync(Ct);
        await node.TestAsync(UserId.New(), Ct);
        var (warning, test) = (_port.Sent[0].Id, _port.Sent[1].Id);

        (await node.IsStillDueAsync(warning, Ct)).ShouldBeTrue();
        _gate.Status = Status(LicenceState.Unknown);
        (await node.IsStillDueAsync(warning, Ct)).ShouldBeTrue("nothing is known");
        _gate.Status = Term(365);
        (await node.IsStillDueAsync(warning, Ct)).ShouldBeFalse();
        (await node.IsStillDueAsync(test, Ct)).ShouldBeTrue();
        (await node.IsStillDueAsync(Guid.NewGuid(), Ct)).ShouldBeTrue("another message");

        // What is wrong with one node, another node does not see: it does not drop the warning.
        foreach (var (kind, stays) in new[] { (LicenceIssueKind.FootprintMismatch, true), (LicenceIssueKind.Tampered, false) })
        {
            _gate.Status = Status(LicenceState.Grace, issues: Issue(kind, 0, 5));
            await node.RunOnceAsync(Ct);
            _gate.Status = Term(365);
            (await node.IsStillDueAsync(_port.Sent[^1].Id, Ct)).ShouldBe(stays, kind.ToString());

            // Something else is wrong now: that does not keep the old warning.
            _gate.Status = Status(LicenceState.Grace, issues: Issue(LicenceIssueKind.OnlineValidationOverdue, 0, 5));
            (await node.IsStillDueAsync(_port.Sent[^1].Id, Ct)).ShouldBe(stays, kind.ToString());
        }
    }

    [Fact]
    public async Task LIC_U_253_The_days_come_from_the_time_of_the_licence()
    {
        _gate.Status = Term(40);
        await SaveAsync(_default with { Recipients = [_port.Person("Office")] });
        using var records = new LicenceRecords(_database, new LicensingOptions(), null!, null!, _time, NullLogger<LicenceRecords>.Instance);
        records.Clock.Start(null, null);
        var node = new LicenceWarnings(_database, _store, _gate, _audit, _time, NullLogger<LicenceWarnings>.Instance, _port, records);
        await node.RunOnceAsync(Ct);
        _port.Sent.ShouldBeEmpty();

        // Thirty-five days have passed, as another node proves; the clock of this one stands still.
        records.Clock.Learn(_start.AddDays(35));
        await node.RunOnceAsync(Ct);
        _port.Sent.ShouldHaveSingleItem().Kind.ShouldBe(LicenceNoticeKind.Ending);
        (await node.IsStillDueAsync(_port.Sent[0].Id, Ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_U_249_A_test_goes_the_way_of_a_warning_once_a_minute_and_shows_who_was_not_reached()
    {
        var (office, chief) = (_port.Person("Office"), _port.Person("Chief", WarningAddress.Missing));
        await SaveAsync(_default with { Recipients = [office, chief] });
        var node = Node();

        (await node.TestAsync(UserId.New(), Ct)).IsSuccess.ShouldBeTrue();
        _port.Sent.ShouldHaveSingleItem().ShouldSatisfyAllConditions(s => s.To.ShouldBe(office), s => s.Kind.ShouldBeNull(), s => s.LicenceId.ShouldBeNull());
        (await Node().TestAsync(UserId.New(), Ct)).Error.Code.Value.ShouldBe(LicensingErrors.WarningsTestTooSoon);
        var views = (await node.ViewAsync(Ct)).Views;
        views.Select(v => (v.Target.Problem, v.Test?.Status, v.Warning)).ShouldBe([(null, WarningStatus.Sent, null), ("noAddress", null, null)]);

        _time.Advance(TimeSpan.FromMinutes(1));
        (await node.TestAsync(UserId.New(), Ct)).IsSuccess.ShouldBeTrue();
        _port.Sent.Count.ShouldBe(2);
        _audit.Records.Count(r => r.Action.Value == "licence.warningsTested").ShouldBe(2);

        // A test is no warning: the step that comes is told.
        (await SentAfterAsync(TimeSpan.FromDays(10), node)).ShouldBe(["Office Email Ending"]);

        // What is long ago is forgotten.
        await node.ForgetAsync(Ct);
        (await node.ViewAsync(Ct)).Views[0].Test.ShouldNotBeNull();
        _time.Advance(LicenceWarnings.Kept + TimeSpan.FromDays(1));
        await node.ForgetAsync(Ct);
        (await node.ViewAsync(Ct)).Views[0].Test.ShouldBeNull();
    }

    [Fact]
    public async Task LIC_U_250_The_settings_are_checked_and_every_change_is_audited_without_names()
    {
        _port.Person("Office");
        var good = _default with { Recipients = [_port.People[0].Recipient, _port.People[0].Recipient], DaysBefore = [1, 20, 1] };
        var saved = (await _store.SaveAsync(good, 0, UserId.New(), Ct)).Value;
        saved.Version.ShouldBe(1);
        saved.Settings.DaysBefore.ShouldBe([20, 1]);
        saved.Settings.Recipients.ShouldHaveSingleItem();
        (await _store.GetAsync(Ct)).Settings.DaysBefore.ShouldBe([20, 1]);
        (await _store.SaveAsync(good, 0, UserId.New(), Ct)).Error.Code.Value.ShouldBe("common.version.conflict");

        LicenceWarningSettings[] wrong =
        [
            good with { DaysBefore = [] }, good with { DaysBefore = [0] }, good with { DaysBefore = [91] }, good with { DaysBefore = [.. Enumerable.Range(1, 11)] },
            good with { Recipients = [new WarningRecipient(WarningRecipientKind.User, Guid.Empty)] }, good with { Recipients = null! }, good with { Tell = null! }, good with { Webhooks = [""] },
            good with { Recipients = [.. Enumerable.Range(0, 51).Select(_ => new WarningRecipient(WarningRecipientKind.Contact, Guid.NewGuid()))] },
        ];
        foreach (var one in wrong)
        {
            (await _store.SaveAsync(one, 1, UserId.New(), Ct)).Error.Code.Value.ShouldBe(LicensingErrors.WarningsInvalid);
        }

        var record = _audit.Records.ShouldHaveSingleItem();
        record.Action.Value.ShouldBe("licence.warningsChanged");
        var details = record.Details!.Value.GetRawText();
        details.ShouldContain(_port.People[0].Recipient.Id.ToString());
        details.ShouldNotContain("Office");
    }

    private sealed class Gate(LicenceStatus status) : ILicenceGate
    {
        public event Action<LicenceStatus>? Changed
        {
            add { }
            remove { }
        }

        public LicenceStatus Status { get; set; } = status;

        public bool ReportSchedulesPaused => false;

        public bool IsAllowed(string feature) => true;

        public bool MayGoOn(string feature) => IsAllowed(feature);

        public QuotaCheck CheckQuota(QuotaName quota, decimal projected) => throw new NotSupportedException();
    }
}
