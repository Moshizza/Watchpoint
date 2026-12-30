using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Storage;
using Watchpoint.Configuration.Internal.Versions;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Registry.Contracts;
using Xunit;
using static Watchpoint.Configuration.Tests.ConfigHarness;
using static Watchpoint.Configuration.Tests.PublishHarness;

namespace Watchpoint.Configuration.Tests;

/// <summary>Publish, versions, rollback, merge and propagation (spec CFG §7–§8; T3.02).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class PublishTests : IDisposable
{
    private const string LocationType = "registry.location";
    private const string Calendar = "scheduling.calendar";
    private const string User = "identity.user";
    private readonly PublishHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task CFG_U_031_Publish_runs_the_modules_in_catalogue_order_inside_one_transaction()
    {
        var draft = await _h.DraftAsync(
            (User, 3, EntryOperation.Create, """{"login":"jdoe","displayName":"J. Doe"}""", null),
            (Calendar, 2, EntryOperation.Create, """{"key":"office-hours","name":{"default":"Office hours"}}""", null),
            (LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null));

        var version = (await _h.PublishAsync(draft)).ShouldBeSuccess();

        version.ShouldBe(1);
        _h.Calls.Where(c => c.Call == "prepare").Select(c => c.Module).ShouldBe(["Registry", "Scheduling", "Identity"]);
        var transactions = _h.Appliers.Values.SelectMany(a => a.Transactions).Distinct().ToList();
        transactions.Count.ShouldBe(1, "every module writes in the same transaction");
        _h.Store.Commits.ShouldBe(1);
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published);
        _h.Source.Documents.Keys.ShouldContain(Location(1));
        _h.Logs.WithEventId(1301).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task CFG_U_032_Revalidation_at_publish_catches_live_changes_since_the_last_validation()
    {
        _h.LiveLocation(1, "Building");
        var draft = await _h.DraftAsync((LocationType, 2, EntryOperation.Create, LocationJson("Floor", parent: 1), null));
        var changeSet = (await _h.Config.Drafts.BuildChangeSetAsync(draft.Id, Alice, Ct)).ShouldBeSuccess();

        _h.Source.Documents.Remove(Location(1)); // deleted meanwhile by another publish

        var result = await _h.Orchestrator.PublishAsync(changeSet, Alice, null, Ct);

        result.ShouldFailWith(ConfigurationErrors.PublishInvalid);
        var reopened = await _h.ReloadAsync(draft);
        reopened.Status.ShouldBe(DraftStatus.Open);
        reopened.Problems.ShouldContain(p => p.Code == ConfigurationErrors.ReferenceMissing);
        _h.Calls.ShouldBeEmpty();
        _h.Store.Commits.ShouldBe(0);
    }

    [Fact]
    public async Task CFG_U_033_Base_version_mismatch_is_a_conflict_listing_the_objects()
    {
        _h.LiveLocation(1, "Lobby");
        _h.LiveLocation(2, "Hall");
        var draft = await _h.DraftAsync(
            (LocationType, 1, EntryOperation.Update, LocationJson("Lobby A"), 1),
            (LocationType, 2, EntryOperation.Update, LocationJson("Hall B"), 1));
        var changeSet = (await _h.Config.Drafts.BuildChangeSetAsync(draft.Id, Alice, Ct)).ShouldBeSuccess();
        _h.LiveLocation(2, "Hall (renamed)", version: 2);

        var error = (await _h.Orchestrator.PublishAsync(changeSet, Alice, null, Ct)).ShouldFailWith(ConfigurationErrors.PublishConflict);

        error.Args["count"].ShouldBe(1);
        ((IEnumerable<string>)error.Args["objects"]!).ShouldBe([Location(2).ToString()]);
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Open);
        _h.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_034_A_failure_in_PrepareApply_rolls_back_every_module_and_opens_the_draft_again()
    {
        var draft = await _h.DraftAsync(
            (LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null),
            (Calendar, 2, EntryOperation.Create, """{"key":"office-hours","name":{"default":"Office hours"}}""", null));
        _h.Appliers["Scheduling"].RefuseWith = "scheduling.calendar.invalid";

        (await _h.PublishAsync(draft)).ShouldFailWith("scheduling.calendar.invalid");

        _h.Store.Commits.ShouldBe(0);
        _h.Store.Rollbacks.ShouldBe(1);
        _h.Store.Versions.ShouldBeEmpty();
        _h.Appliers["Registry"].Aborted.ShouldBe(1, "the module that prepared forgets its entries");
        _h.Appliers.Values.ShouldAllBe(a => a.Completed == 0);
        _h.Source.Documents.ShouldBeEmpty("nothing applied");
        var open = await _h.ReloadAsync(draft);
        open.Status.ShouldBe(DraftStatus.Open);
        open.Entries.Count.ShouldBe(2);
        open.Problems.ShouldHaveSingleItem().Code.ShouldBe("scheduling.calendar.invalid");
        _h.Logs.WithEventId(1302).ShouldHaveSingleItem();

        (await _h.PublishAsync(open)).ShouldBeSuccess();
    }

    [Fact]
    public async Task CFG_U_035_Version_row_with_inverse_and_diff()
    {
        _h.LiveLocation(1, "Lobby");
        _h.LiveLocation(3, "Old wing");
        var draft = await _h.DraftAsync(
            (LocationType, 1, EntryOperation.Update, LocationJson("Lobby A"), 1),
            (LocationType, 2, EntryOperation.Create, LocationJson("New wing"), null),
            (LocationType, 3, EntryOperation.Delete, null, 1));

        (await _h.PublishAsync(draft, comment: "reorganise")).ShouldBeSuccess();

        var record = _h.Store.Versions.ShouldHaveSingleItem();
        record.Version.Version.ShouldBe(1);
        record.Version.Comment.ShouldBe("reorganise");
        record.Version.Author.ShouldBe(Alice);
        record.Version.Draft.ShouldBe(draft.Id);
        record.Version.Summary.ShouldBe(new Dictionary<string, int>
        {
            ["registry.location:create"] = 1,
            ["registry.location:delete"] = 1,
            ["registry.location:update"] = 1,
        });
        var inverse = record.Inverse.ToDictionary(e => e.Ref);
        inverse[Location(1)].Operation.ShouldBe(EntryOperation.Update);
        inverse[Location(1)].BaseVersion.ShouldBe(2);
        Json.Text(inverse[Location(1)].Content!.Value).ShouldContain("\"Lobby\"");
        inverse[Location(2)].Operation.ShouldBe(EntryOperation.Delete);
        inverse[Location(2)].BaseVersion.ShouldBe(1);
        inverse[Location(3)].Operation.ShouldBe(EntryOperation.Create);
        Json.Text(inverse[Location(3)].Content!.Value).ShouldContain("Old wing");
        var diff = record.Diff.Single(d => d.Ref == Location(1));
        diff.Changes.ShouldHaveSingleItem().Path.ShouldBe("/name/default");
        diff.Changes[0].Before!.Value.GetString().ShouldBe("Lobby");
        diff.Changes[0].After!.Value.GetString().ShouldBe("Lobby A");
        record.Diff.Single(d => d.Ref == Location(2)).Changes.ShouldHaveSingleItem().Path.ShouldBe("/");
    }

    [Fact]
    public async Task CFG_U_036_CompleteApply_runs_after_the_commit_and_a_failure_reloads()
    {
        var draft = await _h.DraftAsync(
            (LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null),
            (Calendar, 2, EntryOperation.Create, """{"key":"office-hours","name":{"default":"Office hours"}}""", null));
        _h.Appliers["Registry"].FailComplete = true;

        (await _h.PublishAsync(draft)).ShouldBeSuccess();

        _h.Calls.ShouldBe([("Registry", "prepare"), ("Scheduling", "prepare"), ("Registry", "complete"), ("Scheduling", "complete")]);
        _h.Store.Commits.ShouldBe(1);
        _h.Appliers["Registry"].Reloaded.ShouldHaveSingleItem().ShouldBe([Location(1)]);
        _h.Source.Documents.Keys.ShouldContain(Location(1), "reloaded from the committed state");
        _h.Logs.WithEventId(1304).ShouldHaveSingleItem();
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published, "the version stands");
    }

    [Fact]
    public async Task CFG_U_037_Config_published_record_contents()
    {
        _h.LiveLocation(1, "Lobby");
        var draft = await _h.DraftAsync(
            (LocationType, 1, EntryOperation.Update, LocationJson("Lobby A"), 1),
            (LocationType, 2, EntryOperation.Create, LocationJson("Wing"), null));

        (await _h.PublishAsync(draft)).ShouldBeSuccess();

        var (body, actor) = _h.Sink.Records.ShouldHaveSingleItem();
        actor.ShouldBe(Alice);
        body.Version.ShouldBe(1);
        body.DraftId.ShouldBe(draft.Id);
        body.NodeId.ShouldBe(Node);
        body.Changes.ShouldBe([
            new PublishedChange(LocationType, Id(1), EntryOperation.Update, 2),
            new PublishedChange(LocationType, Id(2), EntryOperation.Create, 1),
        ], ignoreOrder: true);
    }

    [Fact]
    public async Task CFG_U_161_A_stored_draft_above_the_limit_is_refused_and_stays_open()
    {
        var draft = await _h.DraftAsync([.. Enumerable.Range(1, 4).Select(i => (LocationType, (long)i, EntryOperation.Create, (string?)LocationJson($"L{i}"), (long?)null))]);
        using var smaller = new PublishHarness(new ConfigurationSettings { MaxDraftEntries = 3 });
        await smaller.Config.Repository.AddAsync(draft, hidden: false, Ct);

        (await smaller.PublishAsync(draft)).ShouldFailWith("config.publish.invalid");

        var after = await smaller.ReloadAsync(draft);
        after.Status.ShouldBe(DraftStatus.Open);
        after.Problems.Single(p => p.Object is null).ShouldSatisfyAllConditions(p => p.Code.ShouldBe("config.draft.too_large"), p => p.Args["max"].ShouldBe(3));
        smaller.Calls.ShouldBeEmpty();

        // Taking one out makes it publishable: nothing of the work is lost.
        after = (await smaller.Config.Drafts.RemoveEntryAsync(draft.Id, Alice, after.Version, after.Entries[0].EntryId, Ct)).ShouldBeSuccess();
        (await smaller.PublishAsync(after)).ShouldBeSuccess();
    }

    [Fact]
    public async Task CFG_U_162_The_record_of_the_largest_publish_fits_the_log()
    {
        const int count = RegistryChangeBatch.MaxChanges;
        var draft = await _h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("L1"), null));
        draft = (await _h.Config.Drafts.AddEntriesAsync(draft.Id, Alice, draft.Version,
            [.. Enumerable.Range(2, count - 1).Select(i => new EntryRequest(Location(i), EntryOperation.Create, null, Doc(LocationJson($"L{i}"))))], validate: false, Ct)).ShouldBeSuccess();

        (await _h.PublishAsync(draft)).ShouldBeSuccess();

        var body = _h.Sink.Records.ShouldHaveSingleItem().Body;
        body.ChangeCount.ShouldBe(count, "whoever reads it sees that the list is not all of it");
        body.Changes.Count.ShouldBe(ConfigPublishedBody.MaxChanges);
        var longest = _h.Config.Types.All.MaxBy(t => t.Type.Length)!.Type;
        var largest = body with { Changes = [.. body.Changes.Select(c => c with { Type = longest, Operation = EntryOperation.Update, NewVersion = long.MaxValue })] };
        JsonSerializer.SerializeToUtf8Bytes(largest, ConfigJsonContext.Default.ConfigPublishedBody).Length.ShouldBeLessThan(1_000_000);
    }

    [Fact]
    public async Task CFG_U_038_The_publish_lock_serialises_concurrent_publishes()
    {
        var first = await _h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("A"), null));
        var second = await _h.DraftAsync((LocationType, 2, EntryOperation.Create, LocationJson("B"), null));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Appliers["Registry"].DuringPrepare = () =>
        {
            entered.TrySetResult();
            _h.Appliers["Registry"].DuringPrepare = null;
            return release.Task;
        };

        var one = _h.PublishAsync(first);
        await entered.Task.WaitAsync(Ct);
        var two = _h.PublishAsync(second);
        await Task.Yield();
        _h.Appliers["Registry"].Prepared.Count.ShouldBe(1, "the second publish waits for the lock");
        release.SetResult();

        var versions = new[] { (await one).ShouldBeSuccess(), (await two).ShouldBeSuccess() };
        versions.Order().ShouldBe([1L, 2L]);
        _h.Store.MaxConcurrent.ShouldBe(1);
    }

    [Fact]
    public async Task CFG_U_039_Scheduled_publish_fires_at_its_time()
    {
        var draft = await _h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null));
        var at = _h.Time.GetUtcNow().AddHours(2);

        var outcome = (await _h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, "night change", at, Ct)).ShouldBeSuccess();

        outcome.ShouldBe(new PublishOutcome(DraftStatus.Scheduled, null));
        var scheduled = await _h.ReloadAsync(draft);
        scheduled.Status.ShouldBe(DraftStatus.Scheduled);
        scheduled.PublishAt.ShouldBe(at);
        var key = "draft:" + draft.Id.Value.ToString("D");
        _h.Scheduler.Pending[key].At.ShouldBe(at);
        _h.Store.Versions.ShouldBeEmpty();

        await _h.Scheduler.FireAsync(key);

        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published);
        _h.Store.Versions.ShouldHaveSingleItem().Version.Comment.ShouldBe("night change");

        // After a restart the schedules are armed again.
        var later = await _h.DraftAsync((LocationType, 2, EntryOperation.Create, LocationJson("Wing"), null));
        (await _h.Publisher.PublishDraftAsync(later.Id, Alice, later.Version, null, at, Ct)).ShouldBeSuccess();
        _h.Scheduler.Pending.Clear();
        using var restarted = _h.NewPublisher(_h.Scheduler);
        await restarted.ResumeSchedulesAsync(Ct);
        _h.Scheduler.Pending.Keys.ShouldBe(["draft:" + later.Id.Value.ToString("D")]);
    }

    [Fact]
    public async Task CFG_U_110_An_object_that_asks_for_it_is_published_only_with_a_step_up_proof()
    {
        var critical = new ObjectTypeDefinition("test.critical", "Registry", Permissions("config.registry"),
            """{"type":"object","required":["name"],"additionalProperties":false,"properties":{"name":{"type":"string"}}}""", [])
        {
            StepUp = (entry, _, _) => ValueTask.FromResult(entry.Content?.ToString().Contains("Critical", StringComparison.Ordinal) == true),
        };
        using var h = new PublishHarness(null, new DocumentObjectType(critical, new FakeSource()));
        var draft = await h.DraftAsync(("test.critical", 1, EntryOperation.Create, """{"name":"Critical"}""", null));
        var session = SessionId.New();
        Task<Result<PublishOutcome>> Publish(PublishProof? proof, DateTimeOffset? at = null) => h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, null, at, proof, Ct);

        (await Publish(null)).ShouldFailWith("identity.stepup.required");
        (await Publish(null, h.Time.GetUtcNow().AddHours(1))).ShouldFailWith("identity.stepup.required"); // nobody is there when its time comes
        (await Publish(new PublishProof("old", session))).ShouldFailWith("identity.stepup.invalid");
        (await h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Open);

        // A quick edit has no way to give a proof.
        (await h.Config.Quick.ApplyAsync([new EntryRequest(ConfigHarness.Ref("test.critical", 2), EntryOperation.Create, null,
            ConfigHarness.Doc("""{"name":"Critical"}"""))], Alice, null, Ct)).ShouldFailWith("identity.stepup.required");

        (await Publish(new PublishProof("fresh", session))).ShouldBeSuccess().Status.ShouldBe(DraftStatus.Published);

        var harmless = await h.DraftAsync(("test.critical", 3, EntryOperation.Create, """{"name":"Harmless"}""", null));
        (await h.Publisher.PublishDraftAsync(harmless.Id, Alice, harmless.Version, null, null, Ct)).ShouldBeSuccess();

        // Refused for want of a proof, nothing was asked of an approver: neither the draft nor the audit says so.
        using var approved = new PublishHarness(new ConfigurationSettings { ApprovalRequiredFor = ["test.critical"] }, new DocumentObjectType(critical, new FakeSource()));
        var waiting = await approved.DraftAsync(("test.critical", 1, EntryOperation.Create, """{"name":"Critical"}""", null));
        (await approved.Publisher.PublishDraftAsync(waiting.Id, Alice, waiting.Version, null, null, null, Ct)).ShouldFailWith("identity.stepup.required");
        (await approved.Config.Quick.ApplyAsync([new EntryRequest(ConfigHarness.Ref("test.critical", 2), EntryOperation.Create, null,
            ConfigHarness.Doc("""{"name":"Critical"}"""))], Alice, null, Ct)).ShouldFailWith("identity.stepup.required");
        (await approved.ReloadAsync(waiting)).Status.ShouldBe(DraftStatus.Open);
        approved.Audit.Steps.ShouldBeEmpty();
        approved.Config.Audit.Steps.ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_109_A_scheduled_draft_that_comes_due_twice_is_published_once_and_a_cut_off_one_stays_scheduled()
    {
        var draft = await _h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null));
        var at = _h.Time.GetUtcNow().AddHours(2);
        (await _h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, "night change", at, Ct)).ShouldBeSuccess();
        var key = "draft:" + draft.Id.Value.ToString("D");
        var (_, publish) = _h.Scheduler.Pending[key];

        // Asked again every minute: an armed schedule stays as it is.
        await _h.Publisher.ResumeSchedulesAsync(Ct);
        _h.Scheduler.Pending[key].Callback.ShouldBeSameAs(publish);

        // The node stops firing before it began: the draft waits for the next one.
        await Should.ThrowAsync<OperationCanceledException>(async () => await publish(new CancellationToken(canceled: true)));
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Scheduled);

        // Two nodes at the same moment.
        var elsewhere = new FakeScheduler();
        using var other = _h.NewPublisher(elsewhere);
        await other.ResumeSchedulesAsync(Ct);
        await Task.WhenAll(publish(Ct).AsTask(), elsewhere.FireAsync(key));

        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published);
        _h.Store.Versions.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CFG_U_040_Approval_request_approve_by_another_user_reject_with_reason()
    {
        using var h = new PublishHarness(new ConfigurationSettings { ApprovalRequiredFor = [LocationType] });
        var draft = await h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null));

        (await h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, "needs review", null, Ct)).ShouldBeSuccess()
            .ShouldBe(new PublishOutcome(DraftStatus.AwaitingApproval, null));
        var waiting = await h.ReloadAsync(draft);
        waiting.Status.ShouldBe(DraftStatus.AwaitingApproval);
        waiting.Approval!.RequestedBy.ShouldBe(Alice);
        h.Store.Versions.ShouldBeEmpty();

        (await h.Publisher.ApproveAsync(draft.Id, Alice, Ct)).ShouldFailWith(ConfigurationErrors.ApprovalSelfForbidden);
        h.Config.Authorizer.Denied.Add((Bob, "config.approve"));
        (await h.Publisher.ApproveAsync(draft.Id, Bob, Ct)).ShouldFailWith("common.forbidden");
        h.Config.Authorizer.Denied.Clear();

        var approved = (await h.Publisher.ApproveAsync(draft.Id, Bob, Ct)).ShouldBeSuccess();
        approved.Status.ShouldBe(DraftStatus.Published);
        h.Store.Versions.ShouldHaveSingleItem().Version.Comment.ShouldBe("needs review");

        var other = await h.DraftAsync((LocationType, 2, EntryOperation.Create, LocationJson("Wing"), null));
        (await h.Publisher.PublishDraftAsync(other.Id, Alice, other.Version, null, null, Ct)).ShouldBeSuccess();
        (await h.Publisher.RejectAsync(other.Id, Bob, "wrong floor", Ct)).ShouldBeSuccess();
        var rejected = await h.ReloadAsync(other);
        rejected.Status.ShouldBe(DraftStatus.Open);
        var problem = rejected.Problems.Single(p => p.Code == ConfigurationErrors.ApprovalRejected);
        problem.Severity.ShouldBe(ProblemSeverity.Warning);
        problem.Args["reason"].ShouldBe("wrong floor");
        h.Store.Versions.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CFG_U_041_Rollback_draft_is_the_inverse_of_a_version_validated_against_the_current_state()
    {
        _h.LiveLocation(1, "Lobby");
        var draft = await _h.DraftAsync(
            (LocationType, 1, EntryOperation.Update, LocationJson("Lobby A"), 1),
            (LocationType, 2, EntryOperation.Create, LocationJson("Wing"), null));
        (await _h.PublishAsync(draft)).ShouldBeSuccess();

        var rollbackId = (await _h.Versions.CreateRollbackDraftAsync(1, Bob, restore: false, Ct)).ShouldBeSuccess();

        var rollback = (await _h.Config.Drafts.GetAsync(rollbackId, Bob, Ct)).ShouldBeSuccess();
        rollback.Owner.ShouldBe(Bob);
        rollback.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty();
        var entries = rollback.Entries.ToDictionary(e => e.Ref);
        entries[Location(1)].Operation.ShouldBe(EntryOperation.Update);
        entries[Location(1)].BaseVersion.ShouldBe(2);
        entries[Location(2)].Operation.ShouldBe(EntryOperation.Delete);
        _h.Logs.WithEventId(1310).ShouldHaveSingleItem();

        (await _h.PublishAsync(rollback)).ShouldBeSuccess().ShouldBe(2);
        Json.Text(_h.Live(Location(1))).ShouldContain("\"Lobby\"");
        _h.Source.Documents.ContainsKey(Location(2)).ShouldBeFalse();

        // Validated against the current state: undoing version 1 again is now outdated.
        var stale = (await _h.Versions.CreateRollbackDraftAsync(1, Bob, restore: false, Ct)).ShouldBeSuccess();
        (await _h.Config.Drafts.GetAsync(stale, Bob, Ct)).ShouldBeSuccess().Problems.ShouldContain(p => p.Code == ConfigurationErrors.EntryOutdated);
        (await _h.Versions.CreateRollbackDraftAsync(99, Bob, false, Ct)).ShouldFailWith(ConfigurationErrors.VersionNotFound);
    }

    [Fact]
    public async Task CFG_U_042_Restore_to_version_v_undoes_every_later_version()
    {
        _h.LiveLocation(1, "Lobby");
        await PublishAsync((LocationType, 1, EntryOperation.Update, LocationJson("v1"), 1));                // version 1: Lobby → v1
        await PublishAsync((LocationType, 1, EntryOperation.Update, LocationJson("v2"), 2),                 // version 2: v1 → v2, + Wing
            (LocationType, 2, EntryOperation.Create, LocationJson("Wing"), null));
        await PublishAsync((LocationType, 1, EntryOperation.Update, LocationJson("v3"), 3),                 // version 3: v2 → v3, Wing renamed
            (LocationType, 2, EntryOperation.Update, LocationJson("Wing 2"), 1));

        var id = (await _h.Versions.CreateRollbackDraftAsync(1, Alice, restore: true, Ct)).ShouldBeSuccess();
        var restore = (await _h.Config.Drafts.GetAsync(id, Alice, Ct)).ShouldBeSuccess();

        var entries = restore.Entries.ToDictionary(e => e.Ref);
        entries.Count.ShouldBe(2);
        entries[Location(1)].Operation.ShouldBe(EntryOperation.Update);
        entries[Location(1)].BaseVersion.ShouldBe(4, "based on the live version");
        Json.Text(entries[Location(1)].Content!.Value).ShouldContain("\"v1\"", Case.Sensitive, "the state right after version 1");
        entries[Location(2)].Operation.ShouldBe(EntryOperation.Delete, "it did not exist at version 1");
        entries[Location(2)].BaseVersion.ShouldBe(2);

        (await _h.PublishAsync(restore)).ShouldBeSuccess();
        Json.Text(_h.Live(Location(1))).ShouldContain("\"v1\"");
        _h.Source.Documents.ContainsKey(Location(2)).ShouldBeFalse();
    }

    [Fact]
    public async Task CFG_U_043_Object_at_version_v()
    {
        _h.LiveLocation(1, "Lobby");
        await PublishAsync((LocationType, 1, EntryOperation.Update, LocationJson("v1"), 1));
        await PublishAsync((LocationType, 2, EntryOperation.Create, LocationJson("Wing"), null));
        await PublishAsync((LocationType, 1, EntryOperation.Update, LocationJson("v3"), 2));

        Json.Text((await _h.Versions.GetObjectAtVersionAsync(Location(1), 1, Ct)).ShouldBeSuccess()).ShouldContain("\"v1\"");
        Json.Text((await _h.Versions.GetObjectAtVersionAsync(Location(1), 2, Ct)).ShouldBeSuccess()).ShouldContain("\"v1\"", Case.Sensitive, "unchanged by version 2");
        Json.Text((await _h.Versions.GetObjectAtVersionAsync(Location(1), 3, Ct)).ShouldBeSuccess()).ShouldContain("\"v3\"");
        (await _h.Versions.GetObjectAtVersionAsync(Location(2), 1, Ct)).ShouldFailWith(ConfigurationErrors.VersionNotFound); // it did not exist yet
        (await _h.Versions.GetObjectAtVersionAsync(Location(1), 9, Ct)).ShouldFailWith(ConfigurationErrors.VersionNotFound);

        var page = await _h.Versions.ListAsync(new VersionQuery(ObjectId: Id(1)), new Kernel.Paging.PageRequest(1), Ct);
        page.Items.ShouldHaveSingleItem().Version.ShouldBe(3);
        page.NextCursor.ShouldNotBeNull();
        (await _h.Versions.ListAsync(new VersionQuery(ObjectId: Id(1)), new Kernel.Paging.PageRequest(5, page.NextCursor), Ct)).Items.Single().Version.ShouldBe(1);
        (await _h.Versions.GetAsync(2, Ct)).ShouldBeSuccess().Entries.ShouldHaveSingleItem().Ref.ShouldBe(Location(2));
    }

    [Fact]
    public void CFG_U_044_Diff_compares_arrays_by_id_when_items_have_one()
    {
        var before = Doc("""{"rules":[{"id":"a","level":1},{"id":"b","level":2}],"tags":["x","y"],"name":"n"}""");
        var after = Doc("""{"rules":[{"id":"b","level":3},{"id":"c","level":1}],"tags":["x","z"],"name":"n"}""");

        var changes = JsonDiff.Diff(before, after);

        changes.Select(c => c.Path).Order().ShouldBe(["/rules/a", "/rules/b/level", "/rules/c", "/tags/1"]);
        var removed = changes.Single(c => c.Path == "/rules/a");
        removed.After.ShouldBeNull();
        removed.Before!.Value.GetProperty("level").GetInt32().ShouldBe(1);
        changes.Single(c => c.Path == "/rules/c").Before.ShouldBeNull();
        changes.Single(c => c.Path == "/tags/1").After!.Value.GetString().ShouldBe("z");
        JsonDiff.Diff(before, before).ShouldBeEmpty();
        JsonDiff.Diff(Doc("""{"a~b/c":1}"""), Doc("""{"a~b/c":2}""")).Single().Path.ShouldBe("/a~0b~1c");
    }

    [Fact]
    public void CFG_U_045_Three_way_merge_auto_merges_non_conflicting_changes()
    {
        var @base = Doc("""{"name":"Lobby","kind":"zone","timeZone":"UTC","meta":{"a":1,"b":1}}""");
        var mine = Doc("""{"name":"Lobby A","kind":"zone","timeZone":"UTC","meta":{"a":2,"b":1}}""");
        var theirs = Doc("""{"name":"Lobby","kind":"room","meta":{"a":1,"b":3}}""");

        var merge = ThreeWayMerge.Merge(@base, mine, theirs);

        merge.Conflicts.ShouldBeEmpty();
        var merged = merge.Merged;
        merged.GetProperty("name").GetString().ShouldBe("Lobby A");
        merged.GetProperty("kind").GetString().ShouldBe("room");
        merged.TryGetProperty("timeZone", out _).ShouldBeFalse("removed on their side, untouched on mine");
        merged.GetProperty("meta").GetProperty("a").GetInt32().ShouldBe(2);
        merged.GetProperty("meta").GetProperty("b").GetInt32().ShouldBe(3);
    }

    [Fact]
    public void CFG_U_046_Three_way_merge_reports_conflicting_paths()
    {
        var @base = Doc("""{"name":"Lobby","kind":"zone","tags":["a"]}""");
        var mine = Doc("""{"name":"Lobby A","kind":"zone","tags":["a","b"]}""");
        var theirs = Doc("""{"name":"Lobby B","kind":"zone","tags":["c"]}""");

        var merge = ThreeWayMerge.Merge(@base, mine, theirs);

        merge.Conflicts.Order().ShouldBe(["/name", "/tags"]);
        merge.Merged.GetProperty("name").GetString().ShouldBe("Lobby A", "conflicts keep mine until resolved");
        ThreeWayMerge.Merge(null, mine, theirs).Conflicts.ShouldContain("/name", "without a base every difference conflicts");
    }

    [Fact]
    public async Task CFG_U_047_Rebase_merges_with_the_live_document_and_updates_the_base_version()
    {
        _h.LiveLocation(1, "Lobby");
        await PublishAsync((LocationType, 1, EntryOperation.Update, LocationJson("Lobby"), 1)); // version 2 of the object, base document known
        var mine = await _h.DraftAsync((LocationType, 1, EntryOperation.Update, """{"name":{"default":"Lobby A"},"kind":"zone"}""", 2));
        await PublishAsync((LocationType, 1, EntryOperation.Update, """{"name":{"default":"Lobby"},"kind":"room"}""", 2)); // someone else: kind

        (await _h.PublishAsync(mine)).ShouldFailWith(ConfigurationErrors.PublishConflict);
        mine = await _h.ReloadAsync(mine);
        var entry = mine.Entries.Single();

        var rebased = (await _h.Publisher.RebaseEntryAsync(mine.Id, Alice, mine.Version, entry.EntryId, null, Ct)).ShouldBeSuccess();

        rebased.Conflicts.ShouldBeEmpty();
        rebased.LiveVersion.ShouldBe(3);
        var updated = rebased.Draft.Entries.Single();
        updated.BaseVersion.ShouldBe(3);
        updated.Content!.Value.GetProperty("name").GetProperty("default").GetString().ShouldBe("Lobby A");
        updated.Content.Value.GetProperty("kind").GetString().ShouldBe("room");
        (await _h.PublishAsync(rebased.Draft)).ShouldBeSuccess();

        // A conflict is reported without changing the entry; the resolved document is then taken.
        var second = await _h.DraftAsync((LocationType, 1, EntryOperation.Update, """{"name":{"default":"Mine"},"kind":"room"}""", 4));
        await PublishAsync((LocationType, 1, EntryOperation.Update, """{"name":{"default":"Theirs"},"kind":"room"}""", 4));
        var conflict = (await _h.Publisher.RebaseEntryAsync(second.Id, Alice, second.Version, second.Entries[0].EntryId, null, Ct)).ShouldBeSuccess();
        conflict.Conflicts.ShouldBe(["/name/default"]);
        conflict.LiveVersion.ShouldBeNull();
        conflict.Draft.Entries[0].BaseVersion.ShouldBe(4);
        // The three documents the conflict resolver shows (UIF §5.6).
        conflict.Base!.Value.GetProperty("name").GetProperty("default").GetString().ShouldBe("Lobby A");
        conflict.Live!.Value.GetProperty("name").GetProperty("default").GetString().ShouldBe("Theirs");
        conflict.Mine!.Value.GetProperty("name").GetProperty("default").GetString().ShouldBe("Mine");
        var resolved = (await _h.Publisher.RebaseEntryAsync(second.Id, Alice, second.Version, second.Entries[0].EntryId,
            Doc("""{"name":{"default":"Theirs"},"kind":"room"}"""), Ct)).ShouldBeSuccess();
        resolved.Draft.Entries[0].BaseVersion.ShouldBe(5);
    }

    [Fact]
    public async Task CFG_U_137_The_base_of_an_object_never_published_before_is_what_the_first_publish_replaced()
    {
        _h.LiveLocation(1, "Lobby"); // imported, not published: no version holds its document
        var mine = await _h.DraftAsync((LocationType, 1, EntryOperation.Update, """{"name":{"default":"Lobby A"},"kind":"zone"}""", 1));
        await PublishAsync((LocationType, 1, EntryOperation.Update, """{"name":{"default":"Lobby"},"kind":"room"}""", 1)); // someone else: kind

        var rebased = (await _h.Publisher.RebaseEntryAsync(mine.Id, Alice, mine.Version, mine.Entries.Single().EntryId, null, Ct)).ShouldBeSuccess();

        rebased.Conflicts.ShouldBeEmpty("each changed another field");
        rebased.Base!.Value.GetProperty("name").GetProperty("default").GetString().ShouldBe("Lobby");
        rebased.Merged.GetProperty("name").GetProperty("default").GetString().ShouldBe("Lobby A");
        rebased.Merged.GetProperty("kind").GetString().ShouldBe("room");
        rebased.LiveVersion.ShouldBe(2);
    }

    [Fact]
    public async Task CFG_U_048_An_entry_whose_base_is_outdated_gets_a_warning()
    {
        _h.LiveLocation(1, "Lobby", version: 3);

        var draft = await _h.DraftAsync((LocationType, 1, EntryOperation.Update, LocationJson("Lobby A"), 2));

        var warning = draft.Problems.Single(p => p.Code == ConfigurationErrors.EntryOutdated);
        warning.Severity.ShouldBe(ProblemSeverity.Warning);
        warning.Args["baseVersion"].ShouldBe(2L);
        warning.Args["liveVersion"].ShouldBe(3L);
    }

    [Fact]
    public async Task CFG_U_049_Every_publish_is_audited()
    {
        await PublishAsync((LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null));
        await PublishAsync((LocationType, 2, EntryOperation.Create, LocationJson("Wing"), null), (LocationType, 3, EntryOperation.Create, LocationJson("Hall"), null));

        _h.Audit.Records.Select(r => r.Version.Version).ShouldBe([1L, 2L]);
        _h.Audit.Records[1].Entries.Select(e => e.Ref).ShouldBe([Location(2), Location(3)], ignoreOrder: true);
        _h.Audit.Records[1].Version.Author.ShouldBe(Alice);

        // A refused publish is not audited.
        var refused = await _h.DraftAsync((LocationType, 4, EntryOperation.Create, LocationJson("X"), null));
        _h.Appliers["Registry"].RefuseWith = "registry.invariant";
        (await _h.PublishAsync(refused)).ShouldFailWith("registry.invariant");
        _h.Audit.Records.Count.ShouldBe(2);
        _h.Audit.Steps.ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_103_The_audit_says_who_asked_for_a_publish_and_who_approved_or_rejected_it()
    {
        using var h = new PublishHarness(new ConfigurationSettings { ApprovalRequiredFor = [LocationType] });
        var at = h.Time.GetUtcNow();
        var asked = new ApprovalInfo(Alice, at);

        // Rejected, asked again, approved for later, and published at that time: the approver is still known then.
        var draft = await h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null));
        (await h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, "please", null, Ct)).ShouldBeSuccess();
        (await h.Publisher.RejectAsync(draft.Id, Bob, "wrong floor", Ct)).ShouldBeSuccess();
        draft = await h.ReloadAsync(draft);
        (await h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, "again", at.AddHours(1), Ct)).ShouldBeSuccess();
        h.Time.Advance(TimeSpan.FromMinutes(5));
        (await h.Publisher.ApproveAsync(draft.Id, Bob, Ct)).ShouldBeSuccess().Status.ShouldBe(DraftStatus.Scheduled);
        var again = asked with { Comment = "again" };
        var approved = again with { ApprovedBy = Bob, ApprovedAt = at.AddMinutes(5) };
        h.Audit.Steps.ShouldBe([
            (ConfigAuditStep.ApprovalRequested, Alice, "please", asked with { Comment = "please" }), (ConfigAuditStep.Rejected, Bob, "wrong floor", asked with { Comment = "please" }),
            (ConfigAuditStep.ApprovalRequested, Alice, "again", again), (ConfigAuditStep.Approved, Bob, null, approved),
        ]);
        h.Audit.Records.ShouldBeEmpty();
        h.Time.Advance(TimeSpan.FromHours(1));
        await h.Scheduler.FireAsync(h.Scheduler.Pending.Single().Key);
        h.Audit.Records.Select(r => (r.Version.Author, r.Approval)).ShouldBe([(Alice, approved)]);

        // Nobody else's refusal is a step.
        draft = await h.DraftAsync((LocationType, 2, EntryOperation.Create, LocationJson("Wing"), null));
        (await h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, null, null, Ct)).ShouldBeSuccess();
        (await h.Publisher.ApproveAsync(draft.Id, Alice, Ct)).ShouldFailWith(ConfigurationErrors.ApprovalSelfForbidden);
        h.Audit.Steps.Count.ShouldBe(5);

        // A quick edit that waits for approval.
        var quick = new ConfigHarness(new ConfigurationSettings { ApprovalRequiredFor = [LocationType] });
        await quick.Quick.ApplyAsync([new EntryRequest(Location(1), EntryOperation.Create, null, System.Text.Json.JsonDocument.Parse(LocationJson("Lobby")).RootElement)], Alice, "quick", Ct);
        quick.Audit.Steps.Select(s => (s.Step, s.Actor, s.Reason)).ShouldBe([(ConfigAuditStep.ApprovalRequested, Alice, "quick")]);
    }

    [Fact]
    public async Task CFG_U_104_A_committed_publish_is_audited_whatever_happens_next()
    {
        // The caller leaves while the modules take over their changes, and WP_CFG is down.
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _h.Sink.Fail = true;
        _h.Appliers["Registry"].OnComplete = caller.Cancel;
        var draft = await _h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null));

        (await _h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, null, null, caller.Token)).ShouldBeSuccess();

        caller.IsCancellationRequested.ShouldBeTrue();
        _h.Audit.Records.ShouldHaveSingleItem();
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published);
    }

    [Fact]
    public async Task CFG_U_119_A_publish_starts_again_when_the_same_module_was_written_elsewhere_meanwhile()
    {
        // Another node changes the location while this publish writes: the second check sees it.
        _h.LiveLocation(1, "Lobby");
        var draft = await _h.DraftAsync((LocationType, 1, EntryOperation.Update, LocationJson("Main lobby"), 1));
        _h.Revisions.Elsewhere = times =>
        {
            if (times == 1)
            {
                _h.LiveLocation(1, "Reception", version: 2);
            }

            return times == 1;
        };

        (await _h.PublishAsync(draft)).ShouldFailWith(ConfigurationErrors.PublishConflict);

        _h.Revisions.CaughtUp.ShouldBe(2);
        _h.Store.Commits.ShouldBe(0);
        _h.Appliers["Registry"].Aborted.ShouldBe(1);
        _h.Live(Location(1)).GetProperty("name").GetProperty("default").GetString().ShouldBe("Reception", "the change of the other node is not lost");
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Open);
        _h.Revisions.Held.ShouldBe(0);
    }

    [Fact]
    public async Task CFG_U_120_A_change_elsewhere_that_does_not_concern_the_draft_only_costs_a_second_check()
    {
        var draft = await _h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null));
        _h.Revisions.Elsewhere = times => times == 1;

        (await _h.PublishAsync(draft)).ShouldBeSuccess();

        (_h.Revisions.CaughtUp, _h.Store.Commits, _h.Appliers["Registry"].Completed).ShouldBe((2, 1, 1));
        (_h.Store.Restarts, _h.Store.Rollbacks).ShouldBe((1, 0), "a new transaction, but the publish lock was never given back");
        _h.Revisions.Forced.ShouldBe(["Registry"]);
        _h.Audit.Records.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task CFG_U_121_A_publish_gives_up_after_three_checks()
    {
        var draft = await _h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null));
        _h.Revisions.Elsewhere = _ => true;

        (await _h.PublishAsync(draft)).ShouldFailWith(ConfigurationErrors.PublishConflict);

        (_h.Revisions.CaughtUp, _h.Store.Commits, _h.Store.Restarts).ShouldBe((3, 0, 2));
        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Open);
    }

    [Fact]
    public async Task CFG_U_122_Nothing_is_published_on_a_node_that_cannot_read_what_another_one_changed()
    {
        var draft = await _h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null));
        _h.Revisions.Unread = "Registry";

        (await _h.PublishAsync(draft)).ShouldFailWith("storage.unavailable");
        _h.Calls.ShouldBeEmpty();
        var open = await _h.ReloadAsync(draft);
        (open.Status, open.Problems.Single().Code).ShouldBe((DraftStatus.Open, "storage.unavailable"));

        _h.Revisions.Unread = null;
        (await _h.PublishAsync(await _h.ReloadAsync(draft))).ShouldBeSuccess();
    }

    [Fact]
    public async Task CFG_U_123_A_refusal_by_a_module_is_checked_again_only_when_another_node_wrote()
    {
        var draft = await _h.DraftAsync((LocationType, 1, EntryOperation.Create, LocationJson("Lobby"), null));
        _h.Appliers["Registry"].RefuseWith = "registry.refused";
        (await _h.PublishAsync(draft)).ShouldFailWith("registry.refused");
        _h.Revisions.CaughtUp.ShouldBe(1);

        // Refused for what this node did not know yet.
        draft = await _h.DraftAsync((LocationType, 2, EntryOperation.Create, LocationJson("Wing"), null));
        _h.Appliers["Registry"].RefuseWith = "registry.refused";
        _h.Revisions.Elsewhere = times => times == 2;
        (await _h.PublishAsync(draft)).ShouldBeSuccess();
        _h.Revisions.CaughtUp.ShouldBe(3);
    }

    /// <summary>A draft with these entries, published at once.</summary>
    private async Task PublishAsync(params (string Type, long N, EntryOperation Op, string? Json, long? Base)[] entries)
    {
        var draft = await _h.DraftAsync(entries);
        (await _h.PublishAsync(draft)).ShouldBeSuccess();
    }
}
