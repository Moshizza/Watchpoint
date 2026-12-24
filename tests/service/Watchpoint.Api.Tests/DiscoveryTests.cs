using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Makaretu.Dns;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Internal.Discovery;
using Xunit;

namespace Watchpoint.Api.Tests;

/// <summary>Node advertiser of site discovery (spec DSK §10).</summary>
public sealed class DiscoveryTests
{
    private static readonly IPAddress _lan = IPAddress.Parse("192.168.1.20");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DSK_U_028_Node_advertiser_publishes_service()
    {
        var socket = new FakeSocket();
        using var lifetime = new FakeLifetime();
        var time = new FakeTimeProvider();
        using var advertiser = new DnsSdAdvertiser(
            () => socket,
            () => [_lan],
            new FakeServer("https://+:8443", "http://localhost:5080"),
            lifetime,
            new SystemInfo(Guid.NewGuid(), "wp1", "production", "1.0.0", [], []),
            new SiteName("North campus"),
            time,
            NullLogger<DnsSdAdvertiser>.Instance);
        await advertiser.StartAsync(Ct);
        socket.Sent.Count.ShouldBe(0); // Nothing before the server listens.

        lifetime.Start();
        var first = Message(await socket.NextSentAsync(Ct));
        first.QR.ShouldBeTrue();
        first.AA.ShouldBeTrue();
        var pointer = first.Answers.OfType<PTRRecord>().Single();
        pointer.Name.ShouldBe(new DomainName("_watchpoint._tcp.local"));
        pointer.DomainName.ShouldBe(new DomainName("wp1._watchpoint._tcp.local"));
        var service = first.Answers.OfType<SRVRecord>().Single();
        service.Port.ShouldBe((ushort)8443);
        var txt = first.Answers.OfType<TXTRecord>().Single().Strings;
        txt.ShouldBe(["site=North campus", "node=wp1", "v=1"]);
        first.Answers.OfType<ARecord>().Single().Address.ShouldBe(_lan);
        first.Answers.OfType<ARecord>().Single().Name.ShouldBe(service.Target);

        // The second announcement one second later (RFC 6762 §8.3).
        Message(await SecondAnnouncementAsync(socket, time)).Answers.OfType<PTRRecord>().Count().ShouldBe(1);

        // A browser's PTR query is answered on the group, with SRV, TXT and A as additional records.
        socket.Receive(Query("_watchpoint._tcp.local", DnsType.PTR), new IPEndPoint(_lan, 5353));
        var answer = Message(await socket.NextSentAsync(Ct));
        socket.LastTarget.ShouldBeNull();
        answer.Answers.OfType<PTRRecord>().Single().DomainName.ShouldBe(new DomainName("wp1._watchpoint._tcp.local"));
        answer.AdditionalRecords.OfType<SRVRecord>().Single().Port.ShouldBe((ushort)8443);
        answer.AdditionalRecords.OfType<TXTRecord>().Single().Strings.ShouldContain("site=North campus");

        // A legacy unicast query (source port ≠ 5353) gets a unicast answer carrying its id and question.
        var legacy = Query("_services._dns-sd._udp.local", DnsType.PTR);
        legacy.Id = 4242;
        var querier = new IPEndPoint(IPAddress.Parse("192.168.1.30"), 49152);
        socket.Receive(legacy, querier);
        var unicast = Message(await socket.NextSentAsync(Ct));
        socket.LastTarget.ShouldBe(querier);
        unicast.Id.ShouldBe((ushort)4242);
        unicast.Questions.Single().Name.ShouldBe(new DomainName("_services._dns-sd._udp.local"));
        unicast.Answers.OfType<PTRRecord>().Single().DomainName.ShouldBe(new DomainName("_watchpoint._tcp.local"));

        // Other services' queries and garbage are ignored.
        socket.Receive(Query("_http._tcp.local", DnsType.PTR), new IPEndPoint(_lan, 5353));
        socket.ReceiveRaw([1, 2, 3], new IPEndPoint(_lan, 5353));
        socket.Receive(Query("wp1._watchpoint._tcp.local", DnsType.TXT), new IPEndPoint(_lan, 5353));
        var txtOnly = Message(await socket.NextSentAsync(Ct));
        txtOnly.Answers.ShouldHaveSingleItem().ShouldBeOfType<TXTRecord>();

        // Stopping says goodbye: the same records with a TTL of zero.
        await advertiser.StopAsync(Ct);
        var goodbye = Message(await socket.NextSentAsync(Ct));
        goodbye.Answers.ShouldNotBeEmpty();
        goodbye.Answers.ShouldAllBe(r => r.TTL == TimeSpan.Zero);
        socket.Disposed.ShouldBeTrue();
    }

    [Fact]
    public void DSK_U_028_Plain_HTTP_nodes_say_so_and_loopback_only_nodes_are_not_advertised()
    {
        DnsSdAdvertiser.MainEndpoint(["http://0.0.0.0:5080"]).ShouldBe((5080, false));
        DnsSdAdvertiser.MainEndpoint(["http://[::]:5080", "https://*:8443"]).ShouldBe((8443, true));
        DnsSdAdvertiser.MainEndpoint(["http://localhost:5080", "https://127.0.0.1:8443"]).ShouldBeNull();
        DnsSdResponder.TxtStrings(new DnsSdAdvert("wp1", "host", 5080, false, null, "1", [])).ShouldBe(["node=wp1", "v=1", "tls=0"]);

        // Names that are not DNS labels are made safe; the TXT data keeps the real node name.
        var odd = new DnsSdAdvert("wp1.plant", "WP1_Server", 8443, true, "Site", "1", []);
        DnsSdResponder.InstanceName(odd).ShouldBe(new DomainName(["wp1-plant", "_watchpoint", "_tcp", "local"]));
        DnsSdResponder.HostName(odd).ShouldBe(new DomainName("wp1-server.local"));
    }

    [Fact]
    public void DSK_U_028_Discovery_setting_defaults_to_on_except_in_containers()
    {
        static IConfiguration Config(string? value) => new ConfigurationBuilder()
            .AddInMemoryCollection(value is null ? [] : [new("Discovery:Enabled", value)])
            .Build();

        DiscoveryRegistration.IsEnabled(Config(null), inContainer: false).ShouldBeTrue();
        DiscoveryRegistration.IsEnabled(Config(null), inContainer: true).ShouldBeFalse();
        DiscoveryRegistration.IsEnabled(Config("false"), inContainer: false).ShouldBeFalse();
        DiscoveryRegistration.IsEnabled(Config("true"), inContainer: true).ShouldBeTrue();
    }

    [Fact]
    public async Task DSK_U_028_A_socket_that_cannot_open_disables_discovery_without_failing_the_node()
    {
        using var lifetime = new FakeLifetime();
        using var advertiser = new DnsSdAdvertiser(
            () => throw new SocketException((int)SocketError.AddressAlreadyInUse),
            () => [_lan],
            new FakeServer("https://+:8443"),
            lifetime,
            new SystemInfo(Guid.NewGuid(), "wp1", "production", "1.0.0", [], []),
            null,
            TimeProvider.System,
            NullLogger<DnsSdAdvertiser>.Instance);
        await advertiser.StartAsync(Ct);
        lifetime.Start();
        await (advertiser.ExecuteTask ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        advertiser.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task DSK_U_028_A_receive_failure_opens_the_socket_again_with_backoff()
    {
        var first = new FakeSocket();
        var second = new FakeSocket();
        var opens = new Queue<Func<IMulticastSocket>>(
        [
            () => first,
            () => throw new SocketException((int)SocketError.NetworkDown),
            () => second,
        ]);
        var time = new FakeTimeProvider();
        using var lifetime = new FakeLifetime();
        using var advertiser = new DnsSdAdvertiser(
            () => opens.Dequeue()(),
            () => [_lan],
            new FakeServer("https://+:8443"),
            lifetime,
            new SystemInfo(Guid.NewGuid(), "wp1", "production", "1.0.0", [], []),
            null,
            time,
            NullLogger<DnsSdAdvertiser>.Instance);
        await advertiser.StartAsync(Ct);
        lifetime.Start();
        await first.NextSentAsync(Ct);
        await SecondAnnouncementAsync(first, time); // Both announcements sent.

        // Windows' ConnectionReset (ICMP port unreachable) and an over-long datagram keep the socket.
        first.FailReceive(new SocketException((int)SocketError.ConnectionReset));
        first.FailReceive(new SocketException((int)SocketError.MessageSize));
        first.Receive(Query("_watchpoint._tcp.local", DnsType.PTR), new IPEndPoint(_lan, 5353));
        Message(await first.NextSentAsync(Ct)).Answers.OfType<PTRRecord>().Count().ShouldBe(1);

        // Any other failure closes it; a new one is opened (the first attempt fails too) and announced.
        first.FailReceive(new SocketException((int)SocketError.NetworkDown));
        var announced = second.NextSentAsync(Ct);
        while (!announced.IsCompleted)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(announced, Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, Ct));
        }

        Message(await announced).Answers.OfType<PTRRecord>().Count().ShouldBe(1);
        first.Disposed.ShouldBeTrue();
        opens.ShouldBeEmpty();
        second.Receive(Query("_watchpoint._tcp.local", DnsType.PTR), new IPEndPoint(_lan, 5353));
        Message(await second.NextSentAsync(Ct)).Answers.OfType<PTRRecord>().Count().ShouldBe(1);
        await advertiser.StopAsync(Ct);
        second.Disposed.ShouldBeTrue();
    }

    [Theory]
    [InlineData("000000000001000000000000C00C00010001")] // A name that points to itself.
    [InlineData("000000000001000000000000C0FF00010001")] // A pointer past the datagram.
    [InlineData("00000000FFFFFFFFFFFFFFFF")] // Huge counts, no records.
    [InlineData("000000000000000100000000016100002E000100000000FFFF00")] // A record longer than the datagram.
    public async Task DSK_U_028_A_malformed_datagram_does_not_stop_discovery(string hex)
    {
        var socket = new FakeSocket();
        var time = new FakeTimeProvider();
        using var lifetime = new FakeLifetime();
        using var advertiser = new DnsSdAdvertiser(
            () => socket,
            () => [_lan],
            new FakeServer("https://+:8443"),
            lifetime,
            new SystemInfo(Guid.NewGuid(), "wp1", "production", "1.0.0", [], []),
            null,
            time,
            NullLogger<DnsSdAdvertiser>.Instance);
        await advertiser.StartAsync(Ct);
        lifetime.Start();
        await socket.NextSentAsync(Ct);
        await SecondAnnouncementAsync(socket, time);

        socket.ReceiveRaw(Convert.FromHexString(hex), new IPEndPoint(_lan, 5353));
        socket.Receive(Query("_watchpoint._tcp.local", DnsType.PTR), new IPEndPoint(_lan, 5353));
        var answer = Message(await socket.NextSentAsync(Ct));
        answer.Answers.OfType<PTRRecord>().Single().TTL.ShouldBeGreaterThan(TimeSpan.Zero); // An answer, not a goodbye.
        await advertiser.StopAsync(Ct);
    }

    [Fact]
    public void DSK_U_028_Reading_a_query_takes_bounded_memory()
    {
        // One name of 4,000 labels: the library alone would take some 80 MB to read it.
        var datagram = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        while (datagram.Count < 8000)
        {
            datagram.AddRange([1, (byte)'a']);
        }

        datagram.AddRange([0, 0, 12, 0, 1]);
        byte[] bytes = [.. datagram];
        var before = GC.GetAllocatedBytesForCurrentThread();
        DnsSdQuery.Read(bytes).ShouldBeNull();
        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBeLessThan(100_000);

        // A query with a compressed second name and a known answer is still read: its questions.
        byte[] compressed = [0, 7, 0, 0, 0, 2, 0, 1, 0, 0, 0, 0, 1, (byte)'a', 5, (byte)'l', (byte)'o', (byte)'c', (byte)'a', (byte)'l', 0, 0, 1, 0, 1, 1, (byte)'b', 0xC0, 14, 0, 1, 0, 1, 1, 2, 3];
        var query = DnsSdQuery.Read(compressed).ShouldNotBeNull();
        query.Id.ShouldBe((ushort)7);
        query.Questions.Select(q => q.Name.ToString()).ShouldBe(["a.local", "b.local"]);
    }

    // The advertiser arms its one-second delay only after the first send returns, so a single Advance can come before the
    // timer exists and never fire it: advance until the second announcement goes out.
    private static async Task<byte[]> SecondAnnouncementAsync(FakeSocket socket, FakeTimeProvider time)
    {
        var next = socket.NextSentAsync(Ct);
        while (!next.IsCompleted)
        {
            time.Advance(DnsSdAdvertiser.AnnounceInterval);
            await Task.WhenAny(next, Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, Ct));
        }

        return await next;
    }

    private static Message Query(string name, DnsType type)
    {
        var query = new Message();
        query.Questions.Add(new Question { Name = new DomainName(name), Type = type });
        return query;
    }

    private static Message Message(byte[] datagram) => (Message)new Message().Read(datagram);

    private sealed class FakeSocket : IMulticastSocket
    {
        private readonly Channel<Func<(byte[], IPEndPoint)>> _incoming = Channel.CreateUnbounded<Func<(byte[], IPEndPoint)>>();
        private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>();

        public List<byte[]> Sent { get; } = [];

        public IPEndPoint? LastTarget { get; private set; }

        public bool Disposed { get; private set; }

        public void Receive(Message message, IPEndPoint from) => ReceiveRaw(message.ToByteArray(), from);

        public void ReceiveRaw(byte[] datagram, IPEndPoint from) => _incoming.Writer.TryWrite(() => (datagram, from));

        public void FailReceive(Exception exception) => _incoming.Writer.TryWrite(() => throw exception);

        public async Task<byte[]> NextSentAsync(CancellationToken ct) =>
            await _outgoing.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

        public ValueTask SendAsync(byte[] datagram, IPEndPoint? unicastTo, CancellationToken ct)
        {
            Sent.Add(datagram);
            LastTarget = unicastTo;
            _outgoing.Writer.TryWrite(datagram);
            return ValueTask.CompletedTask;
        }

        public async ValueTask<(byte[] Datagram, IPEndPoint From)> ReceiveAsync(CancellationToken ct) => (await _incoming.Reader.ReadAsync(ct))();

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeServer : IServer
    {
        public FakeServer(params string[] addresses)
        {
            var feature = new ServerAddressesFeature();
            foreach (var address in addresses)
            {
                feature.Addresses.Add(address);
            }

            Features.Set<IServerAddressesFeature>(feature);
        }

        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    private sealed class ServerAddressesFeature : IServerAddressesFeature
    {
        public ICollection<string> Addresses { get; } = [];

        public bool PreferHostingUrls { get; set; }
    }

    private sealed class FakeLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();

        public CancellationToken ApplicationStarted => _started.Token;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void Start() => _started.Cancel();

        public void StopApplication()
        {
        }

        public void Dispose() => _started.Dispose();
    }

    private sealed class SiteName(string name) : ISiteNameProvider
    {
        public string? GetSiteName() => name;
    }
}
