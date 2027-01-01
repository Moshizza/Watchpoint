using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Partitions;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>Values whose personal data was cleared, or is past the limit, come in without it (spec PIP §7.2, STA §6.7, #986).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class PersonalValueTests
{
    private static readonly WpValue _cleared = WpValue.Object(JsonSerializer.SerializeToElement(new { result = "granted" }));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PIP_U_167_A_repeated_old_report_brings_nothing_back_and_a_newer_one_has_its_person()
    {
        var subscriber = new RecordingSubscriber("state", 100);
        await using var h = new IngestHarness(null, subscriber);
        await h.StartAsync();
        var at = h.Time.GetUtcNow();
        (await h.IngestAsync(Access(h, "h-1", at))).Accepted.ShouldBe(1);
        await ClearAsync(h, at);

        // The same report again and one of before: nothing new, so nobody hears of a change.
        (await h.IngestAsync(Access(h, "h-1", at))).Counts().ShouldBe((0, 1, 0, 0));
        (await h.IngestAsync(Access(h, "h-2", at - TimeSpan.FromHours(1)))).Counts().ShouldBe((0, 1, 0, 0));

        // Without a time nobody knows how old it is.
        (await h.IngestAsync(Access(h, "h-1", null))).Counts().ShouldBe((0, 1, 0, 0));

        // What is not personal still comes in.
        (await h.IngestAsync(Access(h, "h-1", at, "denied"))).Accepted.ShouldBe(1);
        Last(h).Value.ToString().ShouldNotContain("h-1");
        Last(h).Value.ToString().ShouldContain("denied");

        (await h.IngestAsync(Access(h, "h-2", at + TimeSpan.FromSeconds(1)))).Accepted.ShouldBe(1);
        Last(h).Value.ToString().ShouldContain("h-2");

        // An old report behind the newer one takes nobody's place.
        (await h.IngestAsync(Access(h, "h-1", at))).Counts().ShouldBe((0, 1, 0, 0));
        subscriber.Records.Select(r => r.Envelope.Kind).ShouldBe(["property", "property.cleared", "property", "property"]);
    }

    [Fact]
    public async Task PIP_U_168_A_value_past_the_limit_comes_in_without_its_person_and_is_no_change_when_only_that_differs()
    {
        await using var h = new IngestHarness(null);
        await h.StartAsync();
        var at = h.Time.GetUtcNow();

        // The limit is not known yet: it comes in, and the state clears it later.
        (await h.IngestAsync(Access(h, "h-1", at - TimeSpan.FromDays(91)))).Accepted.ShouldBe(1);
        h.Limit.Limit = TimeSpan.FromDays(90);
        (await h.IngestAsync(Access(h, "h-1", at - TimeSpan.FromDays(91)))).Counts().ShouldBe((0, 1, 0, 0));

        var other = h.AddDoor(7);
        (await h.IngestAsync(Access(h, "h-1", at - TimeSpan.FromDays(90), device: other))).Accepted.ShouldBe(1);
        Last(h).Value.ShouldBe(_cleared);
        (await h.IngestAsync(Access(h, "h-1", at - TimeSpan.FromDays(89), device: other))).Accepted.ShouldBe(1);
        Last(h).Value.ToString().ShouldContain("h-1");

        // Nothing was cleared there: a value without a time is as old as its receipt.
        var third = h.AddDoor(8);
        (await h.IngestAsync(Access(h, "h-3", null, device: third))).Accepted.ShouldBe(1);
        Last(h).Value.ToString().ShouldContain("h-3");
    }

    [Fact]
    public async Task PIP_U_169_What_was_cleared_is_known_after_a_replay_and_from_the_stored_state()
    {
        await using var h = new IngestHarness(null);
        var at = h.Time.GetUtcNow();
        var cache = new LastValueCache();
        cache.SetProperty(h.Door.Value, IngestHarness.LastAccess, _cleared, Quality.Good, at);
        cache.ClearedUpTo(h.Door.Value, IngestHarness.LastAccess).ShouldBe(at);

        // A value after it does not forget it, and a deleted device does.
        cache.SetProperty(h.Door.Value, IngestHarness.LastAccess, Value("h-2", "granted"), Quality.Good);
        cache.ClearedUpTo(h.Door.Value, IngestHarness.LastAccess).ShouldBe(at);
        cache.Apply(new LogRecord(9, Cleared(h, at + TimeSpan.FromHours(1))), h.Log.Registry);
        cache.ClearedUpTo(h.Door.Value, IngestHarness.LastAccess).ShouldBe(at + TimeSpan.FromHours(1));
        cache.TryGetProperty(h.Door.Value, IngestHarness.LastAccess, out var value, out _).ShouldBeTrue();
        value.ShouldBe(_cleared);
        cache.Purge(null, _ => false);
        cache.ClearedUpTo(h.Door.Value, IngestHarness.LastAccess).ShouldBeNull();
    }

    [Fact]
    public async Task PIP_U_171_A_later_clearing_up_to_an_earlier_time_lets_no_old_report_back_in()
    {
        await using var h = new IngestHarness(null);
        await h.StartAsync();
        var at = h.Time.GetUtcNow();
        (await h.IngestAsync(Access(h, "h-1", at))).Accepted.ShouldBe(1);
        await ClearAsync(h, at);
        await ClearAsync(h, at - TimeSpan.FromDays(90));

        (await h.IngestAsync(Access(h, "h-1", at - TimeSpan.FromDays(1)))).Counts().ShouldBe((0, 1, 0, 0));

        // The same in a replay.
        var cache = new LastValueCache();
        foreach (var record in h.Records())
        {
            cache.Apply(record, h.Log.Registry);
        }

        cache.ClearedUpTo(h.Door.Value, IngestHarness.LastAccess).ShouldBe(at);
    }

    private static PropertyRecordBody Last(IngestHarness h) => h.PropertyBody(h.Records().Last(r => r.Envelope.Kind == RecordKinds.Property));

    private static WpValue Value(string person, string result) =>
        WpValue.Object(JsonSerializer.SerializeToElement(new { result, holderName = "Ann Example", holderRef = person }));

    private static Observation Access(IngestHarness h, string person, DateTimeOffset? source, string result = "granted", DeviceId? device = null) =>
        h.Property(device ?? h.Door, IngestHarness.LastAccess, Value(person, result)) with { SourceTime = source };

    private static LogEnvelope Cleared(IngestHarness h, DateTimeOffset upTo) => new(
        Guid.CreateVersion7(), RecordKinds.PropertyCleared, h.Time.GetUtcNow(), null, Partitioning.Of(h.Door), h.Door, null, RecordOrigin.System, RecordCorrelation.None,
        h.Log.Registry.SerializeBody(RecordKinds.PropertyCleared, new PropertyClearedBody(IngestHarness.LastAccess.Value, upTo, _cleared)));

    private static async Task ClearAsync(IngestHarness h, DateTimeOffset upTo) => await h.Router.PostAsync(
        Partitioning.Of(h.Door),
        context =>
        {
            context.Emit(Cleared(h, upTo));
            return ValueTask.CompletedTask;
        },
        Ct);
}
