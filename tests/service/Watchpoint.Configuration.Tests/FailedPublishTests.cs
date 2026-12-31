using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Xunit;
using static Watchpoint.Configuration.Tests.ConfigHarness;
using static Watchpoint.Configuration.Tests.PublishHarness;

namespace Watchpoint.Configuration.Tests;

/// <summary>Publishes that fail for a reason that passes cost nobody the draft (spec CFG §7.1, #899).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class FailedPublishTests : IDisposable
{
    private const string LocationType = "registry.location";

    private readonly PublishHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task CFG_U_164_A_publish_that_loses_the_database_opens_the_draft_again_with_the_reason()
    {
        var draft = await DraftAsync(1);
        _h.Appliers["Registry"].DuringPrepare = () =>
        {
            _h.Store.Current!.Lost = true;
            throw new InvalidOperationException("the connection is closed");
        };

        (await PublishAsync(draft)).ShouldFailWith(ConfigurationErrors.PublishDatabaseLost).Kind.ShouldBe(ErrorKind.Unavailable);

        var open = await OpenAgainAsync(draft, ConfigurationErrors.PublishDatabaseLost);

        // Something else than the database: open again as well, and it says what.
        _h.Appliers["Registry"].DuringPrepare = () => throw new InvalidOperationException("a fault");
        (await PublishAsync(open)).ShouldFailWith(ConfigurationErrors.PublishFailed);
        open = await OpenAgainAsync(draft, ConfigurationErrors.PublishFailed);
        open.Problems[0].Args["reason"].ShouldBe(nameof(InvalidOperationException));

        // Busy: what the module says, and nothing in the draft is wrong.
        _h.Appliers["Registry"].DuringPrepare = null;
        (_h.Appliers["Registry"].RefuseWith, _h.Appliers["Registry"].RefuseKind) = ("registry.write.busy", ErrorKind.Unavailable);
        (await PublishAsync(open)).ShouldFailWith("registry.write.busy");
        open = await OpenAgainAsync(draft, "registry.write.busy");

        (await PublishAsync(open)).ShouldBeSuccess().Status.ShouldBe(DraftStatus.Published);
        _h.Store.Versions.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CFG_U_180_A_publish_that_met_another_write_says_so_and_leaves_the_draft_open()
    {
        var draft = await DraftAsync(1);
        _h.Appliers["Registry"].DuringPrepare = () => throw new InvalidOperationException("the save failed", new CollisionException());

        (await PublishAsync(draft)).ShouldFailWith("storage.write.busy").Kind.ShouldBe(ErrorKind.Conflict);

        var open = await OpenAgainAsync(draft, "storage.write.busy");
        _h.Store.Versions.ShouldBeEmpty();
        _h.Appliers["Registry"].DuringPrepare = null;
        (await PublishAsync(open)).ShouldBeSuccess().Status.ShouldBe(DraftStatus.Published);
        _h.Store.Versions.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CFG_U_165_A_draft_that_cannot_be_opened_again_yet_is_opened_when_the_database_is_back()
    {
        var draft = await DraftAsync(1);
        _h.Appliers["Registry"].DuringPrepare = () =>
        {
            _h.Config.Database.Away = _ => true;
            throw new DatabaseAwayException();
        };

        (await PublishAsync(draft)).ShouldFailWith(ConfigurationErrors.PublishDatabaseLost);

        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Publishing);
        _h.Logs.WithEventId(1340).ShouldHaveSingleItem();
        _h.Config.Database.Away = _ => false;
        await _h.Recovery.RunAsync(Ct);
        await OpenAgainAsync(draft, ConfigurationErrors.PublishInterrupted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CFG_U_166_When_the_answer_to_the_commit_is_lost_the_stored_version_decides(bool written)
    {
        var draft = await DraftAsync(1);
        _h.Store.LoseAnswer = written;

        var result = await PublishAsync(draft);

        _h.Logs.WithEventId(1338).ShouldHaveSingleItem();
        _h.Store.MaxConcurrent.ShouldBe(1, "asked under the publish lock, when the lost connection has let go of it");
        if (written)
        {
            result.ShouldBeSuccess().Version.ShouldBe(1);
            (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published);
            _h.Source.Documents.Keys.ShouldContain(Location(1));
            (_h.Audit.Records.Count, _h.Sink.Records.Count, _h.Appliers["Registry"].Aborted).ShouldBe((1, 1, 0));
        }
        else
        {
            result.ShouldFailWith(ConfigurationErrors.PublishDatabaseLost);
            var open = await OpenAgainAsync(draft, ConfigurationErrors.PublishDatabaseLost);
            _h.Source.Documents.ShouldBeEmpty();
            (await PublishAsync(open)).ShouldBeSuccess();
        }

        _h.Store.Versions.Count.ShouldBe(1);
        await _h.Recovery.RunAsync(Ct);
        _h.Audit.Records.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CFG_U_167_While_nobody_can_say_whether_it_was_written_the_draft_is_neither_offered_again_nor_published(bool written)
    {
        var draft = await DraftAsync(1);
        (_h.Store.LoseAnswer, _h.Store.OnLost) = (written, () => _h.Store.Away = true);

        (await PublishAsync(draft)).ShouldFailWith(ConfigurationErrors.PublishUnconfirmed).Kind.ShouldBe(ErrorKind.Unavailable);

        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Publishing);
        _h.Appliers["Registry"].Aborted.ShouldBe(1, "other writes of this node go on");
        _h.Audit.Records.ShouldBeEmpty();

        _h.Store.Away = false;
        await _h.Recovery.RunAsync(Ct);
        if (written)
        {
            (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published);
            _h.Audit.Records.Count.ShouldBe(1);
        }
        else
        {
            await OpenAgainAsync(draft, ConfigurationErrors.PublishInterrupted);
        }
    }

    [Fact]
    public async Task CFG_U_168_A_written_version_is_a_success_also_when_the_draft_cannot_be_told()
    {
        var draft = await DraftAsync(1);
        _h.Config.Database.Away = d => d.Status == DraftStatus.Published;

        (await PublishAsync(draft)).ShouldBeSuccess().Version.ShouldBe(1);

        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Publishing);
        _h.Logs.WithEventId(1341).ShouldHaveSingleItem();
        _h.Config.Database.Away = _ => false;
        await _h.Recovery.RunAsync(Ct);
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published);
        _h.Store.Versions.Count.ShouldBe(1);
        (_h.Audit.Records.Count, _h.Sink.Records.Count).ShouldBe((1, 1), "this node knows that it did both");
    }

    [Fact]
    public async Task CFG_U_169_An_approval_ends_with_the_publish_it_was_given_for()
    {
        using var h = new PublishHarness(new ConfigurationSettings { ApprovalRequiredFor = [LocationType] });
        var draft = await h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("Room"), null));
        var quick = (await h.Config.Drafts.CreateCoreAsync(Json.Name("Quick edit"), Alice, hidden: true, Ct)).Value;
        quick = await h.Config.SetAsync(quick, LocationType, 2, EntryOperation.Create, LocationJson("Hall"), null);
        foreach (var asked in new[] { draft, quick })
        {
            (await h.Publisher.PublishDraftAsync(asked.Id, Alice, asked.Version, "please", null, Ct)).ShouldBeSuccess().Status.ShouldBe(DraftStatus.AwaitingApproval);
        }

        // Before the publish began, and in the middle of it.
        foreach (var during in new[] { false, true })
        {
            h.Store.Away = !during;
            h.Appliers["Registry"].DuringPrepare = during ? () => throw new DatabaseAwayException() : null;
            (await h.Publisher.ApproveAsync(draft.Id, Bob, Ct)).ShouldFailWith(ConfigurationErrors.PublishDatabaseLost);
            (await h.Publisher.ApproveAsync(quick.Id, Bob, Ct)).ShouldFailWith(ConfigurationErrors.PublishDatabaseLost);

            var open = await h.ReloadAsync(draft);
            (open.Status, open.Approval, open.Problems.Single().Code).ShouldBe((DraftStatus.Open, null, ConfigurationErrors.PublishDatabaseLost));
            var waiting = await h.ReloadAsync(quick);
            (waiting.Status, waiting.Approval!.RequestedBy, waiting.Approval.ApprovedBy, waiting.Approval.Comment)
                .ShouldBe((DraftStatus.AwaitingApproval, Alice, null, "please"), "nobody would find a quick edit open");
            (await h.Publisher.ApproveAsync(draft.Id, Bob, Ct)).ShouldFailWith(ConfigurationErrors.DraftNotOpen);
            (await h.Publisher.PublishDraftAsync(open.Id, Alice, open.Version, "please", null, Ct)).ShouldBeSuccess().Status.ShouldBe(DraftStatus.AwaitingApproval);
        }

        h.Store.Away = false;
        h.Appliers["Registry"].DuringPrepare = null;
        (await h.Publisher.ApproveAsync(quick.Id, Bob, Ct)).ShouldBeSuccess().Status.ShouldBe(DraftStatus.Published);
        (await h.Publisher.ApproveAsync(draft.Id, Bob, Ct)).ShouldBeSuccess().Status.ShouldBe(DraftStatus.Published);
    }

    [Fact]
    public async Task CFG_U_170_Who_scheduled_a_publish_is_told_when_it_failed()
    {
        // Bob, a collaborator, schedules the draft of Alice.
        var draft = await DraftAsync(1);
        draft = (await _h.Config.Drafts.AddCollaboratorAsync(draft.Id, Alice, draft.Version, Bob, Ct)).ShouldBeSuccess();
        var at = _h.Time.GetUtcNow().AddHours(2);
        var key = "draft:" + draft.Id.Value.ToString("D");
        _h.Appliers["Registry"].DuringPrepare = () => throw new DatabaseAwayException();
        (await _h.Publisher.PublishDraftAsync(draft.Id, Bob, draft.Version, null, at, Ct)).ShouldBeSuccess();

        await _h.Scheduler.FireAsync(key);

        var open = await OpenAgainAsync(draft, ConfigurationErrors.PublishDatabaseLost);
        _h.Notices.Told.ShouldBe([(draft.Id, Bob)]);

        // Refused before it began; and a message that cannot be sent changes nothing.
        _h.Notices.Fail = true;
        (await _h.Publisher.PublishDraftAsync(draft.Id, Bob, open.Version, null, at, Ct)).ShouldBeSuccess();
        _h.Config.Authorizer.Denied.Add((Bob, "config.publish"));
        await _h.Scheduler.FireAsync(key);
        open = await OpenAgainAsync(draft, "common.forbidden");
        _h.Notices.Told.Count.ShouldBe(2);
        _h.Logs.WithEventId(1343).ShouldHaveSingleItem();

        // One that worked says nothing.
        _h.Config.Authorizer.Denied.Clear();
        _h.Appliers["Registry"].DuringPrepare = null;
        (await _h.Publisher.PublishDraftAsync(draft.Id, Bob, open.Version, null, at, Ct)).ShouldBeSuccess();
        await _h.Scheduler.FireAsync(key);
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published);
        _h.Notices.Told.Count.ShouldBe(2);
    }

    [Fact]
    public async Task CFG_U_171_Drafts_that_failed_before_the_update_are_open_again()
    {
        using var h = new PublishHarness(new ConfigurationSettings { ApprovalRequiredFor = ["scheduling.calendar"] });
        var failed = await FailedAsync(await h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("Room"), null)), h.Time.GetUtcNow());
        var quick = await FailedAsync(await HiddenAsync(LocationType, 2, LocationJson("Hall")));
        var approved = await FailedAsync(await HiddenAsync("scheduling.calendar", 3, """{"key":"office-hours","name":{"default":"Office hours"}}"""));
        var written = await h.DraftAsync((LocationType, 4, EntryOperation.Create, LocationJson("Wing"), null));
        (await h.Publisher.PublishDraftAsync(written.Id, Alice, written.Version, null, null, Ct)).ShouldBeSuccess();
        await FailedAsync(await h.ReloadAsync(written));

        await h.Recovery.RunAsync(Ct);
        await h.Recovery.RunAsync(Ct);

        var open = await h.ReloadAsync(failed);
        (open.Status, open.PublishAt, open.Entries.Count).ShouldBe((DraftStatus.Open, null, 1));
        open.Problems.Select(p => (p.Severity, p.Code)).ShouldBe([(ProblemSeverity.Warning, ConfigurationErrors.PublishFailed)]);
        (await h.ReloadAsync(quick)).Status.ShouldBe(DraftStatus.Discarded);
        var waiting = await h.ReloadAsync(approved);
        (waiting.Status, waiting.Approval!.RequestedBy, waiting.Approval.ApprovedBy).ShouldBe((DraftStatus.AwaitingApproval, Alice, null));
        (await h.ReloadAsync(written)).Status.ShouldBe(DraftStatus.Published, "its version is there: only the answer was lost");
        h.Store.Versions.Count.ShouldBe(1);
        (await h.Publisher.PublishDraftAsync(open.Id, Alice, open.Version, null, null, Ct)).ShouldBeSuccess();

        async Task<Draft> HiddenAsync(string type, long n, string json) =>
            await h.Config.SetAsync((await h.Config.Drafts.CreateCoreAsync(Json.Name("Quick edit"), Alice, hidden: true, Ct)).Value, type, n, EntryOperation.Create, json, null);

        async Task<Draft> FailedAsync(Draft draft, DateTimeOffset? publishAt = null)
        {
            var problem = new Problem(ProblemSeverity.Error, ConfigurationErrors.PublishFailed, new Dictionary<string, object?> { ["reason"] = "NpgsqlException" }, null, null, []);
            var next = draft with { Status = DraftStatus.Failed, PublishAt = publishAt, Problems = [problem], Version = draft.Version + 1 };
            (await h.Config.Repository.TryReplaceAsync(next, draft.Version, null, Ct)).ShouldBeTrue();
            return next;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CFG_U_173_A_draft_waits_for_its_approval_until_the_publish_has_taken_it(bool quickEdit)
    {
        using var h = new PublishHarness(new ConfigurationSettings { ApprovalRequiredFor = [LocationType] });
        var draft = (await h.Config.Drafts.CreateCoreAsync(Json.Name("Hall"), Alice, quickEdit, Ct)).Value;
        draft = await h.Config.SetAsync(draft, LocationType, 1, EntryOperation.Create, LocationJson("Hall"), null);
        (await h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, "please", null, Ct)).ShouldBeSuccess().Status.ShouldBe(DraftStatus.AwaitingApproval);

        // The database goes away for everything when the publish asks for its lock; the same is left when the node stops there.
        h.Store.OnBegin = () => (h.Store.Away, h.Config.Database.Gone) = (true, true);
        (await h.Publisher.ApproveAsync(draft.Id, Bob, Ct)).ShouldFailWith(ConfigurationErrors.PublishDatabaseLost);

        (h.Store.OnBegin, h.Store.Away, h.Config.Database.Gone) = (null, false, false);
        var waiting = await h.ReloadAsync(draft);
        (waiting.Status, waiting.Approval!.RequestedBy, waiting.Approval.ApprovedBy, waiting.Approval.Comment).ShouldBe((DraftStatus.AwaitingApproval, Alice, null, "please"));
        h.Logs.WithEventId(1344).ShouldHaveSingleItem();
        await h.Recovery.RunAsync(Ct);
        h.Store.Versions.ShouldBeEmpty("nobody approved it again");
        (await h.Publisher.ApproveAsync(draft.Id, Bob, Ct)).ShouldBeSuccess().Status.ShouldBe(DraftStatus.Published);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CFG_U_174_A_scheduled_publish_without_a_database_at_its_time_comes_again(bool alsoForReading)
    {
        var draft = await DraftAsync(1);
        var key = "draft:" + draft.Id.Value.ToString("D");
        (await _h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, null, _h.Time.GetUtcNow().AddHours(2), Ct)).ShouldBeSuccess();
        _h.Store.OnBegin = () => (_h.Store.Away, _h.Config.Database.Gone) = (true, alsoForReading);

        await Should.ThrowAsync<Exception>(() => _h.Scheduler.FireAsync(key));
        _h.Config.Database.Gone = false;
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Scheduled);
        _h.Notices.Told.ShouldBeEmpty("nothing is decided yet");

        (_h.Store.OnBegin, _h.Store.Away) = (null, false);
        await _h.Scheduler.FireAsync(key);
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published);
    }

    [Fact]
    public async Task CFG_U_175_The_time_of_a_scheduled_publish_is_not_over_while_its_end_is_unknown()
    {
        var draft = await DraftAsync(1);
        var key = "draft:" + draft.Id.Value.ToString("D");
        (await _h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, null, _h.Time.GetUtcNow().AddHours(2), Ct)).ShouldBeSuccess();
        (_h.Store.LoseAnswer, _h.Store.OnLost) = (false, () => _h.Store.Away = true);

        await Should.ThrowAsync<InvalidOperationException>(() => _h.Scheduler.FireAsync(key));
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Publishing);

        // The recovery tries it again; if this node stopped before that, the trigger would, which comes again all the same.
        _h.Store.Away = false;
        await _h.Recovery.RunAsync(Ct);
        await _h.Scheduler.FireAsync(key);
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published);
        _h.Store.Versions.Count.ShouldBe(1);
        _h.Notices.Told.ShouldBeEmpty();
    }

    private async Task<Draft> OpenAgainAsync(Draft draft, string reason)
    {
        var open = await _h.ReloadAsync(draft);
        open.Status.ShouldBe(DraftStatus.Open);
        open.Approval.ShouldBeNull();
        open.Entries.Select(e => e.EntryId).ShouldBe(draft.Entries.Select(e => e.EntryId));
        open.Problems.Select(p => (p.Severity, p.Code)).ShouldBe([(ProblemSeverity.Warning, reason)]);
        return open;
    }

    private Task<Result<PublishOutcome>> PublishAsync(Draft draft) => _h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, null, null, Ct);

    private Task<Draft> DraftAsync(long n) => _h.DraftAsync((LocationType, n, EntryOperation.Create, LocationJson("Room " + n), null));
}
