using System.IO.Compression;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.IntegrationHost;
using Watchpoint.IntegrationHost.Remote;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Hosting.Internal.Remote;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading.Packages;
using Watchpoint.Integrations.Testing;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>The remote host link on the node (IHO §8–§9, design D4–D5): mTLS listener, authenticator, sessions, package fetch.</summary>
[Trait("layer", "U")]
[Trait("spec", "IHO")]
public sealed partial class RemoteLinkTests : IDisposable
{
    internal readonly TestPki _pki = new();
    internal readonly FakeRemoteHostTrust _trust;

    public RemoteLinkTests() => _trust = new FakeRemoteHostTrust(_pki);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _pki.Dispose();

    [Fact]
    public void IHO_U_035_Authenticator_accepts_a_paired_enabled_host_by_its_current_or_previous_certificate()
    {
        var host = Guid.CreateVersion7();
        using var current = _trust.Pair(host);
        var authenticator = new RemoteHostAuthenticator(_trust, TimeProvider.System);

        var accepted = authenticator.Authenticate(current);

        accepted.Accepted.ShouldBeTrue();
        accepted.HostId.ShouldBe(host);
        accepted.Thumbprint.ShouldBe(FakeRemoteHostTrust.Thumbprint(current));

        // During a renewal the previous certificate is still accepted; a third one is not.
        using var renewed = _pki.Client(host.ToString("D"));
        _trust.Hosts[host] = _trust.Hosts[host] with { Thumbprint = FakeRemoteHostTrust.Thumbprint(renewed), PreviousThumbprint = FakeRemoteHostTrust.Thumbprint(current) };
        authenticator.Authenticate(renewed).Accepted.ShouldBeTrue();
        authenticator.Authenticate(current).Accepted.ShouldBeTrue();
        using var other = _pki.Client(host.ToString("D"));
        authenticator.Authenticate(other).Refusal.ShouldBe("superseded");
    }

    [Fact]
    public void IHO_U_035_Authenticator_refuses_unknown_disabled_and_deleted_hosts()
    {
        var authenticator = new RemoteHostAuthenticator(_trust, TimeProvider.System);

        using var unknown = _pki.Client(Guid.CreateVersion7().ToString("D"));
        authenticator.Authenticate(unknown).Refusal.ShouldBe("unknown");

        var disabledHost = Guid.CreateVersion7();
        using var disabled = _trust.Pair(disabledHost, enabled: false);
        authenticator.Authenticate(disabled).Refusal.ShouldBe("disabled");

        // Deleted: gone from the registry and its certificate revoked; revocation wins even if the id came back.
        var deletedHost = Guid.CreateVersion7();
        using var deleted = _trust.Pair(deletedHost);
        _trust.Revoked.Add(FakeRemoteHostTrust.Thumbprint(deleted));
        authenticator.Authenticate(deleted).Refusal.ShouldBe("revoked");
        _trust.Hosts.Remove(deletedHost);
        authenticator.Authenticate(deleted).Refusal.ShouldBe("revoked");

        authenticator.Authenticate(null).Refusal.ShouldBe("noCertificate");
    }

    [Fact]
    public void IHO_U_035_Authenticator_trusts_the_site_CA_alone_with_client_usage_and_a_host_id_name()
    {
        var host = Guid.CreateVersion7();
        using var otherPki = new TestPki("Another CA");
        using var foreign = otherPki.Client(host.ToString("D"));
        _trust.Hosts[host] = new RemoteHostCredential(host, true, FakeRemoteHostTrust.Thumbprint(foreign), null);
        var authenticator = new RemoteHostAuthenticator(_trust, TimeProvider.System);

        authenticator.Authenticate(foreign).Refusal.ShouldBe("untrusted");

        using var serverOnly = _pki.Client(host.ToString("D"), clientUsage: false);
        _trust.Hosts[host] = new RemoteHostCredential(host, true, FakeRemoteHostTrust.Thumbprint(serverOnly), null);
        authenticator.Authenticate(serverOnly).Refusal.ShouldBe("untrusted");

        authenticator.Authenticate(_pki.Ca).Refusal.ShouldBe("untrusted");

        using var named = _pki.Client("not-a-host-id");
        authenticator.Authenticate(named).Refusal.ShouldBe("subject");
        using var braces = _pki.Client(host.ToString("B"));
        authenticator.Authenticate(braces).Refusal.ShouldBe("subject");

        // Expired (the node's clock is past its end).
        using var valid = _trust.Pair(host);
        new RemoteHostAuthenticator(_trust, FakeRemoteHostTrust.Later(TimeSpan.FromDays(400))).Authenticate(valid).Refusal.ShouldBe("untrusted");
    }

    [Fact]
    public async Task IHO_U_035_The_listener_requires_TLS_1_3_and_a_trusted_certificate_in_the_handshake()
    {
        await using var link = await LinkAsync();
        var host = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);

        using (var channel = Channel(link, certificate))
        using (var call = new HostLink.HostLinkClient(channel).Session(cancellationToken: Ct))
        {
            await call.RequestStream.WriteAsync(new HostToNode { Seq = 1, Hello = Hello(host) }, Ct);
            (await call.ResponseStream.MoveNext(Ct)).ShouldBeTrue();
            call.ResponseStream.Current.Welcome.Accepted.ShouldBeTrue();
            link.Hosts.Find(host)!.State.ShouldBe(HostState.Ready);
            link.Hosts.Find(host)!.Address.ShouldStartWith("127.0.0.1:");
            _trust.Authenticated.ShouldContain((host, FakeRemoteHostTrust.Thumbprint(certificate)));
        }

        // The link is gone: unavailable (its session waits to be resumed).
        await WaitUntilAsync(() => link.Hosts.Find(host)?.State == HostState.Unavailable);

        // No certificate, one of an unknown host, or TLS 1.2: the handshake fails, nothing reaches the service. (With TLS 1.3 the
        // server refuses the client certificate after the client finished its handshake: the refusal reaches the client either as
        // a failed call or as an I/O error on its first write.)
        await RefusedAsync(() => HelloAsync(link, null, host));
        using var stranger = _pki.Client(Guid.CreateVersion7().ToString("D"));
        await RefusedAsync(() => HelloAsync(link, stranger, host));
        await RefusedAsync(() => HelloAsync(link, certificate, host, SslProtocols.Tls12));
        _trust.Authenticated.Count.ShouldBe(1);
    }

    [Fact]
    public async Task IHO_U_035_A_host_cannot_speak_for_another_and_a_deleted_host_is_disconnected_and_refused()
    {
        await using var link = await LinkAsync();
        var host = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);
        using var otherCertificate = _trust.Pair(other);

        var refused = await HelloAsync(link, certificate, other);
        refused.Accepted.ShouldBeFalse();
        refused.Refusal.Code.ShouldBe(HostingErrors.SessionRefused);
        link.Hosts.Find(other).ShouldBeNull();

        // A live session of a host that is deleted: told to shut down; its next handshake is refused.
        using var channel = Channel(link, certificate);
        using var call = new HostLink.HostLinkClient(channel).Session(cancellationToken: Ct);
        await call.RequestStream.WriteAsync(new HostToNode { Seq = 1, Hello = Hello(host) }, Ct);
        (await call.ResponseStream.MoveNext(Ct)).ShouldBeTrue();
        call.ResponseStream.Current.Welcome.Accepted.ShouldBeTrue();

        _trust.Hosts.Remove(host);
        _trust.Revoked.Add(FakeRemoteHostTrust.Thumbprint(certificate));
        link.Hosts.Disconnect(host, "revoked");

        (await call.ResponseStream.MoveNext(Ct)).ShouldBeTrue();
        call.ResponseStream.Current.Shutdown.Reason.ShouldBe("revoked");
        link.Hosts.Find(host)!.State.ShouldBe(HostState.Unavailable);
        var authenticated = _trust.Authenticated.Count;
        await RefusedAsync(() => HelloAsync(link, certificate, host));
        _trust.Authenticated.Count.ShouldBe(authenticated, "the revoked certificate did not get past the handshake");
    }

    [Fact]
    public async Task IHO_U_035_Welcome_carries_the_site_package_keys_and_the_development_policy()
    {
        _trust.SitePackageKeys = [new PackageKey("site-1", RandomNumberGenerator.GetBytes(32), Development: false, NotAfter: DateTimeOffset.UnixEpoch.AddYears(60))];
        _trust.AllowDevelopmentPackages = true;
        await using var link = await LinkAsync();
        var host = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);

        var welcome = await HelloAsync(link, certificate, host);

        welcome.PackageKeys.Single().KeyId.ShouldBe("site-1");
        welcome.PackageKeys.Single().PublicKey.Length.ShouldBe(32);
        welcome.PackageKeys.Single().NotAfterUs.ShouldBeGreaterThan(0);
        welcome.AllowDevelopmentPackages.ShouldBeTrue();
    }

    [Fact]
    public async Task IHO_U_037_FetchPackage_serves_only_packages_of_remote_connections_by_hash_in_chunks()
    {
        await using var link = await LinkAsync();
        var host = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);
        var folder = Path.Combine(Path.GetTempPath(), "wp-remote-pkg-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var key = new TestKey("release-1");
            var dir = new TestPackage("vendor.acme", "1.2.0").WithConnector().WithFile("big.bin", RandomNumberGenerator.GetBytes(2_500_000)).WriteFolder(folder, key);
            var sha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(dir, "manifest.json"), Ct)));
            using var channel = Channel(link, certificate);
            var client = new HostLink.HostLinkClient(channel);
            var request = new FetchPackageRequest { PackageId = "vendor.acme", Version = "1.2.0", Sha256 = sha };

            var missing = await Should.ThrowAsync<RpcException>(() => ReadAllAsync(client, request));
            missing.StatusCode.ShouldBe(StatusCode.NotFound);

            await using var connector = (IAsyncDisposable)link.Hosts.CreateConnector(host, Spec(dir, sha));
            var chunks = await ReadAllAsync(client, request);

            chunks.Count.ShouldBeGreaterThan(1);
            chunks.ShouldAllBe(c => c.Data.Length <= RemoteLinkService.ChunkBytes);
            chunks.Select(c => c.Offset).ShouldBe(chunks.Select((_, i) => (ulong)i * RemoteLinkService.ChunkBytes));
            chunks[^1].TotalSize.ShouldBe((ulong)chunks.Sum(c => c.Data.Length));
            using var zip = new ZipArchive(new MemoryStream([.. chunks.SelectMany(c => c.Data)]));
            zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ShouldContain("manifest.json");
            zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ShouldContain("big.bin");

            // Another version or hash of the same package is not served.
            var wrong = request.Clone();
            wrong.Sha256 = new string('0', 64);
            (await Should.ThrowAsync<RpcException>(() => ReadAllAsync(client, wrong))).StatusCode.ShouldBe(StatusCode.NotFound);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task IHO_U_039_After_the_failover_delay_only_instances_with_a_backup_are_relaunched_and_the_primary_disposes_of_them_on_resume()
    {
        await using var link = await LinkAsync(failoverDelay: TimeSpan.FromMilliseconds(300));
        var host = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);
        var moving = (RemoteConnector)link.Hosts.CreateConnector(host, Spec("/nonexistent", string.Empty) with { BackupHostId = Guid.CreateVersion7() });
        var staying = (RemoteConnector)link.Hosts.CreateConnector(host, Spec("/nonexistent", string.Empty));
        var faults = new List<(RemoteConnector Instance, HostFaultedEventArgs Args)>();
        moving.HostFaulted += (_, e) => faults.Add((moving, e));
        staying.HostFaulted += (_, e) => faults.Add((staying, e));

        var first = await FakeHost.ConnectAsync(Channel(link, certificate), Hello(host));
        await moving.InitializeAsync(HostHarness.Context(), Ct);
        await staying.InitializeAsync(HostHarness.Context(), Ct);
        var lastSeq = first.LastSeq;
        var token = first.Welcome.ResumeToken;
        await first.DisposeAsync();

        await WaitUntilAsync(() => faults.Count > 0);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, Ct);
        faults.Single().Instance.ShouldBeSameAs(moving);
        faults.Single().Args.Relaunch.ShouldBeTrue();
        faults.Single().Args.Code.ShouldBe(HostingErrors.HostUnavailable);

        // IRT disposes of it (its Dispose cannot reach the host) and starts it on the backup.
        await moving.DisposeAsync();
        link.Hosts.Host(host).Orphans.ShouldBe([moving.InstanceId]);

        // The primary resumes its session: the other connection goes on, the moved one is disposed there.
        var hello = Hello(host);
        hello.ResumeToken = token;
        hello.LastNodeSeq = lastSeq;
        var resumed = await FakeHost.ConnectAsync(Channel(link, certificate), hello);
        resumed.Welcome.Resumed.ShouldBeTrue();
        await WaitUntilAsync(() => resumed.Disposed.Contains(moving.InstanceId));
        resumed.Disposed.ShouldNotContain(staying.InstanceId);
        link.Hosts.Host(host).Orphans.ShouldBeEmpty();
        await resumed.DisposeAsync();
        await staying.DisposeAsync();
    }

    [Fact]
    public async Task IHO_U_039_An_instance_disposed_while_it_initializes_on_the_returning_primary_does_not_stay_there()
    {
        await using var link = await LinkAsync();
        var host = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);
        var moving = (RemoteConnector)link.Hosts.CreateConnector(host, Spec("/nonexistent", string.Empty) with { BackupHostId = Guid.CreateVersion7() });
        await using (await FakeHost.ConnectAsync(Channel(link, certificate), Hello(host)))
        {
            await moving.InitializeAsync(HostHarness.Context(), Ct);
        }

        await WaitUntilAsync(() => link.Hosts.Find(host)?.State == HostState.Unavailable);

        // The primary is back with a new session and creates the instance again, just as the connection leaves it: the host
        // handles the Dispose before the Initialize, as it runs requests side by side.
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var back = await FakeHost.ConnectAsync(Channel(link, certificate), Hello(host), answer.Task);
        await WaitUntilAsync(() => back.Initializing.Contains(moving.InstanceId));
        await moving.DisposeAsync();
        var before = back.Disposed.Count;
        answer.SetResult();
        await WaitUntilAsync(() => back.Disposed.Count > before);
        back.Disposed.ShouldAllBe(i => i == moving.InstanceId);
        link.Hosts.Find(host)!.Connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task IHO_U_036_A_remote_host_renews_its_certificate_at_two_thirds_over_its_session_and_reconnects_with_it()
    {
        await using var link = await LinkAsync();
        var host = Guid.CreateVersion7();
        var data = Directory.CreateTempSubdirectory("wp-remote-host-").FullName;
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

            // 5 of its 6 minutes are gone: past 2/3 of its validity.
            using var certificate = _pki.ClientFor(key, host.ToString("D"), DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1));
            var original = FakeRemoteHostTrust.Thumbprint(certificate);
            _trust.Hosts[host] = new RemoteHostCredential(host, true, original, null);
            var store = new RemoteHostStore(data);
            store.Save(new RemoteHostConfig(host.ToString("D"), [link.Address], _pki.Ca.ExportCertificatePem(), certificate.ExportCertificatePem()), key);

            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct))
            {
                var running = RemoteHostRunner.RunAsync(data, false, NullLoggerFactory.Instance, TimeProvider.System, stop.Token);
                await WaitUntilAsync(() => link.Hosts.Find(host)?.State == HostState.Ready);
                await WaitUntilAsync(() => store.Load()!.Certificate != certificate.ExportCertificatePem());
                await stop.CancelAsync();
                (await running).ShouldBe(0);
            }

            // One CSR, for a new key: the stored certificate is for the stored key, not due, from the site CA.
            _trust.Renewals.Count.ShouldBe(1);
            using var renewed = store.LoadIdentity(store.Load()!);
            RemoteHostStore.Matches(renewed, key).ShouldBeFalse();
            HostCertificates.RenewalDue(renewed, DateTimeOffset.UtcNow).ShouldBeFalse();
            _trust.Hosts[host].PreviousThumbprint.ShouldBe(original);

            // Started again, the host authenticates with the new certificate.
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct))
            {
                var running = RemoteHostRunner.RunAsync(data, false, NullLoggerFactory.Instance, TimeProvider.System, stop.Token);
                await WaitUntilAsync(() => _trust.Authenticated.Any(a => a.Host == host && a.Thumbprint == FakeRemoteHostTrust.Thumbprint(renewed)));
                await stop.CancelAsync();
                (await running).ShouldBe(0);
            }

            _trust.Renewals.Count.ShouldBe(1);
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public async Task IHO_U_040_A_remote_host_skips_an_unreachable_address_and_runs_on_the_next()
    {
        await using var link = await LinkAsync();
        var host = Guid.CreateVersion7();
        var data = Directory.CreateTempSubdirectory("wp-remote-host-").FullName;
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var certificate = _pki.ClientFor(key, host.ToString("D"));
            _trust.Hosts[host] = new RemoteHostCredential(host, true, FakeRemoteHostTrust.Thumbprint(certificate), null);

            // Nothing listens on the first address.
            var closed = $"https://127.0.0.1:{TestPorts.Free()}";
            new RemoteHostStore(data).Save(new RemoteHostConfig(host.ToString("D"), [closed, link.Address], _pki.Ca.ExportCertificatePem(), certificate.ExportCertificatePem()), key);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var running = RemoteHostRunner.RunAsync(data, false, NullLoggerFactory.Instance, TimeProvider.System, stop.Token);
            await WaitUntilAsync(() => link.Hosts.Find(host)?.State == HostState.Ready);
            await stop.CancelAsync();
            (await running).ShouldBe(0);
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public async Task IRT_U_072_Trace_of_a_running_remote_instance_follows_the_clock_of_the_node()
    {
        await using var link = await LinkAsync();
        var host = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);

        // The host's clock is two hours ahead: a trace of ten minutes would never be on if it were compared with it.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(2));
        var probe = new ProbeConnector();
        await using var session = new HostSession(new HostOptions { HostId = host.ToString("D"), Endpoint = link.Address, SessionToken = string.Empty, Remote = true }, time, NullLoggerFactory.Instance)
        {
            ConnectorFactory = _ => probe,
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var channel = Channel(link, certificate);
        var running = session.RunAsync(token =>
        {
            var call = new HostLink.HostLinkClient(channel).Session(cancellationToken: token);
            return new HostLinkCall(call.ResponseStream, call.RequestStream, call);
        }, stop.Token);
        await WaitUntilAsync(() => link.Hosts.Find(host)?.State == HostState.Ready);
        await using (var proxy = (RemoteConnector)link.Hosts.CreateConnector(host, Spec("/nonexistent", string.Empty)))
        {
            using var node = HostHarness.Context();
            (await proxy.InitializeAsync(node, Ct)).IsSuccess.ShouldBeTrue();
            await proxy.StartAsync(Ct);
            var logger = probe.Context!.Logging.CreateLogger("Vendor.Acme");
            logger.IsEnabled(LogLevel.Trace).ShouldBeFalse();

            proxy.SetProtocolTrace(DateTimeOffset.UtcNow.AddMinutes(10));
            await WaitUntilAsync(() => logger.IsEnabled(LogLevel.Trace));
            time.Advance(TimeSpan.FromMinutes(11));
            logger.IsEnabled(LogLevel.Trace).ShouldBeFalse("ended by itself");
            probe.StartCount.ShouldBe(1);
        }

        await stop.CancelAsync();
        await running;
    }

    /// <summary>A remote host speaking the protocol by hand: answers Initialize and Dispose, records what it was asked.</summary>
    [Fact]
    public async Task IHO_U_063_An_abandoned_remote_instance_is_asked_to_be_disposed_and_said_to_maybe_run()
    {
        using var logs = new TestLogCollector();
        using var loggers = new TestLoggerFactory(logs);
        await using var link = await LinkAsync(loggers: loggers);
        var host = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);
        var connector = (RemoteConnector)link.Hosts.CreateConnector(host, Spec("/nonexistent", string.Empty));
        await using var remote = await FakeHost.ConnectAsync(Channel(link, certificate), Hello(host));
        await connector.InitializeAsync(HostHarness.Context(), Ct);

        (await connector.AbandonAsync()).ShouldBeFalse("the node cannot know that the instance ended");

        await WaitUntilAsync(() => !remote.Disposed.IsEmpty);
        await connector.DisposeAsync();
        remote.Disposed.ShouldBe([connector.InstanceId], "asked once");
        logs.Entries.Count(e => e.EventId == 1974).ShouldBe(1);
    }

    private sealed class FakeHost : IAsyncDisposable
    {
        private readonly GrpcChannel _channel;
        private readonly AsyncDuplexStreamingCall<HostToNode, NodeToHost> _call;
        private readonly CancellationTokenSource _stop = new();
        private Task _loop = Task.CompletedTask;
        private readonly SemaphoreSlim _writing = new(1, 1);
        private Task _initialize = Task.CompletedTask;
        private ulong _seq = 1;

        private FakeHost(GrpcChannel channel)
        {
            _channel = channel;
            _call = new HostLink.HostLinkClient(channel).Session(cancellationToken: _stop.Token);
        }

        public Welcome Welcome { get; private set; } = new();

        public ulong LastSeq { get; private set; }

        public System.Collections.Concurrent.ConcurrentBag<string> Disposed { get; } = [];

        public System.Collections.Concurrent.ConcurrentBag<string> Initializing { get; } = [];

        /// <summary>Gets the requests received, in order.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<Request> Requests { get; } = new();

        /// <summary>Gets or sets what <c>end_instance</c> is answered.</summary>
        public EndInstanceReply.Types.Outcome End { get; set; } = EndInstanceReply.Types.Outcome.Gone;

        /// <summary>Gets or sets whether <c>end_instance</c> gets no answer.</summary>
        public bool SilentEnd { get; set; }

        /// <param name="channel">The channel to the node.</param>
        /// <param name="hello">What the host says first.</param>
        /// <param name="initialize">When given, Initialize is answered once it completes; other requests meanwhile.</param>
        public static async Task<FakeHost> ConnectAsync(GrpcChannel channel, Hello hello, Task? initialize = null)
        {
            var host = new FakeHost(channel) { _initialize = initialize ?? Task.CompletedTask };
            await host._call.RequestStream.WriteAsync(new HostToNode { Seq = host._seq++, Hello = hello }, Ct);
            (await host._call.ResponseStream.MoveNext(Ct)).ShouldBeTrue();
            host.Welcome = host._call.ResponseStream.Current.Welcome;
            host.Welcome.Accepted.ShouldBeTrue();
            host._loop = host.AnswerAsync();
            return host;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try
            {
                await _loop;
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException)
            {
                // The link is gone.
            }

            _call.Dispose();
            _channel.Dispose();
            _writing.Dispose();
            _stop.Dispose();
        }

        private async Task AnswerAsync()
        {
            while (await _call.ResponseStream.MoveNext(_stop.Token))
            {
                var message = _call.ResponseStream.Current;
                LastSeq = Math.Max(LastSeq, message.Seq);
                if (message.BodyCase != NodeToHost.BodyOneofCase.Request)
                {
                    continue;
                }

                var request = message.Request;
                Requests.Enqueue(request);
                var reply = new Reply { RequestId = request.Id };
                switch (request.KindCase)
                {
                    case Request.KindOneofCase.Initialize:
                        reply.Initialized = new InitializeReply { Result = new ResultValue() };
                        Initializing.Add(request.InstanceId);
                        if (!_initialize.IsCompleted)
                        {
                            _ = ReplyAfterAsync(_initialize, reply);
                            continue;
                        }

                        break;
                    case Request.KindOneofCase.EndInstance when SilentEnd:
                        continue;
                    case Request.KindOneofCase.EndInstance:
                        reply.Ended = new EndInstanceReply { Outcome = End };
                        break;
                    case Request.KindOneofCase.Dispose:
                        Disposed.Add(request.InstanceId);
                        reply.Ok = new Empty();
                        break;
                    default:
                        reply.Ok = new Empty();
                        break;
                }

                await ReplyAfterAsync(Task.CompletedTask, reply);
            }
        }

        private async Task ReplyAfterAsync(Task ready, Reply reply)
        {
            await ready;
            await _writing.WaitAsync(_stop.Token);
            try
            {
                await _call.RequestStream.WriteAsync(new HostToNode { Seq = _seq++, Reply = reply }, _stop.Token);
            }
            finally
            {
                _writing.Release();
            }
        }
    }

    private static IsolatedConnectorSpec Spec(string dir, string sha) =>
        new(Guid.CreateVersion7(), "vendor.acme", "1.2.0", dir, "Vendor.Acme::Vendor.Acme.Connector", JsonDocument.Parse("{}").RootElement, [], new HashSet<string>())
        {
            PackageSha256 = sha,
        };

    private static async Task<List<PackageChunk>> ReadAllAsync(HostLink.HostLinkClient client, FetchPackageRequest request)
    {
        using var call = client.FetchPackage(request, cancellationToken: Ct);
        var chunks = new List<PackageChunk>();
        while (await call.ResponseStream.MoveNext(Ct))
        {
            chunks.Add(call.ResponseStream.Current);
        }

        return chunks;
    }

    private static Hello Hello(Guid host) =>
        new() { HostId = host.ToString("D"), Kind = HostKind.Remote, MinProtocol = 1, MaxProtocol = 1, HostVersion = "test", Os = "linux", Arch = "x64" };

    private static async Task<Welcome> HelloAsync(Link link, X509Certificate2? certificate, Guid host, SslProtocols protocols = SslProtocols.Tls13)
    {
        using var channel = Channel(link, certificate, protocols);
        using var call = new HostLink.HostLinkClient(channel).Session(cancellationToken: Ct);
        await call.RequestStream.WriteAsync(new HostToNode { Seq = 1, Hello = Hello(host) }, Ct);
        (await call.ResponseStream.MoveNext(Ct)).ShouldBeTrue();
        return call.ResponseStream.Current.Welcome;
    }

    private static GrpcChannel Channel(Link link, X509Certificate2? certificate, SslProtocols protocols = SslProtocols.Tls13)
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = protocols,
                ClientCertificates = certificate is null ? null : new X509CertificateCollection { certificate },
                // The host pins the site CA (design D8); here: the server certificate must chain to it.
                RemoteCertificateValidationCallback = (_, server, _, _) => server is X509Certificate2 cert && link.Trusts(cert),
            },
        };
        return GrpcChannel.ForAddress(link.Address, new GrpcChannelOptions { HttpHandler = handler });
    }

    internal async Task<Link> LinkAsync(TimeSpan? failoverDelay = null, ILoggerFactory? loggers = null, TimeSpan? endWait = null)
    {
        var options = new HostingOptions { RemoteUrls = ["https://127.0.0.1:0"], FailoverDelay = failoverDelay ?? TimeSpan.FromHours(1) };
        options = options with { EndInstanceWait = endWait ?? options.EndInstanceWait };
        var hosts = new RemoteHostManager(options, _trust, TimeProvider.System, loggers ?? NullLoggerFactory.Instance);
        var server = new RemoteLinkServer(hosts, options, TimeProvider.System, NullLoggerFactory.Instance);
        await server.StartAsync(Ct);
        return new Link(server, hosts, _pki);
    }

    /// <summary>
    /// The server refused the client certificate. With TLS 1.3 it does so after the client finished its handshake, so the refusal
    /// reaches the client as a failed call or as an I/O error on its first write, whichever comes first.
    /// </summary>
    private static async Task RefusedAsync(Func<Task> hello)
    {
        var refused = await Should.ThrowAsync<Exception>(hello);
        (refused is RpcException or IOException).ShouldBeTrue($"{refused.GetType()}: {refused.Message}");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(until, "the condition did not become true in time");
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, Ct);
        }
    }

    internal sealed class Link(RemoteLinkServer server, RemoteHostManager hosts, TestPki pki) : IAsyncDisposable
    {
        public RemoteHostManager Hosts => hosts;

        public string Address => server.Addresses[0];

        public bool Trusts(X509Certificate2 certificate)
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(pki.Ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(certificate);
        }

        public async ValueTask DisposeAsync()
        {
            await server.StopAsync(CancellationToken.None);
            await server.DisposeAsync();
        }
    }
}
