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
    public async Task CFG_U_130_A_publish_that_deletes_a_custom_field_says_how_many_devices_lost_their_value()
    {
        var sink = new Sink();
        var field = new ConfigObjectRef("registry.customField", Guid.CreateVersion7());
        var version = new ConfigVersion(8, _at, UserId.New(), null, DraftId.New(), new Dictionary<string, int>());

        await new ConfigAuditTrail(sink).PublishedAsync(version, null, null, [new AppliedEntry(field, EntryOperation.Delete, 0, null, null) { ValuesDeleted = 12 }], Ct);

        sink.Records.Single().Details!.Value.GetProperty("customFieldValuesDeleted").GetProperty(field.Id.ToString("D")).GetInt32().ShouldBe(12);
    }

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

        await trail.PublishedAsync(version, approval, null, entries, Ct);

        // One record has the first of them, a second one the rest.
        var record = sink.Records[0];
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
        sink.Records.Count.ShouldBe(2);
        sink.Records.RemoveAt(1);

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

    [Theory]
    [InlineData(1_000, 1)]
    [InlineData(10_000, 10)]
    public async Task CFG_U_163_The_trail_names_every_object_however_many_there_are(int count, int parts)
    {
        var sink = new Sink();
        var trail = new ConfigAuditTrail(sink);
        UserId alice = UserId.New();
        var version = new ConfigVersion(7, _at, alice, "all of them", DraftId.New(), new Dictionary<string, int>());
        List<ConfigObjectRef> objects = [.. Enumerable.Range(1, count).Select(n => Location(n))];

        await trail.PublishedAsync(version, null, new DraftRollback(3, Restore: false),
            [.. objects.Select(o => new AppliedEntry(o, EntryOperation.Delete, 0, null, null) { ValuesDeleted = 1 })], Ct);
        await trail.ImportedAsync(version.Draft, alice, "csv", objects, null, Ct);
        await trail.ExportedAsync(alice, "csv", objects, Ct);
        await trail.ChangedDirectlyAsync(alice, objects, "works", Ct);

        // The count of each deleted custom field is in the record that names it: all in one would be more than the trail keeps (64 kB).
        var published = sink.Records.Where(r => r.Action.Value == "config.published").ToList();
        published.SelectMany(r => r.Details!.Value.GetProperty("customFieldValuesDeleted").EnumerateObject().Select(p => p.Name)).ShouldBe(objects.Select(o => o.Id.ToString("D")));
        sink.Records.ShouldAllBe(r => r.Details!.Value.GetRawText().Length < 64 * 1024);

        var actions = sink.Records.GroupBy(r => r.Action.Value).ToList();
        actions.Select(a => a.Key).ShouldBe(["config.published", "config.rolledBack", "config.imported", "config.exported", "config.changedDirectly"]);
        foreach (var records in actions)
        {
            records.Count().ShouldBe(parts);
            records.ShouldAllBe(r => r.Objects.Count <= ConfigAuditTrail.MaxObjects);
            records.SelectMany(r => r.Objects).Select(o => o.Id!.Value).ShouldBe(objects.Select(o => o.Id));
            records.Select(r => (r.Actor.Id, r.Reason, r.CorrelationId)).Distinct().Count().ShouldBe(1);
            records.ShouldAllBe(r => r.Details!.Value.GetProperty("objectCount").GetInt32() == count);
            records.Where(r => parts > 1).Select(r => (r.Details!.Value.GetProperty("part").GetInt32(), r.Details!.Value.GetProperty("parts").GetInt32()))
                .ShouldBe(Enumerable.Range(1, parts).Where(_ => parts > 1).Select(p => (p, parts)));
        }
    }

    [Fact]
    public async Task CFG_U_108_A_rollback_a_broken_lock_an_import_and_an_export_have_records_of_their_own()
    {
        var sink = new Sink();
        var trail = new ConfigAuditTrail(sink);
        UserId alice = UserId.New(), bob = UserId.New();
        var version = new ConfigVersion(7, _at, alice, "back", DraftId.New(), new Dictionary<string, int>());
        await trail.PublishedAsync(version, null, new DraftRollback(3, Restore: false), [], Ct);
        await trail.PublishedAsync(version, null, new DraftRollback(4, Restore: true), [], Ct);
        sink.Records.Select(r => r.Action.Value).ShouldBe(["config.published", "config.rolledBack", "config.published", "config.rolledBack"]);
        sink.Records[0].Details!.Value.TryGetProperty("undoneVersion", out _).ShouldBeFalse();
        sink.Records[1].Details!.Value.GetProperty("undoneVersion").GetInt64().ShouldBe(3);
        sink.Records[3].Details!.Value.GetProperty("restoredVersion").GetInt64().ShouldBe(4);
        sink.Records.ShouldAllBe(r => r.CorrelationId == version.Draft.Value && r.Actor.Id == alice.Value);

        sink.Records.Clear();
        await trail.LockBrokenAsync(new SoftLock(Guid.NewGuid(), Location(1), bob, _at, _at.AddMinutes(5)), alice, "urgent", Ct);
        await trail.ImportedAsync(version.Draft, alice, "csv", [Location(1), Location(2)], null, Ct);
        await trail.ExportedAsync(alice, "bundle", [Location(1)], Ct);
        await trail.ChangedDirectlyAsync(alice, [Location(1), Location(2)], "works", Ct);
        sink.Records.Select(r => (r.Action.Value, r.Reason, r.CorrelationId, r.Objects.Count)).ShouldBe(
            [("config.lockBroken", "urgent", null, 1), ("config.imported", null, version.Draft.Value, 2), ("config.exported", null, null, 1), ("config.changedDirectly", "works", null, 2)]);
        sink.Records[0].Details!.Value.GetProperty("heldBy").GetGuid().ShouldBe(bob.Value);
        sink.Records[1].Details!.Value.GetProperty("types").GetProperty(Location(1).Type).GetInt32().ShouldBe(2);
        sink.Records[2].Details!.Value.GetProperty("format").GetString().ShouldBe("bundle");
        sink.Records.ShouldAllBe(r => AuditAction.IsValid(r.Action.Value) && r.Severity == AuditSeverity.Sensitive);
        sink.Records[1].Details!.Value.TryGetProperty("filesStored", out _).ShouldBeFalse();

        await trail.ImportedAsync(version.Draft, alice, "bundle", [Location(1)], new ImportedFiles(2, 3), Ct);
        var files = sink.Records[^1].Details!.Value;
        (files.GetProperty("filesStored").GetInt32(), files.GetProperty("filesReused").GetInt32()).ShouldBe((2, 3));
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
