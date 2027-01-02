using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Loading.Remote;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Integrations.Tests;

/// <summary>Remote host pairing (IHO §8): codes, the pair request, the certificate issued from the host's CSR.</summary>
[Trait("layer", "U")]
[Trait("spec", "IHO")]
public sealed partial class RemotePairingTests : IAsyncDisposable
{
    private static readonly UserId Admin = UserId.From(Guid.CreateVersion7());
    private static readonly IPAddress Client = IPAddress.Parse("192.0.2.10");
    private readonly string _data = Path.Combine(Path.GetTempPath(), "wp-pair-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)));
    private readonly ServiceProvider _secrets;
    private readonly FakeTimeProvider _time = TestTime.CreateProvider();
    private readonly InMemoryPairingRepository _codes = new();
    private readonly InMemoryHostRepository _hosts = new();
    private readonly RecordingAudit _audit = new();
    private readonly HostRegistry _registry;

    public RemotePairingTests()
    {
        _secrets = new ServiceCollection().AddLogging()
            .AddWatchpointSecrets(new ConfigurationBuilder().Build(), o =>
            {
                o.DataDirectory = _data;
                o.NodeId = "node-1";
                o.SiteName = "Pairing site";
                o.MasterKeyProvider = "file";
            })
            .BuildServiceProvider();
        _registry = new HostRegistry(new HostRegistryFeed(), _hosts, _time, NullLogger<HostRegistry>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ISiteCertificateService Certificates => _secrets.GetRequiredService<ISiteCertificateService>();

    public async ValueTask DisposeAsync()
    {
        await _registry.DisposeAsync();
        await _secrets.DisposeAsync();
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    [Fact]
    public async Task IHO_U_031_Pairing_code_format_check_character_lifetime_and_single_use()
    {
        // Format and check character.
        for (var i = 0; i < 2000; i++)
        {
            var code = PairingCode.Generate();
            CodeFormat().IsMatch(code).ShouldBeTrue(code);
            PairingCode.TryNormalize(code, out var normalized).ShouldBeTrue(code);
            PairingCode.TryNormalize(code.ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal), out var again).ShouldBeTrue();
            again.ShouldBe(normalized);
            PairingCode.Display(normalized).ShouldBe(code);
        }

        var sample = PairingCode.Generate();
        PairingCode.TryNormalize(sample, out var data).ShouldBeTrue();
        for (var position = 0; position < PairingCode.DataLength; position++)
        {
            // Every single-character substitution is caught by the mod-37 check (37 is prime and larger than 32).
            var replacement = data[position] == 'A' ? 'B' : 'A';
            var mistyped = string.Concat(data.AsSpan(0, position), replacement.ToString(), data.AsSpan(position + 1));
            PairingCode.TryNormalize(mistyped, out _).ShouldBeFalse(mistyped);
        }

        // Crockford reading of confusable letters.
        var digits = PairingCode.Display(data);
        var withLetters = digits.Replace('0', 'O').Replace('1', 'l');
        PairingCode.TryNormalize(withLetters, out var read).ShouldBeTrue();
        read.ShouldBe(data);
        PairingCode.TryNormalize("", out _).ShouldBeFalse();
        PairingCode.TryNormalize(data[..^1], out _).ShouldBeFalse();

        var pairing = Pairing();

        // The code is shown once and stored as its hash only.
        var created = (await pairing.CreateCodeAsync(LocalizedName.Of("Plant A gateway"), null, Admin, Ct)).Value;
        created.ExpiresAt.ShouldBe(_time.GetUtcNow() + TimeSpan.FromMinutes(15));
        PairingCode.TryNormalize(created.Code, out var createdNormalized).ShouldBeTrue();
        (await _codes.FindCodeAsync(createdNormalized, Ct)).ShouldBeNull();
        (await _codes.FindCodeAsync(PairingCode.Hash(createdNormalized), Ct))!.HostId.ShouldBe(created.HostId.Value);

        // Single use.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var first = await pairing.PairAsync(Request(created.Code, key), Client, Ct);
        first.IsSuccess.ShouldBeTrue(first.IsSuccess ? null : first.Error.Code.Value);
        first.Value.HostId.ShouldBe(created.HostId);
        _registry.Get(created.HostId).Value.Name.Default.ShouldBe("Plant A gateway");
        (await pairing.PairAsync(Request(created.Code, key), Client, Ct)).Error.Code.Value.ShouldBe(HostingErrors.PairingCodeInvalid);

        // Lifetime: 15 minutes.
        var late = (await pairing.CreateCodeAsync(null, null, Admin, Ct)).Value;
        _time.Advance(TimeSpan.FromMinutes(15));
        (await pairing.PairAsync(Request(late.Code, key), IPAddress.Parse("192.0.2.11"), Ct)).Error.Code.Value.ShouldBe(HostingErrors.PairingCodeExpired);
        _registry.Get(late.HostId).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task IHO_U_032_Pair_requests_are_limited_per_address_and_per_code()
    {
        var pairing = Pairing();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        // 10 per minute per address; another address is not affected; the window passes.
        for (var i = 0; i < 10; i++)
        {
            (await pairing.PairAsync(Request("00000-00000-0", key), Client, Ct)).Error.Code.Value.ShouldBe(HostingErrors.PairingCodeInvalid);
        }

        var limited = await pairing.PairAsync(Request("00000-00000-0", key), Client, Ct);
        limited.Error.Code.Value.ShouldBe(HostingErrors.PairingRateLimited);
        limited.Error.Kind.ShouldBe(Kernel.Results.ErrorKind.TooManyRequests);
        ((int)limited.Error.Args["retryAfter"]!).ShouldBeInRange(1, 60);
        (await pairing.PairAsync(Request("00000-00000-0", key), IPAddress.Parse("::ffff:192.0.2.99"), Ct)).Error.Code.Value
            .ShouldBe(HostingErrors.PairingCodeInvalid);
        _time.Advance(TimeSpan.FromMinutes(1));
        (await pairing.PairAsync(Request("00000-00000-0", key), Client, Ct)).Error.Code.Value.ShouldBe(HostingErrors.PairingCodeInvalid);

        // A valid code survives 4 refused requests (wrong machine, bad CSR) and pairs at the 5th.
        var code = (await pairing.CreateCodeAsync(null, "PLANT-A-GW", Admin, Ct)).Value;
        for (var i = 0; i < 3; i++)
        {
            (await pairing.PairAsync(Request(code.Code, key, machine: "intruder"), Address(i), Ct)).Error.Code.Value.ShouldBe(HostingErrors.PairingCodeInvalid);
        }

        (await pairing.PairAsync(Request(code.Code, key) with { Csr = "not a CSR" }, Address(3), Ct)).Error.Code.Value.ShouldBe(HostingErrors.PairingCodeInvalid);
        (await pairing.PairAsync(Request(code.Code, key, machine: "plant-a-gw"), Address(4), Ct)).IsSuccess.ShouldBeTrue();

        // A code refused 5 times is burnt, even for the right machine.
        var burnt = (await pairing.CreateCodeAsync(null, "PLANT-B-GW", Admin, Ct)).Value;
        for (var i = 0; i < 5; i++)
        {
            (await pairing.PairAsync(Request(burnt.Code, key, machine: "intruder"), Address(10 + i), Ct)).IsSuccess.ShouldBeFalse();
        }

        (await pairing.PairAsync(Request(burnt.Code, key, machine: "PLANT-B-GW"), Address(20), Ct)).Error.Code.Value.ShouldBe(HostingErrors.PairingCodeInvalid);
        _registry.Get(burnt.HostId).IsSuccess.ShouldBeFalse();
        _audit.Records.Count(r => r.Action.Value == "integrations.hostPaired" && r.Outcome == AuditOutcome.Failure).ShouldBe(9);
    }

    [Fact]
    public async Task IHO_U_034_Certificate_issued_from_the_CSR_with_the_host_id_client_usage_and_one_year()
    {
        var pairing = Pairing();
        var code = (await pairing.CreateCodeAsync(null, null, Admin, Ct)).Value;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var paired = (await pairing.PairAsync(Request(code.Code, key), Client, Ct)).Value;

        using var certificate = X509Certificate2.CreateFromPem(paired.CertificatePem);
        certificate.Subject.ShouldBe("CN=" + code.HostId.Value.ToString("D"));
        certificate.HasPrivateKey.ShouldBeFalse();
        certificate.GetECDsaPublicKey()!.ExportSubjectPublicKeyInfo().ShouldBe(key.ExportSubjectPublicKeyInfo());
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>().Select(o => o.Value).ShouldBe(["1.3.6.1.5.5.7.3.2"]);
        (certificate.NotAfter - certificate.NotBefore).TotalDays.ShouldBe(365, tolerance: 0.01);
        using var ca = X509Certificate2.CreateFromPem(paired.CaCertificatePem);
        ca.GetCertHashString(HashAlgorithmName.SHA256).ShouldBe(Certificates.GetCaFingerprintSha256());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.Build(certificate).ShouldBeTrue();
        paired.Addresses.ShouldBe(["https://wp.example:7444"]);

        // Stored as a remote host, unavailable until its first session, with its certificate's thumbprint.
        var host = _registry.Get(code.HostId).Value;
        (host.Kind, host.State, host.Machine, host.Version).ShouldBe((HostKind.Remote, HostState.Unavailable, "plant-a-gw", "4.2.0"));
        var row = (await _hosts.ListAsync(Ct)).Single();
        row.CertThumbprint.ShouldBe(certificate.GetCertHashString(HashAlgorithmName.SHA256));
        row.CertNotAfter.ShouldBe(new DateTimeOffset(certificate.NotAfter.ToUniversalTime()));
        _audit.Records.Select(r => (r.Action.Value, r.Outcome)).ShouldBe([
            ("integrations.hostPairingCodeCreated", AuditOutcome.Success), ("integrations.hostPaired", AuditOutcome.Success)]);
    }

    private sealed class Room(int limit) : IRemoteHostAdmission
    {
        public int Limit { get; set; } = limit;

        public Result Admit(int inUse) => inUse >= Limit ? Error.Create(ErrorKind.Unprocessable, "licensing.quota.exceeded", ("used", inUse)) : Result.Success();
    }

    private static string? CodeOf<T>(Result<T> result) => result.IsSuccess ? null : result.Error.Code.Value;

    [Fact]
    public async Task IHO_U_089_One_more_remote_host_than_the_licence_has_is_refused_and_those_that_are_paired_go_on()
    {
        const string full = "licensing.quota.exceeded";
        var room = new Room(2);
        var remote = new RemoteHostRegistryTests.FakeRemoteHosts();
        await using var registry = new HostRegistry(new HostRegistryFeed(), _hosts, _time, NullLogger<HostRegistry>.Instance, remote: remote, admission: () => room);
        registry.Loaded.ShouldBeFalse();
        await registry.StartAsync(Ct);
        registry.Loaded.ShouldBeTrue();
        var pairing = Pairing(registry);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        async Task<PairingCodeCreated> CodeAsync(string? machine = null) => (await pairing.CreateCodeAsync(null, machine, Admin, Ct)).Value;
        Task<Result<PairResult>> PairAsync(PairingCodeCreated code, string machine) => pairing.PairAsync(Request(code.Code, key, machine), Client, Ct);

        var (a, b, late) = (await CodeAsync(), await CodeAsync(), await CodeAsync());
        (await PairAsync(a, "gw-a")).IsSuccess.ShouldBeTrue();
        (await PairAsync(b, "gw-b")).IsSuccess.ShouldBeTrue();
        foreach (var host in new[] { a, b })
        {
            remote.Set(host.HostId.Value, HostState.Ready);
        }

        // Full: said where the code is made, and where an older code comes late, which it does not use up.
        CodeOf(await pairing.CreateCodeAsync(null, null, Admin, Ct)).ShouldBe(full);
        CodeOf(await pairing.CreateCodeAsync(null, "gw-c", Admin, Ct)).ShouldBe(full);
        CodeOf(await PairAsync(late, "gw-c")).ShouldBe(full);
        _audit.Records[^1].Outcome.ShouldBe(AuditOutcome.Failure);

        // A licence with less room: what is paired goes on, also after a start; only one that was switched off does not come back.
        room.Limit = 1;
        (registry.Credential(a.HostId.Value)!.Enabled, registry.Credential(b.HostId.Value)!.Enabled).ShouldBe((true, true));
        (await registry.SetEnabledAsync(b.HostId, false, Admin, Ct)).IsSuccess.ShouldBeTrue();
        (await registry.SetEnabledAsync(b.HostId, true, Admin, Ct)).Error.Code.Value.ShouldBe(full);
        room.Limit = 2;
        (await registry.SetEnabledAsync(b.HostId, true, Admin, Ct)).IsSuccess.ShouldBeTrue();
        (await PairAsync(late, "gw-c")).Error.Code.Value.ShouldBe(full);

        // A repaired computer in its own place: not while the one before is connected; then that one is switched off.
        var again = await CodeAsync("GW-A");
        CodeOf(await PairAsync(again, "gw-a")).ShouldBe(full);
        var lost = _time.GetUtcNow();
        remote.Set(a.HostId.Value, HostState.Unavailable, lost);
        _time.Advance(HostRegistry.GoneAfter - TimeSpan.FromSeconds(1));
        CodeOf(await PairAsync(again, "gw-a")).ShouldBe(full);
        _time.Advance(TimeSpan.FromSeconds(1));
        (await PairAsync(again, "gw-a")).IsSuccess.ShouldBeTrue();
        _audit.Records[^1].Details!.Value.GetProperty("replaces").GetString().ShouldBe(a.HostId.ToString());
        registry.Credential(a.HostId.Value)!.Enabled.ShouldBeFalse();
        registry.Credential(again.HostId.Value)!.Enabled.ShouldBeTrue();
        registry.All.Count(h => h.Enabled).ShouldBe(2);
        remote.Disconnects.ShouldBe([(b.HostId.Value, "disabled"), (a.HostId.Value, "disabled")]);

        // With room again the late code is still good.
        room.Limit = 3;
        (await PairAsync(late, "gw-c")).IsSuccess.ShouldBeTrue();
    }

    /// <summary>A node sees its own links only: after its start, and in a cluster, a host that it does not see may work.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IHO_U_090_A_host_that_may_be_connected_elsewhere_or_come_back_keeps_its_place(bool cluster)
    {
        const string full = "licensing.quota.exceeded";
        var room = new Room(1);
        HostRegistry Node(RemoteHostRegistryTests.FakeRemoteHosts links) => new(new HostRegistryFeed(), _hosts, _time, NullLogger<HostRegistry>.Instance,
            remote: links, ownership: new Ownership(cluster), admission: () => room);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (here, there) = (new RemoteHostRegistryTests.FakeRemoteHosts(), new RemoteHostRegistryTests.FakeRemoteHosts());
        PairingCodeCreated first, second;
        await using (var nodeA = Node(here))
        {
            await nodeA.StartAsync(Ct);
            first = (await Pairing(nodeA).CreateCodeAsync(null, null, Admin, Ct)).Value;
            second = (await Pairing(nodeA).CreateCodeAsync(null, null, Admin, Ct)).Value;
            (await Pairing(nodeA).PairAsync(Request(first.Code, key, "gw-a"), Client, Ct)).IsSuccess.ShouldBeTrue();
            here.Set(first.HostId.Value, HostState.Ready);

            // The other node of the cluster, or the same one after a start: it has no link of the host.
            await using var nodeB = Node(there);
            await nodeB.StartAsync(Ct);
            CodeOf(await Pairing(nodeB).PairAsync(Request(second.Code, key, "gw-a"), Client, Ct)).ShouldBe(full);

            _time.Advance(HostRegistry.GoneAfter);
            there.Set(first.HostId.Value, HostState.Unavailable, _time.GetUtcNow() - HostRegistry.GoneAfter);
            var later = await Pairing(nodeB).PairAsync(Request(second.Code, key, "gw-a"), Client, Ct);
            CodeOf(later).ShouldBe(cluster ? full : null);
            CodeOf(await Pairing(nodeB).CreateCodeAsync(null, "gw-a", Admin, Ct)).ShouldBe(cluster ? full : null);
            nodeB.Credential(first.HostId.Value)!.Enabled.ShouldBe(cluster);
            there.Disconnects.Count.ShouldBe(cluster ? 0 : 1);
            if (cluster)
            {
                // The person switches the old one off, which makes room.
                (await nodeB.SetEnabledAsync(first.HostId, false, Admin, Ct)).IsSuccess.ShouldBeTrue();
                (await Pairing(nodeB).PairAsync(Request(second.Code, key, "gw-a"), Client, Ct)).IsSuccess.ShouldBeTrue();
                _audit.Records[^1].Details!.Value.GetProperty("replaces").GetString().ShouldBeNull();
            }
        }
    }

    private sealed class Ownership(bool clustered) : IWorkOwnership
    {
        public event Action<WorkOwnershipChange>? Changed
        {
            add { }
            remove { }
        }

        public bool IsClustered => clustered;

        public bool OwnsPartition(int partition) => true;

        public ulong? PartitionFence(int partition) => null;

        public bool OwnsConnection(ConnectionId connection) => true;

        public ulong? ConnectionFence(ConnectionId connection) => null;

        public void DeclareConnections(IReadOnlyCollection<ConnectionId> connections)
        {
        }

        public void ReportFencedOut(int partition)
        {
        }
    }

    private RemoteHostPairing Pairing(HostRegistry? registry = null) => new(_codes, registry ?? _registry, Certificates,
        new HostingOptions { RemotePublicAddresses = ["https://wp.example:7444"] }, _audit, _time, NullLogger<RemoteHostPairing>.Instance);

    private static PairRequest Request(string code, ECDsa key, string machine = "plant-a-gw") =>
        new(code, new CertificateRequest("CN=" + machine, key, HashAlgorithmName.SHA256).CreateSigningRequestPem(), machine, "linux", "x64", "4.2.0");

    private static IPAddress Address(int i) => IPAddress.Parse($"198.51.100.{i + 1}");

    [GeneratedRegex("^[0-9A-HJKMNP-TV-Z]{5}-[0-9A-HJKMNP-TV-Z]{5}-[0-9A-HJKMNP-TV-Z*~$=U]$")]
    private static partial Regex CodeFormat();

    private sealed class RecordingAudit : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            lock (Records)
            {
                Records.Add(record);
            }

            return ValueTask.CompletedTask;
        }
    }
}
