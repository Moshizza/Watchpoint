using System.Diagnostics.CodeAnalysis;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.State.Tests.Support;
using Xunit;

namespace Watchpoint.State.Tests;

/// <summary>Personal data leaves the live state after the limit of the site and on request (spec STA §6.7, #986).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "U")]
[Trait("spec", "STA")]
public sealed class PersonalStatesTests
{
    private static readonly TimeSpan _limit = TimeSpan.FromDays(90);
    private readonly StateFixture _f = new();
    private readonly Device _door = TestEntities.Door();

    public PersonalStatesTests()
    {
        _f.Types.Add(TestTypes.DoorWithAccess());
        _f.Registry.CreateDevice(_door);
        _f.Limit.Limit = _limit;
    }

    private int Partition => Partitioning.Of(_door.Id);

    private DateTimeOffset Now => _f.Time.GetUtcNow();

    [Fact]
    public void STA_U_108_Personal_data_past_the_limit_is_cleared_by_a_record()
    {
        Report("h-1", source: Now - TimeSpan.FromDays(1));
        Look().ShouldBeEmpty();

        _f.Time.Advance(_limit - TimeSpan.FromDays(1) - TimeSpan.FromMinutes(1));
        Look().ShouldBeEmpty("a minute is left");
        _f.Time.Advance(TimeSpan.FromMinutes(1));
        Look().ShouldBeEmpty("it looks once an hour");
        var before = State();
        var sequence = _f.Ring.LastSequence;
        _f.Time.Advance(TimeSpan.FromMinutes(59));

        var record = Look().ShouldHaveSingleItem();
        record.Envelope.Kind.ShouldBe(RecordKinds.PropertyCleared);
        record.Envelope.Dev.ShouldBe(_door.Id);
        record.Envelope.Body.GetRawText().ShouldNotContain("Ann");
        record.Envelope.Body.GetRawText().ShouldNotContain("h-1");

        var after = State();
        after.Value.ShouldBe(TestTypes.ClearedAccess);
        after.ClearedUpTo.ShouldBe(Now - _limit);
        (after.SourceTime, after.ReceivedTime, after.LastSeen, after.Quality).ShouldBe((before.SourceTime, before.ReceivedTime, before.LastSeen, before.Quality));
        _f.Ring.LastSequence.ShouldBeGreaterThan(sequence, "open screens get the change");

        _f.Time.Advance(TimeSpan.FromHours(1));
        Look().ShouldBeEmpty("nothing is left to clear");
    }

    [Fact]
    public void STA_U_109_Without_a_source_time_the_time_of_receipt_counts_and_a_shorter_limit_holds_at_once()
    {
        Report("h-1", source: null);
        Look().ShouldBeEmpty();
        _f.Time.Advance(TimeSpan.FromDays(40));
        Look().ShouldBeEmpty();

        _f.Limit.Limit = TimeSpan.FromDays(30);
        Look().ShouldHaveSingleItem();
        State().Value.ShouldBe(TestTypes.ClearedAccess);
    }

    [Fact]
    public void STA_U_110_An_unknown_limit_clears_nothing_and_is_asked_again_at_the_next_tick()
    {
        Report("h-1", source: Now - _limit - TimeSpan.FromDays(1));
        _f.Limit.Limit = null;
        Look().ShouldBeEmpty();

        _f.Limit.Limit = _limit;
        Look().ShouldHaveSingleItem();
    }

    [Fact]
    public void STA_U_111_An_erase_clears_only_what_refers_to_the_person()
    {
        var other = TestEntities.Door(id: DeviceIn(Partition));
        _f.Registry.CreateDevice(other);
        Report("h-1", source: Now + TimeSpan.FromMinutes(1));
        _f.Apply(_f.Records.Property(other.Id, null, TestTypes.LastAccess, TestTypes.Access("Ann Example", "h-2"), source: Now));
        _f.Apply(_f.Records.Property(_door.Id, null, TestTypes.Position, WpValue.Enum("open")));

        _f.Append(_f.Personal.OfPerson(Partition, Now, "h-3")).ShouldBeEmpty();
        var record = _f.Append(_f.Personal.OfPerson(Partition, Now, "h-1")).ShouldHaveSingleItem();

        record.Envelope.Body.GetRawText().ShouldNotContain("h-1");
        State().Value.ShouldBe(TestTypes.ClearedAccess);
        State().ClearedUpTo.ShouldBe(Now + TimeSpan.FromMinutes(1), "the clock of the source runs ahead: the value itself does not come back either");
        _f.Store.Get(other.Id.Value).Value.Properties[TestTypes.LastAccess].Value.ShouldBe(TestTypes.Access("Ann Example", "h-2"));
        _f.Store.Get(_door.Id.Value).Value.Properties[TestTypes.Position].Value.ShouldBe(WpValue.Enum("open"));
        _f.Append(_f.Personal.OfPerson(Partition, Now, "h-1")).ShouldBeEmpty("a repeat finds nothing");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task STA_U_112_What_was_cleared_stays_cleared_after_a_restart(bool snapshot)
    {
        Report("h-1", source: Now);
        if (snapshot)
        {
            // The stored state has the name; the log has the clearing. And once more with the clearing stored.
            (await _f.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();
        }

        _f.Append(_f.Personal.OfPerson(Partition, Now, "h-1")).ShouldHaveSingleItem();
        var upTo = State().ClearedUpTo;

        var next = _f.Restart();
        var sink = new RecoveryTests.RecordingSink();
        await next.RecoverAsync(sink);
        ShouldBeCleared(next, sink, upTo);

        (await next.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();
        var last = next.Restart();
        last.Log.Clear();
        sink = new RecoveryTests.RecordingSink();
        await last.RecoverAsync(sink);
        ShouldBeCleared(last, sink, upTo);
    }

    [Fact]
    public void STA_U_113_A_newer_value_has_its_person_and_what_was_cleared_before_stays_known()
    {
        Report("h-1", source: Now);
        _f.Append(_f.Personal.OfPerson(Partition, Now, "h-1"));
        var upTo = State().ClearedUpTo.ShouldNotBeNull();
        _f.Time.Advance(TimeSpan.FromMinutes(1));

        Report("h-2", source: Now);

        State().Value.ShouldBe(TestTypes.Access("Ann Example", "h-2"));
        State().ClearedUpTo.ShouldBe(upTo);
    }

    [Fact]
    public async Task STA_U_116_A_later_clearing_up_to_an_earlier_time_takes_nothing_back()
    {
        // The person is erased; later more of the same value counts as personal, and the limit clears it up to a time long before the erase.
        Report("h-1", source: Now);
        _f.Append(_f.Personal.OfPerson(Partition, Now, "h-1")).ShouldHaveSingleItem();
        var erased = State().ClearedUpTo.ShouldNotBeNull();
        (await _f.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();

        _f.Append([new LogEnvelope(
            Guid.CreateVersion7(), RecordKinds.PropertyCleared, Now, null, Partition, _door.Id, null, RecordOrigin.System, RecordCorrelation.None,
            _f.RecordTypes.SerializeBody(RecordKinds.PropertyCleared, new PropertyClearedBody(TestTypes.LastAccess.Value, Now - _limit, TestTypes.ClearedAccess)))]);
        State().ClearedUpTo.ShouldBe(erased);

        // The record is read again after a restart.
        var next = _f.Restart();
        var sink = new RecoveryTests.RecordingSink();
        await next.RecoverAsync(sink);
        ShouldBeCleared(next, sink, erased);
    }

    [Fact]
    public async Task STA_U_115_An_erase_that_one_partition_does_not_take_is_not_done_and_can_be_repeated()
    {
        var operations = new Operations { NotTaken = 7 };
        var privacy = new StatePrivacy(operations);

        (await Should.ThrowAsync<PipelineException>(() => privacy.EraseSubjectAsync("h-1", CancellationToken.None))).Error.Code.Value.ShouldBe("pipeline.operation.not_taken");
        operations.Asked.Count.ShouldBe(Partitioning.PartitionCount, "the others are cleared already");

        operations.NotTaken = null;
        (await privacy.EraseSubjectAsync("h-1", CancellationToken.None)).ShouldBe(Partitioning.PartitionCount);
    }

    private sealed class Operations : IPartitionOperations
    {
        public int? NotTaken { get; set; }

        public HashSet<int> Asked { get; } = [];

        public Task<PartitionOperationResult> InvokeAsync(int partition, string name, Guid id, ReadOnlyMemory<byte> request, CancellationToken ct)
        {
            Asked.Add(partition);
            return partition == NotTaken
                ? Task.FromException<PartitionOperationResult>(new PipelineException(PipelineErrors.OperationNotTaken()))
                : Task.FromResult(new PartitionOperationResult("1"u8.ToArray(), true));
        }
    }

    private static DeviceId DeviceIn(int partition)
    {
        while (true)
        {
            var id = DeviceId.New();
            if (Partitioning.Of(id) == partition)
            {
                return id;
            }
        }
    }

    private void ShouldBeCleared(StateFixture node, RecoveryTests.RecordingSink sink, DateTimeOffset? upTo)
    {
        var property = node.Store.Get(_door.Id.Value).Value.Properties[TestTypes.LastAccess];
        property.Value.ShouldBe(TestTypes.ClearedAccess);
        property.ClearedUpTo.ShouldBe(upTo);
        sink.Properties.Single(p => p.Path == TestTypes.LastAccess).Value.ShouldBe(TestTypes.ClearedAccess);
        sink.Cleared[(_door.Id.Value, TestTypes.LastAccess)].ShouldBe(upTo, "the change detection knows it too");
    }

    private PropertyState State() => _f.Store.Get(_door.Id.Value).Value.Properties[TestTypes.LastAccess];

    private void Report(string person, DateTimeOffset? source) =>
        _f.Apply(_f.Records.Property(_door.Id, null, TestTypes.LastAccess, TestTypes.Access("Ann Example", person), source: source));

    private IReadOnlyList<LogRecord> Look() => _f.Append(_f.Personal.Due(Partition, Now));
}
