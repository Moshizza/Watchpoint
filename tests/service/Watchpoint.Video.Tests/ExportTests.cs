using System.Collections.Concurrent;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Ids;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Exports;
using Watchpoint.Video.Internal.Storage;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>Exports (spec VID §10).</summary>
[Trait("layer", "U")]
[Trait("spec", "VID")]
public sealed class ExportTests : IAsyncDisposable
{
    private static readonly VideoExportStatus _ready = new(VideoExportState.Ready, 1, (2 * VideoExportStatus.MaxChunk) + 7, "video/mp4");
    private static readonly VideoRequester _bob = VideoHarness.Alice with { User = TestIds.User(2) };
    private readonly ExportHarness _exports = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ScriptedLive Recorder => _exports.Cameras.Provider;

    public ValueTask DisposeAsync() => _exports.DisposeAsync();

    [Fact]
    public async Task VID_U_025_The_file_of_an_export_is_stored_with_its_hash_and_the_trail_says_who_had_what()
    {
        var asked = (await _exports.AskAsync()).Value;
        (await _exports.UntilAsync(asked, e => e.Progress == 25)).State.ShouldBe(CameraExportState.Running);
        Recorder.ExportStatus = _ready;
        var done = await _exports.UntilAsync(asked, CameraExportState.Ready);

        var file = _exports.Files.All.Values.ShouldHaveSingleItem();
        (file.Id.Value, file.Size, file.Sha256, file.Name).ShouldBe((done.File!.Value, _ready.Bytes!.Value, done.Sha256!, "Gate 2026-12-25 09-00-00.mp4"));
        (file.Category.Code, file.CreatedBy, file.ExpiresAt).ShouldBe(("video.export", VideoHarness.Alice.User, file.CreatedAt.AddDays(30)));
        Recorder.Calls.Where(c => c.StartsWith("read", StringComparison.Ordinal)).ShouldBe(["read 0", $"read {VideoExportStatus.MaxChunk}", $"read {2 * VideoExportStatus.MaxChunk}", $"read {_ready.Bytes}"]);
        _exports.Audit.Records.Select(r => r.Action.Value).ShouldBe(["video.exportRequested", "video.exportReady"]);
        _exports.Audit.Records.ShouldAllBe(r => r.Actor.Id == VideoHarness.Alice.User.Value && r.Objects.Single().Id == VideoHarness.Camera.Value);
        var trail = _exports.Audit.Records.Last().Details!.Value;
        trail.GetProperty("sha256").GetString().ShouldBe(file.Sha256);
        trail.GetProperty("from").GetString().ShouldBe("2026-12-25T09:00:00.0000000+00:00");
    }

    [Fact]
    public async Task VID_U_100_An_export_needs_both_rights_for_every_camera_and_what_the_grant_asks_for()
    {
        async Task<string> RefusedAsync(ExportRequest? request = null) => (await _exports.AskAsync(request)).Error.Code.Value;

        foreach (var right in new[] { "video.export", "video.playback" })
        {
            _exports.Grants.Denied[right] = "common.forbidden";
            (await RefusedAsync()).ShouldBe("common.forbidden");
            _exports.Grants.Denied.Clear();
        }

        _exports.Grants.Denied["operate.devices.view"] = "common.forbidden";
        (await RefusedAsync()).ShouldBe("registry.device.not_found");
        _exports.Grants.Denied.Clear();

        _exports.Grants.Limits = new GrantConstraints(MaxLookback: TimeSpan.FromMinutes(59));
        (await RefusedAsync()).ShouldBe(VideoErrors.LookbackExceeded);
        _exports.Grants.Limits = new GrantConstraints(RequireReason: true, RequireStepUp: true);
        (await RefusedAsync()).ShouldBe("common.validation.failed");
        (await RefusedAsync(ExportHarness.Request(reason: "Theft"))).ShouldBe("identity.stepup.required");
        _exports.Proofs.Good = "fresh";
        (await RefusedAsync(ExportHarness.Request(reason: " ", proof: "fresh"))).ShouldBe("common.validation.failed");
        _exports.Audit.Records.ShouldBeEmpty();
        (await _exports.AskAsync(ExportHarness.Request(reason: " Theft ", proof: "fresh"))).Value.Reason.ShouldBe("Theft");
        (await RefusedAsync(ExportHarness.Request(reason: "Theft", proof: "fresh"))).ShouldBe("identity.stepup.required", "a proof is good once");
        _exports.Audit.Records.ShouldHaveSingleItem().Details!.Value.GetProperty("reason").GetString().ShouldBe("Theft");
    }

    [Fact]
    public async Task VID_U_101_What_cannot_be_exported_is_refused_when_it_is_asked_for()
    {
        var good = ExportHarness.Request();
        async Task<string> RefusedAsync(ExportRequest request) => (await _exports.AskAsync(request)).Error.Code.Value;

        (await RefusedAsync(good with { Cameras = [] })).ShouldBe("common.validation.failed");
        (await RefusedAsync(good with { Cameras = [.. Enumerable.Range(1, 17).Select(i => TestIds.Uuid(i))] })).ShouldBe("common.validation.failed");
        (await RefusedAsync(good with { To = good.From })).ShouldBe("common.validation.failed");
        (await RefusedAsync(good with { To = ExportHarness.Now.AddMinutes(1) })).ShouldBe("common.validation.failed");
        (await RefusedAsync(good with { Password = string.Empty })).ShouldBe("common.validation.failed");
        (await RefusedAsync(good with { From = good.To.AddHours(-2).AddSeconds(-1) })).ShouldBe(VideoErrors.ExportTooLong);
        (await RefusedAsync(good with { Format = "video/avi" })).ShouldBe(VideoProviderErrors.Unsupported);
        Recorder.ExportPassword = false;
        (await RefusedAsync(good with { Password = ExportHarness.Password })).ShouldBe(VideoProviderErrors.Unsupported, "a file without the password that was asked for is not made");
        _exports.Cameras.Connections[TestIds.Device(2)] = ConnectionId.From(TestIds.Uuid(78));
        (await RefusedAsync(good with { Cameras = [VideoHarness.Camera.Value, TestIds.Device(2).Value] })).ShouldBe(VideoErrors.ExportSeveralSystems);
        (await _exports.ListAsync()).ShouldBeEmpty();
        _exports.Audit.Records.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("video.export")]
    [InlineData("video.playback")]
    [InlineData("operate.devices.view")]
    public async Task VID_U_102_Who_loses_the_right_gets_no_file(string right)
    {
        var running = (await _exports.AskAsync()).Value;
        var waiting = (await _exports.AskAsync()).Value;
        await _exports.UntilAsync(running, CameraExportState.Running);
        _exports.Grants.Denied[right] = "common.forbidden";
        Recorder.ExportStatus = _ready;
        foreach (var export in new[] { running, waiting })
        {
            (await _exports.UntilAsync(export, CameraExportState.Failed)).Error.ShouldBe(VideoErrors.ExportRightLost);
        }

        await _exports.Worker.DisposeAsync();
        _exports.Files.All.ShouldBeEmpty();
        _exports.Audit.Records.Count(r => r.Action.Value == "video.exportFailed" && r.Outcome == AuditOutcome.Failure).ShouldBe(2);
    }

    [Fact]
    public async Task VID_U_102_A_right_that_goes_while_the_file_comes_takes_the_file_away()
    {
        var asked = (await _exports.AskAsync()).Value;
        Recorder.ExportStatus = _ready;
        _exports.Files.Stored = () => _exports.Grants.Denied["video.export"] = "common.forbidden";
        (await _exports.UntilAsync(asked, CameraExportState.Failed)).ShouldSatisfyAllConditions(e => e.Error.ShouldBe(VideoErrors.ExportRightLost), e => e.File.ShouldBeNull());
        await _exports.Worker.DisposeAsync();
        _exports.Files.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task VID_U_103_Who_opens_the_file_needs_the_rights_now()
    {
        _exports.Grants.Limits = new GrantConstraints(MaxLookback: TimeSpan.FromHours(2));
        var asked = (await _exports.AskAsync()).Value;
        Recorder.ExportStatus = _ready;
        await _exports.UntilAsync(asked, CameraExportState.Ready);
        var file = _exports.Files.All.Values.Single();
        var policy = new ExportFiles(_exports.Store, _exports.Rights);
        var (alice, bob) = (new Person(VideoHarness.Alice.User), new Person(TestIds.User(2)));
        async Task<(bool, bool)> OpensAsync() => (await policy.CanReadAsync(file, [], alice, Ct), await policy.CanReadAsync(file, [], bob, Ct));

        (await OpensAsync()).ShouldBe((true, true));
        _exports.Time.Advance(TimeSpan.FromHours(2));
        (await OpensAsync()).ShouldBe((true, false), "too old for who looks now, not for who asked in time");
        _exports.Grants.Limits = new GrantConstraints(MaxLookback: TimeSpan.FromMinutes(30));
        (await OpensAsync()).ShouldBe((false, false));
        _exports.Grants.Limits = GrantConstraints.None;
        foreach (var right in new[] { "video.export", "video.playback", "operate.devices.view" })
        {
            _exports.Grants.Denied[right] = "common.forbidden";
            (await OpensAsync()).ShouldBe((false, false));
            _exports.Grants.Denied.Clear();
        }

        (await policy.CanReadAsync(file with { Id = FileId.New() }, [], alice, Ct)).ShouldBeFalse("not the file of that export");
        (await policy.CanUploadAsync(null, alice, Ct)).ShouldBeFalse();
        (await policy.CanDeleteAsync(file, [], alice, Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task VID_U_104_The_password_goes_to_the_system_only()
    {
        var asked = (await _exports.AskAsync(ExportHarness.Request(ExportHarness.Password))).Value;
        _exports.Vault.All.Values.ShouldHaveSingleItem().Name.ShouldNotContain(ExportHarness.Password);
        await _exports.UntilAsync(asked, e => e.State == CameraExportState.Running && e.Password is null);
        Recorder.Calls.ShouldContain(c => c.StartsWith("export", StringComparison.Ordinal) && c.EndsWith(ExportHarness.Password, StringComparison.Ordinal));
        _exports.Vault.All.ShouldBeEmpty();
        Recorder.ExportStatus = _ready;
        var done = await _exports.UntilAsync(asked, CameraExportState.Ready);

        var said = System.Text.Json.JsonSerializer.Serialize(new object[] { done, _exports.Service.Shown(done), _exports.Audit.Records.Select(r => r.Details), _exports.Files.All.Values.Select(f => f.Metadata) });
        said.ShouldNotContain(ExportHarness.Password);
        ExportHarness.Request(ExportHarness.Password).ToString().ShouldNotContain(ExportHarness.Password);
        _exports.Service.Shown(done).HasPassword.ShouldBeTrue();
        _exports.Audit.Records.First().Details!.Value.GetProperty("password").GetString().ShouldBe("true");

        // One that never begins leaves none either.
        var given = (await _exports.AskAsync(ExportHarness.Request(ExportHarness.Password))).Value;
        (await _exports.Service.CancelAsync(given.Id, VideoHarness.Alice, Ct)).IsSuccess.ShouldBeTrue();
        await _exports.UntilAsync(given, e => e.Password is null);
        _exports.Vault.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task VID_U_104_A_password_that_a_stopped_node_left_is_deleted_at_the_next_start()
    {
        var waits = (await _exports.AskAsync(ExportHarness.Request(ExportHarness.Password))).Value;
        var left = (await _exports.Passwords.KeepAsync(Guid.NewGuid(), ExportHarness.Password, Ct)).Value;
        var others = (await _exports.Vault.CreateAsync("snmp", SecretKind.Password, new SecretOwner("integrations", null), new byte[1], null, Ct)).Value;
        _exports.Time.Advance(TimeSpan.FromMinutes(11));
        var answered = (await _exports.Passwords.KeepAsync(Guid.NewGuid(), ExportHarness.Password, Ct)).Value;
        Recorder.Refusal = VideoProviderErrors.OfflineError();

        await _exports.Worker.RoundAsync(Ct);
        _exports.Vault.All.Keys.ShouldBe([SecretId.From(waits.Password!.Value), others, SecretId.From(answered)], ignoreOrder: true);
        _exports.Vault.All.Keys.ShouldNotContain(SecretId.From(left));
    }

    [Fact]
    public async Task VID_U_105_More_exports_than_a_person_may_run_wait_for_their_turn()
    {
        // Each on a connection of its own; nobody else is held up.
        List<ExportRecord> asked = [];
        for (var i = 1; i <= 3; i++)
        {
            asked.Add((await _exports.AskAsync(ExportHarness.Request() with { Cameras = [TestIds.Device(i).Value] })).Value);
            await MoveAsync(asked[^1], TestIds.Uuid(200 + i));
        }

        var other = (await _exports.AskAsync(ExportHarness.Request() with { Cameras = [TestIds.Device(4).Value] }, VideoHarness.Alice with { User = TestIds.User(2) })).Value;
        await MoveAsync(other, TestIds.Uuid(204));
        await _exports.UntilAsync(asked[1], CameraExportState.Running);
        await _exports.UntilAsync(other, CameraExportState.Running);
        (await _exports.RowAsync(asked[2])).State.ShouldBe(CameraExportState.Waiting);
        Recorder.ExportStatus = _ready;
        foreach (var export in asked)
        {
            await _exports.UntilAsync(export, CameraExportState.Ready);
        }

        // One system makes one at a time.
        Recorder.ExportStatus = new(VideoExportState.Running);
        var (first, second) = ((await _exports.AskAsync()).Value, (await _exports.AskAsync()).Value);
        await _exports.UntilAsync(first, CameraExportState.Running);
        await _exports.Worker.RoundAsync(Ct);
        (await _exports.RowAsync(second)).State.ShouldBe(CameraExportState.Waiting);
    }

    [Fact]
    public async Task VID_U_105_A_person_has_so_many_that_did_not_end()
    {
        for (var i = 0; i < ExportService.MaxOpen; i++)
        {
            (await _exports.AskAsync()).IsSuccess.ShouldBeTrue();
        }

        (await _exports.AskAsync(ExportHarness.Request(ExportHarness.Password))).Error.Code.Value.ShouldBe(VideoErrors.ExportLimitReached);
        _exports.Vault.All.ShouldBeEmpty();
        _exports.Audit.Records.Count.ShouldBe(ExportService.MaxOpen, "one that was refused was not asked for");
        (await _exports.AskAsync(null, VideoHarness.Alice with { User = TestIds.User(2) })).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task VID_U_106_Another_node_goes_on_with_an_export_and_the_system_is_asked_once()
    {
        var (here, there) = (new FakeOwnership { Owns = true }, new FakeOwnership());
        var (first, second) = (_exports.NewWorker(here), _exports.NewWorker(there));
        var asked = (await _exports.AskAsync()).Value;
        await _exports.UntilAsync(asked, CameraExportState.Running, first);
        await second.RoundAsync(Ct);
        (here.Owns, there.Owns) = (false, true);
        await first.RoundAsync(Ct);
        Recorder.ExportStatus = _ready;
        await _exports.UntilAsync(asked, CameraExportState.Ready, second);
        Recorder.Calls.Count(c => c.StartsWith("export", StringComparison.Ordinal)).ShouldBe(1);
        _exports.Files.All.Count.ShouldBe(1);
    }

    [Fact]
    public async Task VID_U_106_An_export_whose_start_nobody_confirmed_fails_and_is_not_started_again()
    {
        Recorder.Starting = new TaskCompletionSource().Task;
        var asked = (await _exports.AskAsync(ExportHarness.Request(ExportHarness.Password))).Value;
        await _exports.UntilAsync(asked, CameraExportState.Starting);
        await _exports.Worker.DisposeAsync();
        Recorder.Starting = Task.CompletedTask;

        var next = _exports.NewWorker();
        await next.RoundAsync(Ct);
        (await _exports.RowAsync(asked)).State.ShouldBe(CameraExportState.Starting, "the node before may still be at it");
        (await _exports.UntilAsync(asked, CameraExportState.Failed, next)).Error.ShouldBe(VideoErrors.ExportInterrupted);
        Recorder.Calls.ShouldNotContain(c => c.StartsWith("export", StringComparison.Ordinal));
        _exports.Vault.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task VID_U_107_A_file_that_is_not_whole_is_not_kept()
    {
        var asked = (await _exports.AskAsync()).Value;
        Recorder.ExportStatus = _ready with { Bytes = _ready.Bytes + 1 };
        (await _exports.UntilAsync(asked, CameraExportState.Failed)).ShouldSatisfyAllConditions(e => e.Error.ShouldBe(VideoErrors.ExportFailed), e => e.Attempts.ShouldBe(ExportWorker.MaxAttempts));
        _exports.Files.All.ShouldBeEmpty();

        // A system that is away for a while costs nothing.
        Recorder.ExportStatus = new(VideoExportState.Running);
        var again = (await _exports.AskAsync()).Value;
        await _exports.UntilAsync(again, CameraExportState.Running);
        Recorder.Refusal = VideoProviderErrors.OfflineError();
        for (var i = 0; i < 20; i++)
        {
            await _exports.UntilAsync(again, CameraExportState.Running);
            _exports.Time.Advance(ExportWorker.Every);
        }

        (Recorder.Refusal, Recorder.ExportStatus) = (null, _ready);
        await _exports.UntilAsync(again, CameraExportState.Ready);
    }

    [Fact]
    public async Task VID_U_107_An_export_that_does_not_end_in_a_day_fails()
    {
        var asked = (await _exports.AskAsync()).Value;
        await _exports.UntilAsync(asked, CameraExportState.Running);
        _exports.Time.Advance(ExportWorker.Longest);
        (await _exports.UntilAsync(asked, CameraExportState.Failed)).Error.ShouldBe(VideoErrors.ExportFailed);
    }

    [Fact]
    public async Task VID_U_108_People_see_and_end_their_own_exports()
    {
        var screen = new Screen();
        var topic = new ExportsTopic(_exports.Store, _exports.Service, _exports.Changes);
        await using var hers = (await topic.CreateAsync(new Person(VideoHarness.Alice.User), default, null, screen, Ct)).Value;
        var others = new Screen();
        await using var his = (await topic.CreateAsync(new Person(TestIds.User(2)), default, null, others, Ct)).Value;
        await hers.StartAsync(Ct);
        await his.StartAsync(Ct);
        var asked = (await _exports.AskAsync()).Value;
        var bob = VideoHarness.Alice with { User = TestIds.User(2) };
        (await _exports.ListAsync()).ShouldHaveSingleItem().Id.ShouldBe(asked.Id);
        (await _exports.ListAsync(bob)).ShouldBeEmpty();
        (await _exports.Service.GetAsync(asked.Id, bob, Ct)).Error.Code.Value.ShouldBe(VideoErrors.ExportNotFound);
        (await _exports.Service.CancelAsync(asked.Id, bob, Ct)).Error.Code.Value.ShouldBe(VideoErrors.ExportNotFound);

        await _exports.UntilAsync(asked, CameraExportState.Running);
        (await _exports.Service.CancelAsync(asked.Id, VideoHarness.Alice, Ct)).IsSuccess.ShouldBeTrue();
        (await _exports.Service.CancelAsync(asked.Id, VideoHarness.Alice, Ct)).IsSuccess.ShouldBeTrue();
        await _exports.Worker.RoundAsync(Ct);
        Recorder.ExportStatus = _ready;
        await _exports.Worker.DisposeAsync();
        (await _exports.RowAsync(asked)).State.ShouldBe(CameraExportState.Cancelled);
        _exports.Files.All.ShouldBeEmpty();
        _exports.Audit.Records.Select(r => r.Action.Value).ShouldBe(["video.exportRequested", "video.exportCancelled"]);
        await Eventually.UntilAsync(() => screen.Items.LastOrDefault()?.State == "cancelled", ct: Ct);
        screen.Items.ShouldAllBe(i => i.Id == asked.Id);
        others.Items.ShouldBeEmpty();
        await _exports.AskAsync(null, bob);
        await using var again = (await topic.CreateAsync(new Person(VideoHarness.Alice.User), default, null, others, Ct)).Value;
        await again.StartAsync(Ct);
        others.Items.ShouldHaveSingleItem().Id.ShouldBe(asked.Id, "who opens the list later has their last ones");
    }

    [Fact]
    public async Task VID_U_109_Without_a_record_nothing_is_exported_or_handed_out()
    {
        _exports.Audit.Fails = true;
        await Should.ThrowAsync<IOException>(() => _exports.AskAsync(ExportHarness.Request(ExportHarness.Password)));
        (await _exports.ListAsync()).ShouldBeEmpty();
        _exports.Vault.All.ShouldBeEmpty();

        _exports.Audit.Fails = false;
        var asked = (await _exports.AskAsync()).Value;
        Recorder.ExportStatus = _ready;
        _exports.Files.Stored = () => _exports.Audit.Fails = true;
        await _exports.UntilAsync(asked, e => e.Attempts == 1);
        await _exports.Worker.RoundAsync(Ct);
        (await _exports.RowAsync(asked)).File.ShouldBeNull();
        (_exports.Files.Stored, _exports.Audit.Fails) = (null, false);
        await _exports.UntilAsync(asked, CameraExportState.Ready);
        _exports.Files.All.Count.ShouldBe(1);
    }

    [Fact]
    public async Task VID_U_112_An_export_waits_for_a_second_person_when_the_grant_asks_for_one()
    {
        _exports.Grants.Limits = new GrantConstraints(RequireFourEyes: true);
        Recorder.ExportStatus = _ready;
        var asked = (await _exports.AskAsync()).Value;
        for (var i = 0; i < 5; i++)
        {
            await _exports.Worker.RoundAsync(Ct);
            _exports.Time.Advance(ExportWorker.Every);
        }

        (await _exports.RowAsync(asked)).State.ShouldBe(CameraExportState.AwaitingApproval);
        Recorder.Calls.ShouldNotContain(c => c.StartsWith("export", StringComparison.Ordinal));
        (await DecideAsync(asked, VideoHarness.Alice)).ShouldBe(VideoErrors.ExportApprovalSelf);
        (await _exports.Service.ListApprovalsAsync(VideoHarness.Alice, Ct)).ShouldBeEmpty();
        foreach (var right in new[] { "commands.approve", "video.export", "video.playback", "operate.devices.view" })
        {
            _exports.Grants.DeniedFor[_bob.User] = right;
            (await DecideAsync(asked, _bob)).ShouldBe(VideoErrors.ExportNotFound);
            (await _exports.Service.ListApprovalsAsync(_bob, Ct)).ShouldBeEmpty();
            (await _exports.Service.GetAsync(asked.Id, _bob, Ct)).IsSuccess.ShouldBeFalse();
        }

        _exports.Grants.DeniedFor.Clear();
        (await _exports.Service.ListApprovalsAsync(_bob, Ct)).ShouldHaveSingleItem().Id.ShouldBe(asked.Id);
        _exports.Service.Shown((await _exports.Service.GetAsync(asked.Id, _bob, Ct)).Value).ApprovalExpiresAt.ShouldBe(asked.RequestedAt.AddHours(4));
        (await _exports.Service.CancelAsync(asked.Id, _bob, Ct)).Error.Code.Value.ShouldBe(VideoErrors.ExportNotFound, "to decide is not to cancel");
        (await DecideAsync(asked, _bob)).ShouldBeNull();
        (await DecideAsync(asked, VideoHarness.Alice with { User = TestIds.User(3) })).ShouldBe(VideoErrors.ExportApprovalNotPending);
        (await _exports.UntilAsync(asked, CameraExportState.Ready)).Approver.ShouldBe(_bob.User.Value);

        _exports.Audit.Records.Select(r => (r.Action.Value, r.Actor.Id)).ShouldBe(
            [("video.exportRequested", VideoHarness.Alice.User.Value), ("video.exportApproved", _bob.User.Value), ("video.exportReady", VideoHarness.Alice.User.Value)]);
        _exports.Audit.Records.ElementAt(1).Details!.Value.GetProperty("requestedBy").GetGuid().ShouldBe(VideoHarness.Alice.User.Value);
        _exports.Audit.Records.Last().Details!.Value.GetProperty("decidedBy").GetGuid().ShouldBe(_bob.User.Value);
    }

    [Fact]
    public async Task VID_U_113_A_refused_or_forgotten_export_ends_and_its_password_goes()
    {
        _exports.Grants.Limits = new GrantConstraints(RequireFourEyes: true);
        var refused = (await _exports.AskAsync(ExportHarness.Request(ExportHarness.Password))).Value;
        (await DecideAsync(refused, _bob, " ")).ShouldBe("common.validation.failed");
        (await DecideAsync(refused, _bob, " Not this camera ")).ShouldBeNull();
        (await _exports.RowAsync(refused)).ShouldSatisfyAllConditions(e => e.State.ShouldBe(CameraExportState.Failed), e => e.Error.ShouldBe(VideoErrors.ExportRejected), e => e.DecisionReason.ShouldBe("Not this camera"));
        _exports.Vault.All.ShouldBeEmpty();
        var trail = _exports.Audit.Records.Last();
        (trail.Action.Value, trail.Actor.Id, trail.Details!.Value.GetProperty("reason").GetString()).ShouldBe(("video.exportRejected", _bob.User.Value, "Not this camera"));

        var forgotten = (await _exports.AskAsync(ExportHarness.Request(ExportHarness.Password))).Value;
        _exports.Time.Advance(TimeSpan.FromHours(4));
        (await DecideAsync(forgotten, _bob)).ShouldBe(VideoErrors.ExportApprovalNotPending);
        (await _exports.UntilAsync(forgotten, CameraExportState.Failed)).Error.ShouldBe(VideoErrors.ExportApprovalExpired);
        _exports.Vault.All.ShouldBeEmpty();
        Recorder.Calls.ShouldNotContain(c => c.StartsWith("export", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, VideoErrors.ExportRightLost)]
    [InlineData(2, VideoErrors.ExportApproverRightLost)]
    public async Task VID_U_114_Both_persons_need_their_rights_when_the_export_begins(int who, string error)
    {
        _exports.Grants.Limits = new GrantConstraints(RequireFourEyes: true);
        var asked = (await _exports.AskAsync()).Value;
        (await DecideAsync(asked, _bob)).ShouldBeNull();
        _exports.Grants.DeniedFor[TestIds.User(who)] = "video.export";
        (await _exports.UntilAsync(asked, CameraExportState.Failed)).Error.ShouldBe(error);
        Recorder.Calls.ShouldNotContain(c => c.StartsWith("export", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VID_U_115_A_decision_that_cannot_be_recorded_did_not_happen()
    {
        _exports.Grants.Limits = new GrantConstraints(RequireFourEyes: true);
        var asked = (await _exports.AskAsync()).Value;
        _exports.Audit.Fails = true;
        await Should.ThrowAsync<IOException>(() => DecideAsync(asked, _bob));
        (await _exports.RowAsync(asked)).ShouldSatisfyAllConditions(e => e.State.ShouldBe(CameraExportState.AwaitingApproval), e => e.Approver.ShouldBeNull());
        _exports.Audit.Fails = false;
        (await DecideAsync(asked, _bob)).ShouldBeNull();
    }

    [Fact]
    public async Task VID_U_116_Who_may_decide_is_told_of_the_export_and_how_it_goes_on()
    {
        _exports.Grants.Limits = new GrantConstraints(RequireFourEyes: true);
        var topic = new ExportsTopic(_exports.Store, _exports.Service, _exports.Changes);
        var (second, third) = (new Screen(), new Screen());
        _exports.Grants.DeniedFor[TestIds.User(3)] = "commands.approve";
        await using var his = (await topic.CreateAsync(new Person(_bob.User), default, null, second, Ct)).Value;
        await using var others = (await topic.CreateAsync(new Person(TestIds.User(3)), default, null, third, Ct)).Value;
        await his.StartAsync(Ct);
        await others.StartAsync(Ct);

        var asked = (await _exports.AskAsync()).Value;
        await _exports.Worker.RoundAsync(Ct);
        await Eventually.UntilAsync(() => second.Items.LastOrDefault()?.State == "awaitingApproval", ct: Ct);
        (await _exports.Service.CancelAsync(asked.Id, VideoHarness.Alice, Ct)).IsSuccess.ShouldBeTrue();
        await _exports.Worker.RoundAsync(Ct);
        await Eventually.UntilAsync(() => second.Items.Last().State == "cancelled", ct: Ct);
        third.Items.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("No")]
    public async Task VID_U_119_Who_decides_about_an_export_that_ended_meanwhile_is_told_so(string? refusal)
    {
        _exports.Grants.Limits = new GrantConstraints(RequireFourEyes: true);
        var asked = (await _exports.AskAsync(ExportHarness.Request(ExportHarness.Password))).Value;
        _exports.Audit.Meanwhile = async record =>
        {
            if (record.Actor.Id == _bob.User.Value)
            {
                (await _exports.Service.CancelAsync(asked.Id, VideoHarness.Alice, Ct)).IsSuccess.ShouldBeTrue();
            }
        };
        (await DecideAsync(asked, _bob, refusal)).ShouldBe(VideoErrors.ExportApprovalNotPending);
        (await _exports.UntilAsync(asked, e => e.Password is null)).State.ShouldBe(CameraExportState.Cancelled);
        _exports.Vault.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task VID_U_120_A_decision_whose_node_died_is_none()
    {
        _exports.Grants.Limits = new GrantConstraints(RequireFourEyes: true);
        var asked = (await _exports.AskAsync()).Value;
        (await _exports.Store.DecideAsync(asked.Id, _bob.User, null, Ct)).ShouldBeTrue();

        var carol = VideoHarness.Alice with { User = TestIds.User(3) };
        (await _exports.Service.ListApprovalsAsync(carol, Ct)).ShouldBeEmpty("nobody can decide any more");
        _exports.Service.Shown(await _exports.RowAsync(asked)).DecidedBy.ShouldBeNull();
        _exports.Time.Advance(TimeSpan.FromHours(4));
        var ended = await _exports.UntilAsync(asked, CameraExportState.Failed);
        (ended.Error, ended.Approver, _exports.Service.Shown(ended).DecidedBy).ShouldBe((VideoErrors.ExportApprovalExpired, null, null));
        _exports.Audit.Records.Last().ShouldSatisfyAllConditions(r => r.Action.Value.ShouldBe("video.exportFailed"), r => r.Details!.Value.TryGetProperty("decidedBy", out _).ShouldBeFalse());
        Recorder.Calls.ShouldNotContain(c => c.StartsWith("export", StringComparison.Ordinal));
    }

    private async Task<string?> DecideAsync(ExportRecord export, VideoRequester who, string? refusal = null) =>
        await _exports.Service.DecideAsync(export.Id, refusal, who, Ct) is { IsSuccess: false } no ? no.Error.Code.Value : null;

    [Fact]
    public async Task VID_U_117_An_export_ends_and_its_password_goes_also_when_no_node_has_its_connection()
    {
        var (one, two) = (_exports.NewWorker(new FakeOwnership()), _exports.NewWorker(new FakeOwnership()));
        async Task<ExportRecord> EndsAsync(ExportRecord export)
        {
            await _exports.UntilAsync(export, e => e.FinishedAt is not null, one);
            await Task.WhenAll(one.RoundAsync(Ct), two.RoundAsync(Ct));
            _exports.Vault.All.ShouldBeEmpty();
            return await _exports.RowAsync(export);
        }

        async Task<ExportRecord> AskAsync() => (await _exports.AskAsync(ExportHarness.Request(ExportHarness.Password))).Value;

        var old = await AskAsync();
        await one.RoundAsync(Ct);
        (await _exports.RowAsync(old)).State.ShouldBe(CameraExportState.Waiting);
        _exports.Time.Advance(ExportWorker.Longest);
        (await EndsAsync(old)).Error.ShouldBe(VideoErrors.ExportFailed);

        var cancelled = await AskAsync();
        (await _exports.Service.CancelAsync(cancelled.Id, VideoHarness.Alice, Ct)).IsSuccess.ShouldBeTrue();
        (await EndsAsync(cancelled)).State.ShouldBe(CameraExportState.Cancelled);

        var lost = await AskAsync();
        _exports.Grants.Denied["video.export"] = "common.forbidden";
        (await EndsAsync(lost)).Error.ShouldBe(VideoErrors.ExportRightLost);
        _exports.Audit.Records.Count(r => r.Action.Value == "video.exportFailed").ShouldBe(2, "one node ends it, not both");
    }

    [Fact]
    public async Task VID_U_118_A_node_that_does_not_know_a_new_right_yet_neither_ends_nor_begins_the_export()
    {
        var worker = _exports.NewWorker(new FakeOwnership { Owns = true });
        var asked = (await _exports.AskAsync()).Value;
        _exports.Grants.Denied["video.export"] = "common.forbidden";
        for (var i = 0; i < 4; i++)
        {
            await worker.RoundAsync(Ct);
            _exports.Time.Advance(ExportWorker.Every);
        }

        (await _exports.RowAsync(asked)).State.ShouldBe(CameraExportState.Waiting);
        _exports.Grants.Denied.Clear();
        await _exports.UntilAsync(asked, CameraExportState.Running, worker);

        // A later refusal is counted from its own beginning.
        _exports.Grants.Denied["video.export"] = "common.forbidden";
        await worker.RoundAsync(Ct);
        (await _exports.RowAsync(asked)).State.ShouldBe(CameraExportState.Running);
        (await _exports.UntilAsync(asked, CameraExportState.Failed, worker)).Error.ShouldBe(VideoErrors.ExportRightLost);
    }

    private async Task MoveAsync(ExportRecord export, Guid connection)
    {
        _exports.Cameras.Connections[DeviceId.From(export.Cameras[0])] = ConnectionId.From(connection);
        await using var db = _exports.CreateDbContext();
        await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ExecuteUpdateAsync(db.Exports.Where(e => e.Id == export.Id), s => s.SetProperty(e => e.Connection, connection), Ct);
    }

    /// <summary>What a client got.</summary>
    private sealed class Screen : ILiveSink
    {
        public ConcurrentQueue<ExportLiveItem> Items { get; } = new();

        public string SubscriptionId => "1";

        public void Snapshot(long sequence, IReadOnlyList<object> items, bool last)
        {
            foreach (var item in items)
            {
                Items.Enqueue((ExportLiveItem)item);
            }
        }

        public void Delta(long sequence, object item, string? coalesceKey) => Items.Enqueue((ExportLiveItem)item);

        public void Resync(string reason) => throw new NotSupportedException();
    }
}
