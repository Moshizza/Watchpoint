using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Publish;
using Watchpoint.Kernel.Ids;
using Xunit;
using static Watchpoint.Configuration.Tests.PublishHarness;

namespace Watchpoint.Configuration.Tests;

/// <summary>What the audit trail says about a publish (spec CFG §7.1, AUD §4.1).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class ConfigAuditTrailTests
{
    private const string Hidden = "s3cret-of-the-client";
    private static readonly DateTimeOffset _at = new(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CFG_U_105_The_records_name_people_and_objects_and_never_a_document()
    {
        var sink = new Sink();
        var trail = new ConfigAuditTrail(sink);
        UserId alice = UserId.New(), bob = UserId.New();
        var approval = new ApprovalInfo(alice, _at) { ApprovedBy = bob, ApprovedAt = _at.AddMinutes(5) };
        using var document = System.Text.Json.JsonDocument.Parse($$"""{"name":"{{Hidden}}"}""");
        var entries = Enumerable.Range(1, ConfigAuditTrail.MaxObjects + 1)
            .Select(n => new AppliedEntry(Location(n), EntryOperation.Update, 2, document.RootElement, document.RootElement)).ToList();
        var version = new ConfigVersion(7, _at.AddMinutes(6), alice, "new wing", DraftId.New(), new Dictionary<string, int> { ["registry.location:update"] = entries.Count });

        await trail.PublishedAsync(version, approval, entries, Ct);

        var record = sink.Records.Single();
        (record.Action.Value, record.Outcome, record.Severity, record.Actor.Id, record.Reason).ShouldBe(("config.published", AuditOutcome.Success, AuditSeverity.Sensitive, alice.Value, "new wing"));
        (record.CorrelationId, record.OccurredAt).ShouldBe((version.Draft.Value, version.PublishedAt));
        record.Objects.Count.ShouldBe(ConfigAuditTrail.MaxObjects);
        (record.Objects[0].Type, record.Objects[0].Id).ShouldBe((Location(1).Type, Location(1).Id));
        var details = record.Details!.Value;
        details.GetProperty("version").GetInt64().ShouldBe(7);
        details.GetProperty("objectCount").GetInt32().ShouldBe(entries.Count);
        details.GetProperty("requestedBy").GetGuid().ShouldBe(alice.Value);
        details.GetProperty("approvedBy").GetGuid().ShouldBe(bob.Value);
        details.GetProperty("summary").GetProperty("registry.location:update").GetInt32().ShouldBe(entries.Count);
        details.GetRawText().ShouldNotContain(Hidden);

        var draft = new Draft(version.Draft, Watchpoint.Kernel.Text.LocalizedName.Of(Hidden), alice, [], DraftStatus.AwaitingApproval,
            [new DraftEntry(Guid.NewGuid(), Location(1), EntryOperation.Create, null, document.RootElement, _at)], [], _at, _at, null, new ApprovalInfo(alice, _at), 1);
        foreach (var step in Enum.GetValues<ConfigAuditStep>())
        {
            await trail.ApprovalAsync(step, draft, bob, "why", Ct);
        }

        var steps = sink.Records.Skip(1).ToList();
        steps.Select(s => s.Action.Value).ShouldBe(["config.approvalRequested", "config.approved", "config.rejected"]);
        steps.ShouldAllBe(s => s.Actor.Id == bob.Value && s.Reason == "why" && s.CorrelationId == draft.Id.Value && s.Objects.Count == 1);
        steps.ShouldAllBe(s => s.Details!.Value.GetProperty("requestedBy").GetGuid() == alice.Value && !s.Details!.Value.GetRawText().Contains(Hidden));
        sink.Records.ShouldAllBe(s => AuditAction.IsValid(s.Action.Value));
    }

    private sealed class Sink : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            Records.Add(record);
            return ValueTask.CompletedTask;
        }
    }
}
