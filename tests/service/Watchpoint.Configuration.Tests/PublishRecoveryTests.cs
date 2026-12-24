using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Publish;
using Watchpoint.Kernel.Testing;
using Xunit;
using static Watchpoint.Configuration.Tests.ConfigHarness;
using static Watchpoint.Configuration.Tests.PublishHarness;

namespace Watchpoint.Configuration.Tests;

/// <summary>Publishes whose node stopped in between (spec CFG §7.1, #555).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class PublishRecoveryTests : IDisposable
{
    private const string LocationType = "registry.location";

    private readonly PublishHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task CFG_U_114_A_draft_left_Publishing_without_a_version_is_open_again_or_tried_again_at_once_when_it_was_scheduled()
    {
        var byHand = await LeftAsync(await DraftAsync(1), null, null);
        var scheduled = await LeftAsync(await DraftAsync(2), _h.Time.GetUtcNow(), new ApprovalInfo(Alice, _h.Time.GetUtcNow()) { ApprovedBy = Bob, Comment = "at night" });

        await _h.Recovery.RunAsync(Ct);

        var open = await _h.ReloadAsync(byHand);
        open.Status.ShouldBe(DraftStatus.Open);
        open.Problems.Select(p => (p.Severity, p.Code)).ShouldBe([(ProblemSeverity.Warning, ConfigurationErrors.PublishInterrupted)]);
        (await _h.ReloadAsync(scheduled)).Status.ShouldBe(DraftStatus.Published);
        var version = _h.Store.Versions.ShouldHaveSingleItem().Version;
        (version.Draft, version.Author, version.Comment).ShouldBe((scheduled.Id, Alice, "at night"));
        _h.Audit.Records.ShouldHaveSingleItem().Approval!.ApprovedBy.ShouldBe(Bob);

        // The draft that is open again can be published, and nothing is left to do.
        (await _h.Publisher.PublishDraftAsync(open.Id, Alice, open.Version, null, null, Ct)).ShouldBeSuccess();
        await _h.Recovery.RunAsync(Ct);
        _h.Store.Versions.Count.ShouldBe(2);
    }

    [Fact]
    public async Task CFG_U_115_A_scheduled_publish_is_tried_again_with_all_its_checks_and_its_author_sees_a_refusal()
    {
        var withdrawn = await LeftAsync(await DraftAsync(1), _h.Time.GetUtcNow(), new ApprovalInfo(Alice, _h.Time.GetUtcNow()));
        _h.Config.Authorizer.Denied.Add((Alice, "config.publish"));
        await _h.Recovery.RunAsync(Ct);
        var open = await _h.ReloadAsync(withdrawn);
        (open.Status, open.Problems.Single().Code, open.Problems.Single().Args["permission"]).ShouldBe((DraftStatus.Open, "common.forbidden", "config.publish"));

        _h.Config.Authorizer.Denied.Clear();
        var invalid = await LeftAsync(await _h.DraftAsync((LocationType, 2, EntryOperation.Create, LocationJson("Room", 99), null)), _h.Time.GetUtcNow(), new ApprovalInfo(Alice, _h.Time.GetUtcNow()));
        await _h.Recovery.RunAsync(Ct);
        open = await _h.ReloadAsync(invalid);
        (open.Status, open.Problems.Single().Code).ShouldBe((DraftStatus.Open, "config.reference.missing"));
        _h.Store.Versions.ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_116_What_follows_the_commit_is_made_up_for()
    {
        // Published by a node that stopped right after the commit: this one knows nothing of it.
        var draft = await DraftAsync(1);
        (await _h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, "go", null, Ct)).ShouldBeSuccess();
        var left = await _h.ReloadAsync(draft);
        (await _h.Config.Repository.TryReplaceAsync(left with { Status = DraftStatus.Publishing, Version = left.Version + 1 }, left.Version, null, Ct)).ShouldBeTrue();
        _h.Audit.Records.Clear();
        _h.Sink.Records.Clear();

        await _h.Recovery.RunAsync(Ct);
        await _h.Recovery.RunAsync(Ct);

        (await _h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.Published);
        _h.Appliers["Registry"].Reloaded.ShouldHaveSingleItem().ShouldBe([Location(1)]);
        _h.Audit.Records.ShouldHaveSingleItem().Version.Version.ShouldBe(1);
        _h.Sink.Records.ShouldHaveSingleItem().Body.Version.ShouldBe(1);
        _h.Store.Versions.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CFG_U_117_A_draft_is_Publishing_only_under_the_lock_and_the_lock_keeps_the_recovery_away()
    {
        var left = await LeftAsync(await DraftAsync(1), null, null);
        var next = await DraftAsync(2);
        Task<Watchpoint.Kernel.Results.Result<PublishOutcome>> waiting;
        await using (await _h.Store.BeginAsync(Ct))
        {
            await _h.Recovery.RunAsync(Ct);
            (await _h.ReloadAsync(left)).Status.ShouldBe(DraftStatus.Publishing, "somebody holds the lock");
            waiting = _h.Publisher.PublishDraftAsync(next.Id, Alice, next.Version, null, null, Ct);
            (await _h.ReloadAsync(next)).Status.ShouldBe(DraftStatus.Open, "it waits for the lock");
        }

        (await waiting).ShouldBeSuccess().Status.ShouldBe(DraftStatus.Published);
        await _h.Recovery.RunAsync(Ct);
        (await _h.ReloadAsync(left)).Status.ShouldBe(DraftStatus.Open);
    }

    [Fact]
    public async Task CFG_U_118_The_recovery_runs_when_the_node_is_ready_and_then_every_minute()
    {
        using var service = new PublishRecoveryService(_h.Recovery, _h.Time, NullLogger<PublishRecoveryService>.Instance);
        await service.StartAsync(Ct);
        var first = await LeftAsync(await DraftAsync(1), null, null);
        service.Start();
        await OpenAsync(first);

        var second = await LeftAsync(await DraftAsync(2), null, null);
        (await _h.ReloadAsync(second)).Status.ShouldBe(DraftStatus.Publishing);
        await Watchpoint.Testing.Async.Eventually.UntilAsync(async () =>
        {
            _h.Time.Advance(PublishRecoveryService.Interval);
            return (await _h.ReloadAsync(second)).Status == DraftStatus.Open;
        }, because: "the next round", ct: Ct);
        await service.StopAsync(Ct);
    }

    private Task OpenAsync(Draft draft) =>
        Watchpoint.Testing.Async.Eventually.UntilAsync(async () => (await _h.ReloadAsync(draft)).Status == DraftStatus.Open, because: "the first round", ct: Ct);

    private Task<Draft> DraftAsync(long n) => _h.DraftAsync((LocationType, n, EntryOperation.Create, LocationJson("Room " + n), null));

    /// <summary>The draft as a node leaves it that stops while it publishes.</summary>
    private async Task<Draft> LeftAsync(Draft draft, DateTimeOffset? publishAt, ApprovalInfo? approval)
    {
        var left = draft with { Status = DraftStatus.Publishing, PublishAt = publishAt, Approval = approval, Version = draft.Version + 1 };
        (await _h.Config.Repository.TryReplaceAsync(left, draft.Version, null, Ct)).ShouldBeTrue();
        return left;
    }
}
