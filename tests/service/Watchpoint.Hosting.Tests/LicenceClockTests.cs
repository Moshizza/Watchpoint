using Shouldly;
using Watchpoint.Events.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Kernel.Values;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Hosting.Tests;

[Trait("layer", "U")]
[Trait("spec", "LIC")]
public sealed class LicenceClockTests
{
    private static readonly DateTimeOffset _now = new(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task LIC_U_185_A_change_of_the_clock_is_published_with_the_fields_of_its_definition()
    {
        var journal = new Journal();

        await new LicenceClockEvents(journal, "server-1").PublishAsync(new SystemClockChange(_now, _now.AddHours(-2), AtStart: true, More: 4), TestContext.Current.CancellationToken);

        var (kind, payload) = journal.Published.ShouldHaveSingleItem();
        kind.ShouldBe(LicenceClockEvents.Definition.Kind);
        payload.Keys.ShouldBe(LicenceClockEvents.Definition.Payload.RawElement.GetProperty("properties").EnumerateObject().Select(p => p.Name), ignoreOrder: true);
        (payload["node"], payload["seconds"], payload["more"], payload["atStart"]).ShouldBe((WpValue.String("server-1"), WpValue.Int(-7200), WpValue.Int(4), WpValue.Bool(true)));
        LicenceClockEvents.Definition.SubjectFields.ShouldBe(["node"]);
    }

    [Fact]
    public void LIC_U_185_Health_reads_the_clock_from_the_state_of_the_licence()
    {
        var later = _now.AddDays(3);
        Sample().ShouldBeNull();
        Sample(Issue(LicenceIssueKind.TermExpired, ("validUntil", _now))).ShouldBeNull();
        Sample(Issue(LicenceIssueKind.TermExpired, ("validUntil", _now)), Issue(LicenceIssueKind.ClockRollback, ("clockUtc", _now), ("maxSeenUtc", later)))
            .ShouldBe(new(_now, later));
        Sample(Issue(LicenceIssueKind.ClockAhead, ("clockUtc", later), ("expectedUtc", _now), ("countsFromUtc", later.AddDays(1)))).ShouldBe(new(later, _now));
    }

    [Fact]
    public void LIC_U_221_Health_reads_both_counts_from_the_state_of_the_licence()
    {
        static Watchpoint.Health.Contracts.LicenceCountSample? Count(params LicenceIssue[] issues) => new Watchpoint.Host.Modules.HealthModule.LicenceCountSource(new Gate(issues)).Sample();
        Count().ShouldBeNull();
        Count(Issue(LicenceIssueKind.CountsDiffer)).ShouldBeNull();
        Count(Issue(LicenceIssueKind.LicenceCopied, ("seenBy", "node")), Issue(LicenceIssueKind.CountsDiffer, ("first", 9.5m), ("second", 10m))).ShouldBe(new(9.5m, 10m));
    }

    private static Watchpoint.Health.Contracts.SystemClockSample? Sample(params LicenceIssue[] issues) => new Watchpoint.Host.Modules.HealthModule.SystemClockSource(new Gate(issues)).Sample();

    private static LicenceIssue Issue(LicenceIssueKind kind, params (string Key, object? Value)[] details) => new(kind, _now, null, details.ToDictionary(d => d.Key, d => d.Value));

    private sealed class Gate(IReadOnlyList<LicenceIssue> issues) : ILicenceGate
    {
        public LicenceStatus Status { get; } = new(LicenceState.Licensed, issues, null, Usage.Empty(_now), _now);

        public event Action<LicenceStatus>? Changed
        {
            add { }
            remove { }
        }

        public bool ReportSchedulesPaused => false;

        public bool IsAllowed(string feature) => true;

        public bool MayGoOn(string feature) => IsAllowed(feature);

        public QuotaCheck CheckQuota(QuotaName quota, decimal projected) => throw new NotSupportedException();
    }

    private sealed class Journal : ISystemEventPublisher
    {
        public List<(string Kind, IReadOnlyDictionary<string, WpValue> Payload)> Published { get; } = [];

        public ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
        {
            Published.Add((kind, payload));
            return ValueTask.CompletedTask;
        }

        public ValueTask PublishAsync(Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
