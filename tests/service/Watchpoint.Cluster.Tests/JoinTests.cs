using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Secrets.Internal;
using Watchpoint.Testing.Logging;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>How a node joins (spec CLU §4): the token, its proof, and what the node gets.</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class JoinTests : IDisposable
{
    private const string Version = "1.4.0.0";
    private static readonly IPAddress _address = IPAddress.Parse("10.0.0.9");
    private readonly TestClock _clock = new();
    private readonly InMemoryKv _kv = new();
    private readonly InMemoryKv _nodes = new();
    private PeerDirectory? _peers;
    private readonly LogCollector _logs = new();
    private readonly RecordingAudit _audit = new();
    private readonly List<NodeInfo> _members = [];
    private readonly ServiceProvider _meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly SecretsOptions _options;
    private readonly ClusterJoinSecrets _secrets;
    private readonly SiteCertificateService _certificates;
    private readonly byte[] _masterKey;
    private readonly JoinService _tokens;
    private ClusterJoinSettings _site = new(new Dictionary<string, string> { ["Database:Databases:default:Host"] = "db.site" }, ["database.default"], ["nats-route://node-1:6222"], null);
    private int? _servers = 3;

    public JoinTests()
    {
        _options = new SecretsOptions
        {
            DataDirectory = Path.Combine(Path.GetTempPath(), "wp-join-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))),
            NodeId = "node-1",
            SiteName = "Test site",
            MasterKeyProvider = FileMasterKeyProvider.ProviderName,
        };
        var loggers = LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));
        var keys = new MasterKeyAccessor(_options, _ => null, loggers.CreateLogger<MasterKeyAccessor>());
        var bootstrap = new BootstrapSecretStore(_options, keys, loggers.CreateLogger<BootstrapSecretStore>());
        bootstrap.Write("database.default", "db-password"u8).ShouldBeSuccess();
        bootstrap.Write("nats.token", "log-token"u8).ShouldBeSuccess();
        bootstrap.Write("mail.password", "not for others"u8).ShouldBeSuccess();
        _masterKey = keys.Ring.Current.Bytes.ToArray();
        _secrets = new ClusterJoinSecrets(keys, bootstrap);
        _certificates = new SiteCertificateService(_options, bootstrap,
            new SecretsMetrics(_meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()), _clock, loggers.CreateLogger<SiteCertificateService>());
        _tokens = new JoinService(_kv, _secrets, _clock);
        Logger = loggers.CreateLogger("cluster");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ILogger Logger { get; }

    public void Dispose()
    {
        _meters.Dispose();
        _logs.Dispose();
        Directory.Delete(_options.DataDirectory, recursive: true);
    }

    [Fact]
    public async Task CLU_U_005_A_join_token_is_valid_15_minutes_and_works_once()
    {
        var token = await TokenAsync();
        var payload = "request"u8.ToArray();
        using (var proved = (await _tokens.ProveAsync(token.Id, payload, JoinCrypto.Prove(token, payload), Ct)).ShouldBeSuccess())
        {
            proved.Record.ExpiresAt.ShouldBe(_clock.GetUtcNow() + TimeSpan.FromMinutes(15));
            (await _tokens.UseAsync(proved, Ct)).ShouldBeSuccess();
            (await _tokens.UseAsync(proved, Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);
        }

        // Used, unknown, expired, another request, another token: one answer.
        (await _tokens.ProveAsync(token.Id, payload, JoinCrypto.Prove(token, payload), Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);
        (await _tokens.ProveAsync(Guid.CreateVersion7(), payload, JoinCrypto.Prove(token, payload), Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);
        var other = await TokenAsync();
        (await _tokens.ProveAsync(other.Id, "another request"u8.ToArray(), JoinCrypto.Prove(other, payload), Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);
        (await _tokens.ProveAsync(other.Id, payload, JoinCrypto.Prove(token, payload), Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);
        (await _tokens.ProveAsync(other.Id, payload, Array.Empty<byte>(), Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);
        _clock.Advance(TimeSpan.FromMinutes(15));
        (await _tokens.ProveAsync(other.Id, payload, JoinCrypto.Prove(other, payload), Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);

        _kv.Unavailable = true;
        (await _tokens.CreateAsync(null, _certificates.GetCaFingerprintSha256(), false, Ct)).ShouldFailWith(ClusterErrors.NoQuorumCode);
        (await _tokens.ProveAsync(other.Id, payload, JoinCrypto.Prove(other, payload), Ct)).ShouldFailWith(ClusterErrors.NoQuorumCode);
    }

    [Fact]
    public async Task CLU_U_006_Of_several_joins_with_one_token_one_gets_an_answer()
    {
        for (var round = 0; round < 10; round++)
        {
            var token = await TokenAsync();
            var join = Join();
            using var node = new NewNode($"node-{round}");
            var payload = node.Payload();
            var proof = JoinCrypto.Prove(token, payload);
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => join.JoinAsync(token.Id, payload, proof, _address, Ct), Ct)));
            results.Count(r => r.IsSuccess).ShouldBe(1);
            results.Where(r => !r.IsSuccess).ShouldAllBe(r => r.Error.Code.Value == ClusterErrors.JoinTokenInvalidCode);
        }
    }

    [Fact]
    public async Task CLU_U_007_A_node_gets_its_certificates_and_the_secrets_of_the_cluster()
    {
        var issued = (await Join().CreateTokenAsync(Guid.CreateVersion7(), false, Ct)).ShouldBeSuccess();
        var token = JoinToken.Parse(" " + issued.Value + "\n").ShouldBeSuccess();
        token.CaFingerprint.ShouldBe(_certificates.GetCaFingerprintSha256());
        using var node = new NewNode("node-2");
        var payload = node.Payload();

        var wrapped = (await Join().JoinAsync(token.Id, payload, JoinCrypto.Prove(token, payload), _address, Ct)).ShouldBeSuccess();
        var bundle = JsonSerializer.Deserialize<JoinBundle>(JoinCrypto.Unwrap(wrapped, node.Exchange, token, payload), JsonSerializerOptions.Web)!;

        bundle.SiteId.ShouldBe(_siteId);
        bundle.Settings.ShouldBe(_site.Settings);
        bundle.Routes.ShouldBe(_site.Routes);
        var peer = bundle.Peers.ShouldHaveSingleItem();
        (peer.Id, peer.Name, peer.Server).ShouldBe((node.Id, "node-2", node.Id.ToString("D")));
        peer.Key.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(node.NodeKey.ExportSubjectPublicKeyInfo())));
        Peers.Peers.ShouldBe([peer], "the others let it in");
        using var secrets = JsonDocument.Parse(bundle.Secrets);
        secrets.RootElement.GetProperty("masterKey").GetBytesFromBase64().ShouldBe(_masterKey);
        var shared = secrets.RootElement.GetProperty("bootstrap").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetBytesFromBase64());
        shared.Keys.Order().ToList().ShouldBe(["database.default", "site-ca.key"], "what every node needs, and nothing of this node alone");
        shared["database.default"].ShouldBe("db-password"u8.ToArray());

        using var ca = X509Certificate2.CreateFromPem(bundle.CaCertificate);
        ca.GetCertHashString(HashAlgorithmName.SHA256).ShouldBe(token.CaFingerprint);
        using var server = X509Certificate2.CreateFromPem(bundle.ServerCertificate);
        using var own = X509Certificate2.CreateFromPem(bundle.NodeCertificate);
        server.MatchesHostname("node-2.site").ShouldBeTrue();
        server.MatchesHostname("10.0.0.9").ShouldBeTrue();
        own.GetNameInfo(X509NameType.SimpleName, false).ShouldBe(node.Id.ToString("D"));
        server.GetECDsaPublicKey()!.ExportSubjectPublicKeyInfo().ShouldBe(node.ServerKey.ExportSubjectPublicKeyInfo());
        own.GetECDsaPublicKey()!.ExportSubjectPublicKeyInfo().ShouldBe(node.NodeKey.ExportSubjectPublicKeyInfo());
        foreach (var certificate in new[] { server, own })
        {
            using var chain = new X509Chain { ChainPolicy = { TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { ca }, RevocationMode = X509RevocationMode.NoCheck, VerificationTime = _clock.GetUtcNow().LocalDateTime.AddMinutes(1) } };
            chain.Build(certificate).ShouldBeTrue();
        }

        _audit.Records.Select(r => (r.Action.Value, r.Outcome)).ShouldBe([("cluster.joinTokenCreated", AuditOutcome.Success), ("cluster.nodeJoined", AuditOutcome.Success)]);

        // The token, its secret and its hash are in no log, no audit detail and not in the bucket.
        var secret = issued.Value.Split('.')[1];
        var hash = SHA256.HashData(System.Buffers.Text.Base64Url.DecodeFromChars(secret));
        var traces = string.Join('\n', [.. _logs.Entries.Select(e => e.RenderedMessage), .. _audit.Records.Select(r => JsonSerializer.Serialize(r)), issued.ToString(), token.ToString()]);
        traces.ShouldNotContain(secret);
        traces.ShouldNotContain(Convert.ToBase64String(hash));
        var stored = await TokenAsync();
        Encoding.UTF8.GetString(_kv.Entries[stored.Id.ToString("D")].Value.Span).ShouldNotContain(Convert.ToBase64String(stored.Key));
    }

    [Fact]
    public async Task CLU_U_008_The_answer_opens_only_with_the_key_the_token_and_the_request_it_was_made_for()
    {
        var token = await TokenAsync();
        var other = await TokenAsync();
        using var node = new NewNode("node-2");
        using var intruder = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var payload = node.Payload();
        var wrapped = (await Join().JoinAsync(token.Id, payload, JoinCrypto.Prove(token, payload), _address, Ct)).ShouldBeSuccess();

        Should.Throw<CryptographicException>(() => JoinCrypto.Unwrap(wrapped, intruder, token, payload));
        Should.Throw<CryptographicException>(() => JoinCrypto.Unwrap(wrapped, node.Exchange, other, payload));
        Should.Throw<CryptographicException>(() => JoinCrypto.Unwrap(wrapped, node.Exchange, token, "another"u8));
        var altered = wrapped with { Ciphertext = [.. wrapped.Ciphertext] };
        altered.Ciphertext[0] ^= 1;
        Should.Throw<CryptographicException>(() => JoinCrypto.Unwrap(altered, node.Exchange, token, payload));

        // Somebody in between who answers with a key of their own, and does not know the token.
        using var recipient = JoinCrypto.ReadPublicKey(node.Exchange.ExportSubjectPublicKeyInfo())!;
        var forged = JoinCrypto.Wrap("{}"u8, recipient, new byte[32], token.Id, payload);
        Should.Throw<CryptographicException>(() => JoinCrypto.Unwrap(forged, node.Exchange, token, payload));
    }

    [Fact]
    public async Task CLU_U_089_What_is_wrong_with_a_request_is_said_and_does_not_cost_the_token()
    {
        var token = await TokenAsync();
        using var node = new NewNode("node-2");
        async Task<Error> RefusedAsync(Func<JoinRequest, JoinRequest> change)
        {
            var payload = node.Payload(change);
            var answer = await Join().JoinAsync(token.Id, payload, JoinCrypto.Prove(token, payload), _address, Ct);
            answer.IsSuccess.ShouldBeFalse();
            return answer.Error;
        }

        foreach (var version in new[] { "1.2.0.0", "1.6.0.0", "2.4.0.0", "new" })
        {
            (await RefusedAsync(r => r with { Version = version })).Code.Value.ShouldBe(ClusterErrors.VersionIncompatibleCode);
        }

        (await RefusedAsync(r => r with { Version = "1.5.0.0", Roles = ["king"] })).Code.Value.ShouldBe(CommonErrorCodes.ValidationFailed.Value);
        (await RefusedAsync(r => r with { Name = "a\nb" })).Code.Value.ShouldBe(CommonErrorCodes.ValidationFailed.Value);
        (await RefusedAsync(r => r with { Roles = ["king"] })).Code.Value.ShouldBe(CommonErrorCodes.ValidationFailed.Value);
        (await RefusedAsync(r => r with { DnsNames = ["not a name"] })).Code.Value.ShouldBe(CommonErrorCodes.ValidationFailed.Value);
        (await RefusedAsync(r => r with { PublicKey = [1, 2, 3] })).Code.Value.ShouldBe(CommonErrorCodes.ValidationFailed.Value);
        (await RefusedAsync(r => r with { NodeCsr = "nothing" })).Code.Value.ShouldBe("secrets.certificate.request_invalid");
        _members.Add(Member("NODE-2", NodeState.Active));
        (await RefusedAsync(r => r)).Code.Value.ShouldBe(ClusterErrors.NodeExistsCode);
        _members[0] = Member("NODE-2", NodeState.Left);

        // Two nodes without a witness, unless somebody said so: the administrator with the token, or whoever joins the node.
        _servers = 1;
        (await RefusedAsync(r => r)).Code.Value.ShouldBe(ClusterErrors.NoWitnessCode);
        _servers = null;
        (await RefusedAsync(r => r)).Code.Value.ShouldBe(ClusterErrors.NoQuorumCode);
        _servers = 1;
        var accepted = node.Payload(r => r with { WithoutWitness = true });
        (await Join().JoinAsync(token.Id, accepted, JoinCrypto.Prove(token, accepted), _address, Ct)).ShouldBeSuccess();
        var second = await TokenAsync(withoutWitness: true);
        using var third = new NewNode("node-3");
        var plain = third.Payload();
        (await Join().JoinAsync(second.Id, plain, JoinCrypto.Prove(second, plain), _address, Ct)).ShouldBeSuccess();

        // A database only this machine reaches: said when the token is made.
        _site = _site with { LocalDatabase = "default" };
        (await Join().CreateTokenAsync(Guid.CreateVersion7(), false, Ct)).ShouldFailWith(ClusterErrors.DatabaseLocalCode);
    }

    [Fact]
    public async Task CLU_U_090_An_address_may_try_ten_times_a_minute()
    {
        var token = await TokenAsync();
        using var node = new NewNode("node-2");
        var payload = node.Payload();
        var join = Join();
        for (var i = 0; i < ClusterJoin.RequestsPerMinute; i++)
        {
            (await join.JoinAsync(token.Id, payload, new byte[32], _address, Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);
        }

        var proof = JoinCrypto.Prove(token, payload);
        var limited = await join.JoinAsync(token.Id, payload, proof, _address, Ct);
        limited.ShouldFailWith(ClusterErrors.JoinRateLimitedCode);
        limited.Error.Args["retryAfterSeconds"].ShouldBe(60);
        (await join.JoinAsync(token.Id, payload, new byte[32], IPAddress.Parse("10.0.0.10"), Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await join.JoinAsync(token.Id, payload, proof, _address, Ct)).ShouldBeSuccess();
        _audit.Records.ShouldHaveSingleItem("whoever does not know a token fills no audit");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a.b.c")]
    [InlineData("0197c1f0a2b34c5d8e9f0123456789ab.c2hvcnQ.0000000000000000000000000000000000000000000000000000000000000000")]
    public void CLU_U_091_A_text_that_is_no_token(string? text) => JoinToken.Parse(text).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);

    [Fact]
    public async Task CLU_U_092_The_endpoints_need_the_cluster_a_step_up_proof_and_answer_uncached()
    {
        await using var alone = new ServiceCollection().AddLogging().BuildServiceProvider();
        (await InvokeAsync(alone, c => ClusterEndpoints.CreateJoinTokenAsync(c, new JoinTokenBody("proof")))).Body.ShouldContain(ClusterErrors.DisabledCode);
        (await InvokeAsync(alone, c => ClusterEndpoints.JoinAsync(c, null))).Body.ShouldContain(ClusterErrors.DisabledCode);

        var user = Stub<ICurrentUser>.Of(m => m.ReturnType == typeof(UserId) ? UserId.New() : SessionId.New());
        var identity = Stub<IAuthenticationService>.Of(_ => Result.Success());
        await using var services = new ServiceCollection().AddLogging().AddSingleton(Join())
            .AddSingleton(new ClusterStepUp(new SingleUseStepUp(identity, _clock))).BuildServiceProvider();
        (await InvokeAsync(services, c => ClusterEndpoints.CreateJoinTokenAsync(c, null), user)).Body.ShouldContain("identity.stepup.required");
        var created = await InvokeAsync(services, c => ClusterEndpoints.CreateJoinTokenAsync(c, new JoinTokenBody("proof")), user);
        (created.Status, created.Headers.CacheControl.ToString()).ShouldBe((201, "no-store"));
        var token = JoinToken.Parse(JsonDocument.Parse(created.Body).RootElement.GetProperty("token").GetString()).ShouldBeSuccess();
        (await InvokeAsync(services, c => ClusterEndpoints.CreateJoinTokenAsync(c, new JoinTokenBody("proof")), user)).Body.ShouldContain("identity.stepup.", Case.Sensitive, "a proof counts once");

        using var node = new NewNode("node-2");
        var payload = node.Payload();
        (await InvokeAsync(services, c => ClusterEndpoints.JoinAsync(c, new JoinBody(token.Id, payload, new byte[32])))).Status.ShouldBe(403);
        var joined = await InvokeAsync(services, c => ClusterEndpoints.JoinAsync(c, new JoinBody(token.Id, payload, JoinCrypto.Prove(token, payload))));
        (joined.Status, joined.Headers.CacheControl.ToString()).ShouldBe((200, "no-store"));
        var answer = JsonSerializer.Deserialize<WrappedJoinBundle>(joined.Body, JsonSerializerOptions.Web)!;
        JoinCrypto.Unwrap(answer, node.Exchange, token, payload).ShouldNotBeEmpty();
        for (var i = 0; i < ClusterJoin.RequestsPerMinute; i++)
        {
            joined = await InvokeAsync(services, c => ClusterEndpoints.JoinAsync(c, null));
        }

        (joined.Status, joined.Headers.RetryAfter.ToString()).ShouldBe((429, "60"));
    }

    private static async Task<(int Status, IHeaderDictionary Headers, string Body)> InvokeAsync(IServiceProvider services, Func<HttpContext, Task<IResult>> handler, ICurrentUser? user = null)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Features.Set(user);
        using var body = new MemoryStream();
        context.Response.Body = body;
        await (await handler(context)).ExecuteAsync(context);
        return (context.Response.StatusCode, context.Response.Headers, Encoding.UTF8.GetString(body.ToArray()));
    }

    /// <summary>An interface of which a test needs one or two members.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
    private class Stub<T> : System.Reflection.DispatchProxy
#pragma warning restore CA1852
        where T : class
    {
        private Func<System.Reflection.MethodInfo, object?> _answer = _ => null;

        public static T Of(Func<System.Reflection.MethodInfo, object?> answer)
        {
            var stub = Create<T, Stub<T>>();
            ((Stub<T>)(object)stub)._answer = answer;
            return stub;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) => _answer(targetMethod!);
    }

    private static readonly Guid _siteId = Guid.CreateVersion7();

    private static NodeInfo Member(string name, NodeState state) => new(
        NodeId.From(Guid.CreateVersion7()), name, new HashSet<NodeRole> { NodeRole.Front }, state, Version, [], "linux", DateTimeOffset.UnixEpoch, new NodeLoad(0, 0, 0, 0, 0, 0));

    private PeerDirectory Peers => _peers ??= new PeerDirectory(_nodes, null, new ClusterNodeIdentity(NodeId.From(Guid.CreateVersion7()), "node-1", new HashSet<NodeRole>(), Version, [], "linux", _siteId),
        ClusterSettings.Bind(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()), _clock, Logger);

    private ClusterJoin Join() => new(
        _tokens, new ClusterNodeIdentity(NodeId.From(Guid.CreateVersion7()), "node-1", new HashSet<NodeRole> { NodeRole.Front }, Version, [], "linux", _siteId), _site,
        () => _members, _ => ValueTask.FromResult(_servers), Peers, _certificates, _secrets, _audit, _clock, Logger);

    [Fact]
    public async Task CLU_U_126_The_third_node_is_not_asked_whether_two_are_accepted_although_one_server_has_the_event_log()
    {
        _servers = 1;
        foreach (var name in new[] { "node-1", "node-2" })
        {
            (await Peers.AddAsync(new ClusterPeer(Guid.CreateVersion7(), name, new string('a', 64), name), Ct)).ShouldBeSuccess();
        }

        var token = await TokenAsync();
        using var node = new NewNode("node-3");
        var payload = node.Payload();
        (await Join().JoinAsync(token.Id, payload, JoinCrypto.Prove(token, payload), _address, Ct)).ShouldBeSuccess();
    }

    [Fact]
    public async Task CLU_U_106_No_token_while_the_event_log_of_this_node_is_not_the_one_of_a_cluster()
    {
        _peers = new PeerDirectory(_nodes, new AloneLink(), new ClusterNodeIdentity(NodeId.From(Guid.CreateVersion7()), "node-1", new HashSet<NodeRole>(), Version, [], "linux", _siteId),
            new ClusterSettings(), _clock, Logger);
        (await Join().CreateTokenAsync(Guid.CreateVersion7(), withoutWitness: true, Ct)).ShouldFailWith(ClusterErrors.LogAloneCode);
        _audit.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task CLU_U_113_No_other_node_joins_while_one_is_without_a_licence_for_longer_than_its_time()
    {
        var node = Member("node-2", NodeState.Standby) with { StandbyUntil = _clock.GetUtcNow().AddDays(1) };
        _members.Add(node);
        (await Join().CreateTokenAsync(Guid.CreateVersion7(), withoutWitness: true, Ct)).ShouldBeSuccess();
        _clock.Advance(TimeSpan.FromDays(2));
        var refused = await Join().CreateTokenAsync(Guid.CreateVersion7(), withoutWitness: true, Ct);
        refused.ShouldFailWith(ClusterErrors.NotLicensedCode);
        refused.Error.Args["node"].ShouldBe("node-2");
    }

    private sealed class AloneLink : IClusterPeers
    {
        public ClusterPeer? Self => null;

        public IReadOnlyList<ClusterPeer> Known => [];

        public Task ApplyAsync(IReadOnlyList<ClusterPeer> peers, CancellationToken ct) => Task.CompletedTask;

        public Task<int?> CountServersAsync(CancellationToken ct) => Task.FromResult<int?>(null);

        public Task<IReadOnlySet<string>?> ServersAnsweringAsync(CancellationToken ct) => Task.FromResult<IReadOnlySet<string>?>(null);

        public Task<bool> RemoveServerAsync(string server, CancellationToken ct) => Task.FromResult(false);
    }

    private async Task<JoinToken> TokenAsync(bool withoutWitness = false) =>
        JoinToken.Parse((await _tokens.CreateAsync(null, _certificates.GetCaFingerprintSha256(), withoutWitness, Ct)).ShouldBeSuccess().Value).ShouldBeSuccess();

    private sealed class RecordingAudit : IAuditSink
    {
        private readonly List<AuditRecord> _records = [];

        public IReadOnlyList<AuditRecord> Records
        {
            get
            {
                lock (_records)
                {
                    return [.. _records];
                }
            }
        }

        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            lock (_records)
            {
                _records.Add(record);
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The side of the new node.</summary>
    private sealed class NewNode(string name) : IDisposable
    {
        public Guid Id { get; } = Guid.CreateVersion7();

        public ECDsa ServerKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public ECDsa NodeKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public ECDiffieHellman Exchange { get; } = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

        public byte[] Payload(Func<JoinRequest, JoinRequest>? change = null)
        {
            var request = new JoinRequest(Id, name, Version, ["front", "pipeline"], [name + ".site"], ["10.0.0.9"], Csr(ServerKey), Csr(NodeKey), Exchange.ExportSubjectPublicKeyInfo());
            return JsonSerializer.SerializeToUtf8Bytes(change is null ? request : change(request), JsonSerializerOptions.Web);
        }

        public void Dispose()
        {
            ServerKey.Dispose();
            NodeKey.Dispose();
            Exchange.Dispose();
        }

        private static string Csr(ECDsa key) => new CertificateRequest("CN=ignored", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
    }
}
