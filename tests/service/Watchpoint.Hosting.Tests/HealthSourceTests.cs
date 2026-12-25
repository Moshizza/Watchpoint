using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.Pipeline.Contracts;
using Microsoft.Extensions.Time.Testing;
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
            new FakeAudit(), new FakeSignIns(), time, new FakeCommandAudit());

        var sample = await source.SampleAsync(Ct);
        sample.Certificates.Select(c => (c.Name, c.OfNode, c.NotAfter.HasValue)).ShouldBe(
            [("node", true, true), ("ca", false, false), ($"ldap.{provider.Id:N}", false, true)]);
        sample.FailedSignInsPerHour.ShouldBe(7);
        sample.AuditChainValid.ShouldBeNull();
        sample.AuditBacklog.ShouldBe(new AuditBacklogSample(5, _start, 1, 4), "both queues, the older of the two");

        directoryFails = true;
        time.Advance(TimeSpan.FromMinutes(6));
        (await source.SampleAsync(Ct)).Certificates.Count.ShouldBe(3, "what was read last still counts");
    }

    private sealed class FakePipeline : IPipelineStatistics
    {
        public required PipelineStatistics Value { get; set; }

        public PipelineStatistics Read() => Value;
    }

    private sealed class FakeAudit : IAuditStatistics
    {
        public bool? ChainValid => null;

        public AuditBacklog Backlog => new(2, _start.AddSeconds(5), 1);
    }

    private sealed class FakeCommandAudit : ICommandAuditStatistics
    {
        public CommandAuditBacklog Read() => new(3, _start, 4);
    }

    private sealed class FakeSignIns : IIdentityStatistics
    {
        public long FailedSignInsLastHour() => 7;
    }
}
