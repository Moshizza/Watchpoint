using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Notices;
using Watchpoint.Licensing.Internal.Portal;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Activation;
using Watchpoint.Licensing.Tests.Internal.Requests;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Watchpoint.Licensing.Tests.Internal.Validation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Portal;

public sealed class OnlineTests : IDisposable
{
    private static readonly UserId _user = UserId.From(Guid.CreateVersion7());

    private readonly ImportHarness _node = new();
    private readonly FakeSecretVault _vault = new();
    private readonly FakePortal _portal = new();
    private readonly UsageCalculator _usage;
    private readonly PortalClient _client;
    private readonly LicenceRequests _requests;
    private readonly OnlineRequests _online;
    private readonly CheckInService _checkIn;
    private readonly FakeRemoteHostsSource _hosts = new();
    private readonly FakeFeatureUsageSource _features = new("sso");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public OnlineTests()
    {
        _usage = new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), new FakeSessionRegistry(),
            new FakeMobileUserSightings(), _hosts, _features, _node.Time);
        _client = new PortalClient(FakePortal.Address, _portal, FakePortal.AnswerKeys);
        var key = new InstallationKey(_node.Database, _vault, _node.Audit);
        var installation = new InstallationIdProvider(ImportHarness.Site, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        _requests = new LicenceRequests(_node.Database,
            new NodeFootprints(_node.Database, new FakeFootprintCollector(), _node.Time, new LicensingOptions { NodeId = "node-a" }), _usage,
            installation, new FakeRegistryReader(), key, _node.Audit, _node.Time);
        _online = new OnlineRequests(_node.Database, _client, key, _node.Importer, _node.Audit, _node.Time);
        _checkIn = new CheckInService(_node.Database, _client, key, installation, _usage, _node.Importer, LicenceDbFixtures.Trusted,
            _node.Audit, _node.Time, _node.Guard);
    }

    public void Dispose()
    {
        _client.Dispose();
        _usage.Dispose();
        _node.Dispose();
    }

    private static string Licence(string type = "hardwareBound", int version = 1) => LicenceDbFixtures.SignedDocument(
        LicenceDbFixtures.PayloadJson(type: type, installationId: ImportHarness.Site.ToString("D"))
            .Replace("\"version\": 1", $"\"version\": {version}", StringComparison.Ordinal));

    private async Task<PreparedRequest> SubmittedAsync()
    {
        var prepared = (await _requests.PrepareAsync(new RequestForm(RequestKind.Activation, "ORDER-1", null, null), _user, Ct)).Value;
        Accept(prepared.Id);
        (await _online.SubmitAsync(prepared.Id, prepared.Sha256, _user, Ct)).IsSuccess.ShouldBeTrue();
        _portal.Calls.Clear();
        return prepared;
    }

    private void Accept(Guid id) => _portal.Answer = (_, _, _) => (HttpStatusCode.OK, $$"""{"requestId":"{{id}}","status":"received"}""");

    private void Answers(object body) => _portal.Answer = (_, _, _) => (HttpStatusCode.OK, JsonSerializer.Serialize(body));

    private void ChecksIn(string? licence = null, bool revoked = false, bool duplicate = false) =>
        _portal.Answer = (_, _, body) => (HttpStatusCode.OK, FakePortal.AnswerTo(body, a => a with { Licence = licence, Revoked = revoked, Duplicate = duplicate }));

    private async Task<(string Status, string? Message)> OneAsync()
    {
        var one = (await _requests.ListAsync(Ct)).ShouldHaveSingleItem();
        return (one.Status, one.Message);
    }

    [Fact]
    public async Task LIC_U_047_The_previewed_text_is_sent_signed_and_a_portal_that_does_not_answer_changes_nothing()
    {
        var prepared = (await _requests.PrepareAsync(new RequestForm(RequestKind.Activation, "ORDER-1", null, null), _user, Ct)).Value;

        (await _online.SubmitAsync(prepared.Id, "0000", _user, Ct)).Error.Code.Value.ShouldBe(LicensingErrors.RequestChanged);
        _portal.Calls.ShouldBeEmpty();
        (await _online.SubmitAsync(prepared.Id, prepared.Sha256, _user, Ct)).Error.Code.Value.ShouldBe(LicensingErrors.PortalUnreachable);
        (await OneAsync()).Status.ShouldBe("saved");

        Accept(prepared.Id);
        (await _online.SubmitAsync(prepared.Id, prepared.Sha256, _user, Ct)).IsSuccess.ShouldBeTrue();

        var sent = _portal.Calls[^1];
        sent.Path.ShouldBe("/api/v1/requests");
        LicenceRequestFile.Verify(sent.Body).Value.Document.ShouldBe(prepared.Document);
        (await OneAsync()).Status.ShouldBe("submitted");
        (await _online.SubmitAsync(prepared.Id, prepared.Sha256, _user, Ct)).Error.Code.Value.ShouldBe(LicensingErrors.RequestNotOpen);
        _node.Audit.Records.Count(r => r.Action.Value == "licence.requested").ShouldBe(2);
    }

    [Fact]
    public async Task LIC_U_138_A_request_that_may_have_left_is_kept_and_can_be_sent_again()
    {
        var first = (await _requests.PrepareAsync(new RequestForm(RequestKind.Activation, "ORDER-1", null, null), _user, Ct)).Value;
        // The portal takes it; its answer is lost on the way.
        _portal.Answer = (_, _, _) => (HttpStatusCode.BadGateway, "{}");
        (await _online.SubmitAsync(first.Id, first.Sha256, _user, Ct)).IsSuccess.ShouldBeFalse();

        _node.Time.Advance(TimeSpan.FromMinutes(1));
        await _requests.PrepareAsync(new RequestForm(RequestKind.Activation, "ORDER-2", null, null), _user, Ct);

        (await _requests.GetAsync(first.Id, Ct)).IsSuccess.ShouldBeTrue();
        Accept(first.Id);
        (await _online.SubmitAsync(first.Id, first.Sha256, _user, Ct)).IsSuccess.ShouldBeTrue();
        (await _requests.GetAsync(first.Id, Ct)).Value.Status.ShouldBe("submitted");
    }

    [Fact]
    public async Task LIC_U_139_One_tick_asks_about_three_requests_at_most_the_longest_waiting_first()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var prepared = (await _requests.PrepareAsync(new RequestForm(RequestKind.Activation, "ORDER-" + i, null, null), _user, Ct)).Value;
            Accept(prepared.Id);
            (await _online.SubmitAsync(prepared.Id, prepared.Sha256, _user, Ct)).IsSuccess.ShouldBeTrue();
            ids.Add(prepared.Id);
            _node.Time.Advance(TimeSpan.FromMinutes(5));
        }

        _portal.Calls.Clear();
        _node.Time.Advance(TimeSpan.FromHours(1));
        Answers(new { status = "pending" });
        await _online.PollDueAsync(Ct);

        _portal.Calls.Select(c => c.Path).ShouldBe(ids.Take(3).Select(id => $"/api/v1/requests/{id:D}"));
        _portal.Calls.Clear();
        await _online.PollDueAsync(Ct);
        _portal.Calls.Select(c => c.Path).ShouldBe(ids.Skip(3).Select(id => $"/api/v1/requests/{id:D}"));
    }

    [Theory]
    [InlineData("issued", LicenceNoticeKind.Issued)]
    [InlineData("rejected", LicenceNoticeKind.Rejected)]
    [InlineData("needsCorrection", LicenceNoticeKind.NeedsCorrection)]
    [InlineData("broken", LicenceNoticeKind.ImportRefused)]
    public async Task LIC_U_149_An_answer_is_told_once_and_tried_again_for_a_day(string answer, LicenceNoticeKind kind)
    {
        var notices = new FakeNotices();
        using var gate = new LicenceGate(_node.Validator, _node.Time);
        using var notifier = new LicenceNotifier(_node.Database, gate, _node.Time, NullLogger<LicenceNotifier>.Instance, notices);
        await SubmittedAsync();
        await notifier.RunOnceAsync(Ct);
        notices.Asked.ShouldBeEmpty();

        Answers(answer == "broken" ? new { status = "issued", licence = "{}" } : new { status = answer, licence = Licence() });
        _node.Time.Advance(TimeSpan.FromMinutes(20));
        await _online.PollDueAsync(Ct);
        await notifier.RunOnceAsync(Ct);
        notices.Failure = new TaskCanceledException("the database took too long");
        await notifier.RunOnceAsync(Ct);
        notices.Failure = null;
        notices.Taken = true;
        await notifier.RunOnceAsync(Ct);
        await notifier.RunOnceAsync(Ct);

        // Two refusals and the one that was taken: always the same id, so that another node adds none.
        notices.Asked.Count.ShouldBe(3);
        notices.Asked.Distinct().ShouldHaveSingleItem().Kind.ShouldBe(kind);
    }

    [Fact]
    public async Task LIC_U_150_An_answer_that_nobody_could_be_told_for_a_day_is_left()
    {
        var notices = new FakeNotices();
        using var gate = new LicenceGate(_node.Validator, _node.Time);
        using var notifier = new LicenceNotifier(_node.Database, gate, _node.Time, NullLogger<LicenceNotifier>.Instance, notices);
        await SubmittedAsync();
        Answers(new { status = "rejected" });
        _node.Time.Advance(TimeSpan.FromMinutes(20));
        await _online.PollDueAsync(Ct);
        await notifier.RunOnceAsync(Ct);
        _node.Time.Advance(TimeSpan.FromHours(25));
        notices.Taken = true;

        await notifier.RunOnceAsync(Ct);

        notices.Asked.ShouldHaveSingleItem();
    }

    private sealed class FakeNotices : ILicenceNotices
    {
        public List<LicenceNotice> Asked { get; } = [];

        public bool Taken { get; set; }

        public Exception? Failure { get; set; }

        public Task<bool> SendAsync(LicenceNotice notice, CancellationToken ct)
        {
            Asked.Add(notice);
            return Failure is null ? Task.FromResult(Taken) : Task.FromException<bool>(Failure);
        }
    }

    [Fact]
    public async Task LIC_U_140_Waiting_for_an_answer_can_be_ended()
    {
        var prepared = await SubmittedAsync();
        (await _online.StopWaitingAsync(prepared.Id, _user, Ct)).IsSuccess.ShouldBeTrue();
        _node.Time.Advance(TimeSpan.FromDays(1));

        await _online.PollDueAsync(Ct);

        _portal.Calls.ShouldBeEmpty();
        (await OneAsync()).Status.ShouldBe("abandoned");
        (await _online.StopWaitingAsync(prepared.Id, _user, Ct)).Error.Code.Value.ShouldBe(LicensingErrors.RequestNotOpen);
        _node.Audit.Records.Select(r => r.Action.Value).ShouldContain("licence.requestClosed");
    }

    [Theory]
    [InlineData("pending", "abandoned")]
    [InlineData("issued", "issued")]
    public async Task LIC_U_143_Ending_the_wait_during_a_poll_keeps_an_answer_that_arrived_and_nothing_older(string answer, string kept)
    {
        var prepared = await SubmittedAsync();
        Answers(new { status = answer, licence = Licence() });
        _portal.Meanwhile = async () => (await _online.StopWaitingAsync(prepared.Id, _user, Ct)).IsSuccess.ShouldBeTrue();
        _node.Time.Advance(TimeSpan.FromMinutes(20));

        await _online.PollDueAsync(Ct);

        (await OneAsync()).Status.ShouldBe(kept);
    }

    [Fact]
    public async Task LIC_U_048_An_answer_is_looked_for_until_the_licence_is_imported()
    {
        var prepared = await SubmittedAsync();
        Answers(new { status = "pending" });
        await _online.PollDueAsync(Ct);
        _portal.Calls.ShouldBeEmpty("not due yet");

        _node.Time.Advance(TimeSpan.FromMinutes(20));
        await _online.PollDueAsync(Ct);
        _portal.Calls.ShouldHaveSingleItem().Path.ShouldBe($"/api/v1/requests/{prepared.Id:D}");
        (await OneAsync()).Status.ShouldBe("submitted");

        _node.Time.Advance(TimeSpan.FromMinutes(20));
        Answers(new { status = "issued", licence = Licence() });
        await _online.PollDueAsync(Ct);

        (await OneAsync()).Status.ShouldBe("issued");
        var activated = _node.Audit.Records.Single(r => r.Action.Value == "licence.activated");
        activated.Actor.Kind.ShouldBe(ActorKind.System);
        activated.Details!.Value.GetProperty("requestId").GetGuid().ShouldBe(prepared.Id);
        _portal.Calls.Clear();
        _node.Time.Advance(TimeSpan.FromDays(1));
        await _online.PollDueAsync(Ct);
        _portal.Calls.ShouldBeEmpty("an answered request is not asked about again");
    }

    [Theory]
    [InlineData("rejected", "rejected")]
    [InlineData("needsCorrection", "needsCorrection")]
    public async Task LIC_U_048_A_refusal_of_the_portal_is_shown_as_plain_text(string status, string kept)
    {
        await SubmittedAsync();
        Answers(new { status, message = "Order\u0007 unknown " + new string('x', 5000) });
        _node.Time.Advance(TimeSpan.FromMinutes(20));

        await _online.PollDueAsync(Ct);

        var (now, message) = await OneAsync();
        now.ShouldBe(kept);
        message!.ShouldStartWith("Order unknown ");
        message.Length.ShouldBe(PortalClient.MaxMessage);
    }

    [Fact]
    public async Task LIC_U_048_A_licence_that_does_not_verify_is_not_imported()
    {
        await SubmittedAsync();
        Answers(new { status = "issued", licence = Licence().Replace("professional", "enterprise", StringComparison.Ordinal) });
        _node.Time.Advance(TimeSpan.FromMinutes(20));

        await _online.PollDueAsync(Ct);

        (await OneAsync()).ShouldBe(("importRefused", "licensing.licence.invalid_signature"));
        await using var db = _node.Database.CreateDbContext();
        (await db.Licences.AnyAsync(Ct)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, "huge")]
    public async Task LIC_U_135_An_answer_that_is_not_what_was_asked_for_is_no_answer(HttpStatusCode status, string body)
    {
        _portal.Answer = (_, _, _) => (status, body == "huge" ? "{\"status\":\"" + new string('a', PortalClient.MaxAnswer) + "\"}" : body);

        (await _client.ReadAsync(Guid.CreateVersion7(), Ct)).Error.Code.Value.ShouldBe(LicensingErrors.PortalUnreachable);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://portal.example")]
    [InlineData("https://user:password@portal.example")]
    [InlineData("portal.example")]
    public void LIC_U_136_Only_an_https_address_is_a_portal(string configured) => PortalClient.Address(configured).ShouldBeNull();

    [Fact]
    public async Task LIC_U_136_Without_a_portal_nothing_is_called_and_no_redirect_is_ever_followed()
    {
        using var handler = PortalClient.CreateHandler(null);
        handler.AllowAutoRedirect.ShouldBeFalse();
        using var none = new PortalClient(null, _portal);

        none.Configured.ShouldBeFalse();
        (await none.ReadAsync(Guid.CreateVersion7(), Ct)).Error.Code.Value.ShouldBe(LicensingErrors.PortalNotConfigured);
        _portal.Calls.ShouldBeEmpty();
    }

    private async Task ImportAsync(string licence) =>
        (await _node.Importer.ImportAsync(licence, _user, Ct)).IsSuccess.ShouldBeTrue();

    private async Task<LicenceStatus> EvaluateAsync() => await _node.Validator.ValidateAsync(Ct);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LIC_U_330_A_check_in_leaves_out_what_is_not_known_yet(bool known)
    {
        (_hosts.Count, _features.Now) = (known ? 3 : null, new FeaturesInUse(new HashSet<string> { "int.salto" }, known));
        await ImportAsync(Licence("onlineValidated"));
        ChecksIn();

        await _checkIn.RunDueAsync(Ct);

        var usage = JsonNode.Parse(_portal.Calls.ShouldHaveSingleItem().Body)!["usage"]!.AsObject();
        (usage.ContainsKey("remoteHosts"), usage.ContainsKey("features")).ShouldBe((known, known));
        if (known)
        {
            (usage["remoteHosts"]!.GetValue<int>(), usage["features"]!.AsArray().Single()!.GetValue<string>()).ShouldBe((3, "int.salto"));
        }
    }

    [Fact]
    public async Task LIC_U_056_An_online_validated_licence_checks_in_once_a_day_with_the_named_fields_only()
    {
        await ImportAsync(Licence("onlineValidated"));
        ChecksIn();

        await _checkIn.RunDueAsync(Ct);
        _node.Time.Advance(TimeSpan.FromHours(20));
        await _checkIn.RunDueAsync(Ct);

        var sent = _portal.Calls.ShouldHaveSingleItem();
        sent.Path.ShouldBe("/api/v1/checkin");
        var body = JsonNode.Parse(sent.Body)!.AsObject();
        body.Select(p => p.Key).Order(StringComparer.Ordinal)
            .ShouldBe("installationId licenceId nodePublicKey nonce sentAt signature usage version".Split(' '));
        // In UTC, so that the portal can refuse an old or repeated one.
        body["sentAt"]!.GetValue<string>().ShouldEndWith("Z");
        DateTimeOffset.Parse(body["sentAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBe(_node.Time.GetUtcNow() - TimeSpan.FromHours(20), TimeSpan.FromSeconds(1));
        var signature = Convert.FromBase64String(body["signature"]!.GetValue<string>());
        body.Remove("signature");
        using var signed = JsonDocument.Parse(body.ToJsonString());
        Signatures.Verify(Encoding.UTF8.GetBytes(sent.Body.Replace($"\"signature\":\"{Convert.ToBase64String(signature)}\",", string.Empty,
            StringComparison.Ordinal)), signature, Convert.FromBase64String(body["nodePublicKey"]!.GetValue<string>())).ShouldBeTrue();
        _node.Time.Advance(TimeSpan.FromHours(8));
        await _checkIn.RunDueAsync(Ct);
        _portal.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task LIC_U_153_A_check_in_under_way_when_the_node_stops_is_saved_with_its_licence()
    {
        await ImportAsync(Licence("onlineValidated"));
        ChecksIn(Licence("onlineValidated", version: 2));
        using var stop = new CancellationTokenSource();
        _portal.Meanwhile = stop.CancelAsync;

        await _checkIn.RunDueAsync(stop.Token);

        await using (var db = _node.Database.CreateDbContext())
        {
            (await db.CheckIns.SingleAsync(Ct)).LastSuccessAt.ShouldBe(_node.Time.GetUtcNow());
            (await db.Licences.SingleAsync(l => l.Current, Ct)).Version.ShouldBe(2);
        }

        // The next start does not send it again; a node that stops begins none.
        await _checkIn.RunDueAsync(Ct);
        _portal.Calls.ShouldHaveSingleItem();
        _node.Time.Advance(TimeSpan.FromDays(2));
        await Should.ThrowAsync<OperationCanceledException>(() => _checkIn.RunDueAsync(stop.Token));
        _portal.Calls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task LIC_U_156_What_was_planned_while_the_clock_was_far_ahead_is_not_waited_for()
    {
        await SubmittedAsync();
        await ImportAsync(Licence("onlineValidated"));
        await _checkIn.RunDueAsync(Ct);
        _portal.Calls.Clear();
        async Task PlanAsync(TimeSpan checkIn, TimeSpan poll)
        {
            await using var db = _node.Database.CreateDbContext();
            await db.CheckIns.ExecuteUpdateAsync(c => c.SetProperty(x => x.NextAt, _node.Time.GetUtcNow() + checkIn), Ct);
            await db.Requests.ExecuteUpdateAsync(r => r.SetProperty(x => x.NextPollAt, _node.Time.GetUtcNow() + poll), Ct);
        }

        // The longest that is ever waited is a day and a tenth, and four hours and a tenth.
        await PlanAsync(TimeSpan.FromHours(26), TimeSpan.FromHours(4.3));
        await _checkIn.RunDueAsync(Ct);
        await _online.PollDueAsync(Ct);
        _portal.Calls.ShouldBeEmpty();

        await PlanAsync(TimeSpan.FromDays(100), TimeSpan.FromDays(100));
        await _checkIn.RunDueAsync(Ct);
        await _online.PollDueAsync(Ct);
        _portal.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task LIC_U_056_A_hardware_bound_licence_never_checks_in()
    {
        await ImportAsync(Licence());

        await _checkIn.RunDueAsync(Ct);

        _portal.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_057_A_newer_licence_in_the_answer_is_imported_and_a_flag_is_no_check_in()
    {
        await ImportAsync(Licence("onlineValidated"));
        ChecksIn(Licence("onlineValidated", version: 2));
        await _checkIn.RunDueAsync(Ct);
        await using (var db = _node.Database.CreateDbContext())
        {
            (await db.Licences.SingleAsync(l => l.Current, Ct)).Version.ShouldBe(2);
        }

        DateTimeOffset? accepted;
        await using (var db = _node.Database.CreateDbContext())
        {
            accepted = (await db.CheckIns.SingleAsync(Ct)).LastSuccessAt;
        }

        _node.Time.Advance(TimeSpan.FromDays(2));
        ChecksIn(revoked: true);
        await _checkIn.RunDueAsync(Ct);

        await using (var db = _node.Database.CreateDbContext())
        {
            var row = await db.CheckIns.SingleAsync(Ct);
            (row.Flag, row.LastSuccessAt).ShouldBe(("revoked", accepted));
        }

        _node.Audit.Records.Select(r => r.Action.Value).ShouldContain("licence.checkInFlagged");
    }

    [Fact]
    public async Task LIC_U_058_Without_a_check_in_the_site_is_warned_from_day_23_and_restricted_after_day_30()
    {
        await ImportAsync(Licence("onlineValidated"));
        _node.Time.Advance(TimeSpan.FromDays(22));
        (await EvaluateAsync()).Issues.ShouldNotContain(i => i.Kind == LicenceIssueKind.OnlineValidationOverdue);

        // Importing the same file again is no check-in.
        await ImportAsync(Licence("onlineValidated"));
        _node.Time.Advance(TimeSpan.FromDays(2));
        var warned = await EvaluateAsync();
        warned.State.ShouldBe(LicenceState.Grace);
        var overdue = warned.Issues.Single(i => i.Kind == LicenceIssueKind.OnlineValidationOverdue);
        (overdue.GraceUntil!.Value - _node.Time.GetUtcNow()).ShouldBe(TimeSpan.FromDays(6));

        _node.Time.Advance(TimeSpan.FromDays(7));
        (await EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);

        ChecksIn();
        await _checkIn.RunDueAsync(Ct);
        (await EvaluateAsync()).State.ShouldBe(LicenceState.Licensed);
    }

    private async Task<CheckInRecord> CheckInAsync()
    {
        await _checkIn.RunDueAsync(Ct);
        await using var db = _node.Database.CreateDbContext();
        return await db.CheckIns.SingleAsync(Ct);
    }

    [Fact]
    public async Task LIC_U_286_A_site_that_the_portal_marks_as_a_duplicate_is_told_and_goes_on_for_as_long_as_it_checks_in()
    {
        await ImportAsync(Licence("onlineValidated"));
        ChecksIn(duplicate: true);
        for (var day = 0; day < 45; day++)
        {
            var row = await CheckInAsync();
            (row.Flag, row.Failures, row.Failure).ShouldBe(("duplicate", 0, null));
            _node.Time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromHours(3));
        }

        _portal.Calls.Count.ShouldBe(45, "once a day, and not more often");
        var status = await EvaluateAsync();
        (status.State, string.Join(",", status.Issues.Select(i => i.Kind))).ShouldBe((LicenceState.Licensed, "LicenceCopied"));
        _node.Audit.Records.Count(r => r.Action.Value == "licence.checkInFlagged").ShouldBe(1);

        ChecksIn();
        await CheckInAsync();
        (await EvaluateAsync()).Issues.ShouldBeEmpty("the portal took it back");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"portal.checkIn.clock"}""", CheckInFailure.Clock)]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"code":"portal.checkIn.refused"}""", CheckInFailure.Refused)]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"portal.checkIn.invalid"}""", CheckInFailure.Refused)]
    [InlineData(HttpStatusCode.Forbidden, "<html>Blocked by the proxy</html>", CheckInFailure.Unexpected)]
    [InlineData(HttpStatusCode.NotFound, """{"code":"something.else"}""", CheckInFailure.Unexpected)]
    [InlineData(HttpStatusCode.BadRequest, """{"code":7}""", CheckInFailure.Unexpected)]
    [InlineData(HttpStatusCode.BadRequest, "[]", CheckInFailure.Unexpected)]
    [InlineData(HttpStatusCode.BadRequest, "", CheckInFailure.Unexpected)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"code":"portal.too_many_requests"}""", CheckInFailure.Unreachable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}", CheckInFailure.Unreachable)]
    [InlineData(HttpStatusCode.OK, """{"licence":null,"revoked":false,"duplicate":false}""", CheckInFailure.Unexpected)]
    public async Task LIC_U_287_Why_a_check_in_failed_is_kept_until_one_succeeds(HttpStatusCode status, string body, CheckInFailure failure)
    {
        await ImportAsync(Licence("onlineValidated"));
        _portal.Answer = (_, _, _) => (status, body);
        var row = await CheckInAsync();
        (row.Failure, row.Failures, row.LastSuccessAt).ShouldBe((failure, 1, null));

        _node.Time.Advance(TimeSpan.FromHours(2));
        ChecksIn();
        row = await CheckInAsync();
        (row.Failure, row.Failures, row.LastSuccessAt).ShouldBe((null, 0, _node.Time.GetUtcNow()));
    }

    [Fact]
    public async Task LIC_U_287_An_endless_refusal_is_not_read_to_its_end()
    {
        await ImportAsync(Licence("onlineValidated"));
        _portal.Answer = (_, _, _) => (HttpStatusCode.BadRequest, $$"""{"code":"portal.checkIn.clock","more":"{{new string('x', PortalClient.MaxAnswer)}}"}""");

        (await CheckInAsync()).Failure.ShouldBe(CheckInFailure.Unexpected);
    }

    [Fact]
    public async Task LIC_U_310_A_licence_that_the_portal_calls_revoked_is_not_checked_in()
    {
        await ImportAsync(Licence("onlineValidated"));
        ChecksIn(revoked: true, duplicate: true);

        var row = await CheckInAsync();
        (row.Flag, row.Failure, row.LastSuccessAt).ShouldBe(("revoked", CheckInFailure.Revoked, null));
    }

    [Theory]
    [InlineData("the answer of the day before")]
    [InlineData("another installation")]
    [InlineData("another licence")]
    [InlineData("another version")]
    [InlineData("another time")]
    [InlineData("a flag that was changed")]
    [InlineData("a flag that is missing")]
    [InlineData("a licence that was added")]
    [InlineData("another format")]
    [InlineData("the key of licences")]
    [InlineData("a key that is not known")]
    [InlineData("no signature")]
    public async Task LIC_U_311_An_answer_of_the_portal_counts_only_with_its_signature_and_for_its_question(string what)
    {
        await ImportAsync(Licence("onlineValidated"));
        ChecksIn();
        var before = await CheckInAsync();
        before.Failure.ShouldBeNull();
        var old = FakePortal.AnswerTo(_portal.Calls[^1].Body);
        _node.Time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromHours(3));

        static string Edit(string answer, Action<JsonObject> edit)
        {
            var body = JsonNode.Parse(answer)!.AsObject();
            edit(body);
            return body.ToJsonString();
        }

        _portal.Answer = (_, _, body) => (HttpStatusCode.OK, what switch
        {
            "the answer of the day before" => old,
            "another installation" => FakePortal.AnswerTo(body, a => a with { InstallationId = Guid.NewGuid().ToString("D") }),
            "another licence" => FakePortal.AnswerTo(body, a => a with { LicenceId = "WP-OTHER" }),
            "another version" => FakePortal.AnswerTo(body, a => a with { Version = 2 }),
            "another time" => FakePortal.AnswerTo(body, a => a with { SentAt = "2026-01-03T10:00:00Z" }),
            "a flag that was changed" => Edit(FakePortal.AnswerTo(body, a => a with { Revoked = true }), b => b["revoked"] = false),
            "a flag that is missing" => Edit(FakePortal.AnswerTo(body), b => b.Remove("revoked")),
            "a licence that was added" => Edit(FakePortal.AnswerTo(body), b => b["licence"] = Licence("onlineValidated", version: 2)),
            "another format" => Edit(FakePortal.AnswerTo(body), b => b["format"] = "watchpoint-licence/1"),
            "the key of licences" => FakePortal.AnswerTo(body, keyId: LicenceDbFixtures.KeyId, key: LicenceDbFixtures.PrivateKey),
            "a key that is not known" => FakePortal.AnswerTo(body, key: Signatures.NewKeyPair().PrivateKey),
            _ => Edit(FakePortal.AnswerTo(body), b => b.Remove("signature")),
        });

        var row = await CheckInAsync();
        (row.Failure, row.LastSuccessAt, row.Flag).ShouldBe((CheckInFailure.Unexpected, before.LastSuccessAt, null), what);
        await using var db = _node.Database.CreateDbContext();
        (await db.Licences.SingleAsync(l => l.Current, Ct)).Version.ShouldBe(1);
    }

    [Fact]
    public async Task LIC_U_312_A_build_without_a_key_for_answers_asks_nothing_and_says_why()
    {
        await ImportAsync(Licence("onlineValidated"));
        ChecksIn();
        using var client = new PortalClient(FakePortal.Address, _portal, new TrustedKeys([], forLicences: false));
        var key = new InstallationKey(_node.Database, _vault, _node.Audit);
        var installation = new InstallationIdProvider(ImportHarness.Site, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

        await new CheckInService(_node.Database, client, key, installation, _usage, _node.Importer, LicenceDbFixtures.Trusted, _node.Audit, _node.Time, _node.Guard).RunDueAsync(Ct);

        _portal.Calls.ShouldBeEmpty();
        await using var db = _node.Database.CreateDbContext();
        (await db.CheckIns.SingleAsync(Ct)).Failure.ShouldBe(CheckInFailure.NoAnswerKey);
    }
}
