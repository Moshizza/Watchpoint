using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Hosting.Tests;

public sealed class HealthSourceTests
{
    private static readonly DateTimeOffset _start = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void HLT_U_076_The_pipeline_source_turns_counters_into_rates()
    {
        var time = new FakeTimeProvider(_start);
        var statistics = new FakePipeline { Value = new PipelineStatistics(100, 5, 12, 3, new Dictionary<string, long>()) };
        var source = new HealthModule.PipelineSource(statistics, time);
        source.Sample().IngestPerSecond.ShouldBe(0);

        time.Advance(TimeSpan.FromSeconds(10));
        statistics.Value = statistics.Value with { Observations = 600, Coalesced = 9 };
        var sample = source.Sample();

        sample.IngestPerSecond.ShouldBe(50);
        sample.Coalesced.ShouldBe(4);
        sample.QuotaDropped.ShouldBeNull();
        (sample.LatencyP95Ms, sample.Backlog).ShouldBe((12, 3));
    }

    [Fact]
    public void HLT_U_118_The_integration_source_hands_over_the_state_of_each_connection_that_this_node_runs()
    {
        var statuses = new[]
        {
            Status(ConnectionState.Connected) with { Flooding = true },
            Status(ConnectionState.Connected) with { Silent = true },
            Status(ConnectionState.Degraded),
            Status(ConnectionState.Configured) with { Flooding = true }, // Another node runs it.
        };
        var source = new HealthModule.IntegrationSource(StatusesOnly.Of(statuses), null, new FakeTimeProvider(_start));

        source.Connections().Select(c => (c.Id, c.Flooding, c.Silent)).ShouldBe(
            [(statuses[0].Id.Value, true, false), (statuses[1].Id.Value, false, true), (statuses[2].Id.Value, false, false)]);

        static ConnectionStatus Status(ConnectionState state) => new(ConnectionId.New(), state, null, _start, 0, null, ConnectionCounters.Zero);
    }

    [Fact]
    public async Task HLT_U_077_The_security_source_never_throws_and_keeps_the_directories_it_read()
    {
        var time = new FakeTimeProvider(_start);
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(_start, _start.AddDays(90));
        var provider = new IdentityProvider(Guid.NewGuid(), "corp", IdentityProviderKind.Ldap, Enabled: true, 0, ProvisioningMode.Jit, [],
            new LdapProviderSettings(["ldaps://ldap.test"], LdapTlsMode.Ldaps, "cn=bind", "dc=test", "(uid={0})", CaCertificatePem: certificate.ExportCertificatePem()), null, false, 1);
        var directoryFails = false;
        var source = new HealthModule.SecuritySource(
            () => certificate,
            () => throw new InvalidOperationException("secrets are not ready"),
            _ => directoryFails ? throw new InvalidOperationException("no database") : Task.FromResult<IReadOnlyList<IdentityProvider>>([provider]),
            new FakeAudit(), new FakeSignIns(), time, [new FakeQueue(3, _start, 4), new FakeQueue(1, _start.AddSeconds(2), 2)]);

        var sample = await source.SampleAsync(Ct);
        sample.Certificates.Select(c => (c.Name, c.OfNode, c.NotAfter.HasValue)).ShouldBe(
            [("node", true, true), ("ca", false, false), ($"ldap.{provider.Id:N}", false, true)]);
        sample.FailedSignInsPerHour.ShouldBe(7);
        sample.AuditChainValid.ShouldBeNull();
        sample.AuditBacklog.ShouldBe(new AuditBacklogSample(6, _start, 1, 6), "all queues together, the oldest of them");

        directoryFails = true;
        time.Advance(TimeSpan.FromMinutes(6));
        (await source.SampleAsync(Ct)).Certificates.Count.ShouldBe(3, "what was read last still counts");
    }

    private sealed class FakePipeline : IPipelineStatistics
    {
        public required PipelineStatistics Value { get; set; }

        public PipelineStatistics Read() => Value;
    }

    [Theory]
    [InlineData(LicenceState.Licensed, LicenceIssueKind.TermEnding, LicenceHealthState.TermEnding)]
    [InlineData(LicenceState.Licensed, LicenceIssueKind.TermEnding, LicenceHealthState.TermAnnounced, 8)]
    [InlineData(LicenceState.Licensed, LicenceIssueKind.TrialEnding, LicenceHealthState.TermEnding)]
    [InlineData(LicenceState.Trial, LicenceIssueKind.TrialEnding, LicenceHealthState.TrialEnding)]
    public void HLT_U_123_The_licence_source_hands_over_the_announced_end_with_its_date(LicenceState state, LicenceIssueKind issue, LicenceHealthState expected, int days = 7)
    {
        var end = _start.AddDays(days);
        var status = new LicenceStatus(state, [new LicenceIssue(issue, _start, null, new Dictionary<string, object?>())],
            new LicenceSummary("L-1", 1, "professional", LicenceModelKind.Subscription, end, []), Usage.Empty(_start), _start);

        var sample = new HealthModule.LicenceSource(new FakeGate(status)).Sample();

        (sample.State, sample.GraceUntil).ShouldBe((expected, end));
    }

    private sealed class FakeGate(LicenceStatus status) : ILicenceGate
    {
        public event Action<LicenceStatus>? Changed
        {
            add { }
            remove { }
        }

        public LicenceStatus Status => status;

        public bool ReportSchedulesPaused => false;

        public bool IsAllowed(string feature) => true;

        public bool MayGoOn(string feature) => IsAllowed(feature);

        public QuotaCheck CheckQuota(QuotaName quota, decimal projected) => new(quota, 0, projected, null, true);
    }

    private sealed class FakeAudit : IAuditStatistics
    {
        public bool? ChainValid => null;

        public AuditBacklog Backlog => new(2, _start.AddSeconds(5), 1);
    }

    private sealed class FakeQueue(int waiting, DateTimeOffset since, long lost) : IAuditQueueStatistics
    {
        public AuditQueueBacklog Read() => new(waiting, since, lost);
    }

    private sealed class FakeSignIns : IIdentityStatistics
    {
        public long FailedSignInsLastHour() => 7;
    }

    /// <summary>A connection manager that knows the statuses of its connections and nothing else.</summary>
    public class StatusesOnly : DispatchProxy
    {
        private IReadOnlyList<ConnectionStatus> _statuses = [];

        public static IConnectionManager Of(IReadOnlyList<ConnectionStatus> statuses)
        {
            var manager = Create<IConnectionManager, StatusesOnly>();
            ((StatusesOnly)(object)manager)._statuses = statuses;
            return manager;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Name switch
        {
            nameof(IConnectionManager.List) => _statuses.Select(s => new Connection(s.Id, LocalizedName.Of("c"), PackageId.FromTrusted("vendor.none"), new Model.Documents.SemVersion(1, 0, 0), "vendor.none.server",
                default, new Dictionary<string, SecretId>(), LocationId.New(), HostMode.InProcess, null, true, false, TimeSpan.FromHours(1), null, 1)).ToList(),
            nameof(IConnectionManager.GetStatus) => _statuses.Single(s => s.Id == (ConnectionId)args![0]!),
            _ => throw new NotSupportedException(targetMethod.Name),
        };
    }
}
