using System.Security.Cryptography.X509Certificates;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Pairing;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Time;

namespace Watchpoint.Federation.Tests;

public sealed class SessionTests
{
    private static readonly FederationOptions _listens = new() { Urls = ["https://127.0.0.1:0"] };

    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(FederationRole.Central)]
    [InlineData(FederationRole.Child)]
    public async Task FED_U_007_Two_sites_connect_whichever_of_them_dials(FederationRole listener)
    {
        await using var inviting = new TestSite("inviting", TimeProvider.System, options: _listens);
        await using var invited = Dialling("invited");
        await PairOverNetworkAsync(inviting, listener, invited);

        await ConnectedAsync(inviting);
        await ConnectedAsync(invited);
        var (here, there) = ((await inviting.ConnectionAsync(Ct))!, (await invited.ConnectionAsync(Ct))!);
        (here.Node, here.PeerVersion, here.Reason).ShouldBe(("inviting-1", "1.2.3", null));
        (there.Node, there.PeerVersion, there.Reason).ShouldBe(("invited-1", "1.2.3", null));
        here.ClockDifference!.Value.Duration().ShouldBeLessThan(TimeSpan.FromSeconds(10));

        // Only the central knows which sites are below it.
        var (central, child) = listener == FederationRole.Central ? (inviting, invited) : (invited, inviting);
        (await central.Sessions.SitesBelowAsync(Ct)).ShouldBe([central.Id.Value, child.Id.Value], ignoreOrder: true);
        (await child.Sessions.SitesBelowAsync(Ct)).ShouldBe([child.Id.Value]);
    }

    [Fact]
    public async Task FED_U_008_A_link_that_is_switched_off_or_ended_at_one_site_is_cut_at_once_and_the_other_one_knows_why()
    {
        await using var central = new TestSite("head-office", TimeProvider.System, options: _listens);
        await using var child = Dialling("plant");
        var id = await PairOverNetworkAsync(central, FederationRole.Central, child);
        await ConnectedAsync(central);
        await ConnectedAsync(child);

        (await central.Service.SuspendAsync(id, central.Admin, Ct)).ShouldBeSuccess();
        await DisconnectedAsync(central, FedErrors.LinkSuspendedCode);
        await DisconnectedAsync(child, FedErrors.LinkSuspendedCode);

        (await central.Service.ResumeAsync(id, central.Admin, Ct)).ShouldBeSuccess();
        await ConnectedAsync(child);
        await ConnectedAsync(central);

        (await child.Service.RevokeAsync(id, child.Admin, Ct)).ShouldBeSuccess();
        await DisconnectedAsync(central, FedErrors.LinkRevokedCode);
        await DisconnectedAsync(child, FedErrors.LinkRevokedCode);
    }

    [Fact]
    public async Task FED_U_009_The_addresses_are_tried_in_their_order_and_a_lost_link_comes_back()
    {
        await using var central = new TestSite("head-office", TimeProvider.System, options: _listens);
        await using var stranger = new TestSite("stranger", TimeProvider.System, options: _listens);
        await using var child = Dialling("plant");
        await stranger.InviteAsync(FederationRole.Central, Ct);
        await PairOverNetworkAsync(central, FederationRole.Central, child, ["https://127.0.0.1:1", stranger.Listener.Addresses[0]]);
        await ConnectedAsync(child);

        // The node that is called stops, and another one of the site takes its address.
        var port = new Uri(central.Listener.Addresses[0]).Port;
        await central.Listener.StopAsync(Ct);
        await SoonAsync(async () => (await child.ConnectionAsync(Ct))!.Connected.ShouldBeFalse());
        await using var second = new FederationListener(central.Links, central.Sessions, central.States, new FederationOptions { Urls = [$"https://127.0.0.1:{port}"] }, central.Certificates,
            () => central.Service, TimeProvider.System, NullLoggerFactory.Instance);
        await second.StartAsync(Ct);
        await ConnectedAsync(child);
        await ConnectedAsync(central);
    }

    [Fact]
    public async Task FED_U_010_Without_a_word_for_30_s_the_link_is_cut()
    {
        await using var pair = await PairAsync();
        var running = pair.RunCentral();
        await pair.SayAsync(pair.ChildHello());
        (await pair.FromCentral.ReadAsync(Ct))!.Hello.ShouldNotBeNull();
        await ConnectedAsync(pair.Central);

        for (var i = 0; i < 2; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(10));
        }

        await pair.SayAsync(new Envelope { Heartbeat = new Heartbeat { Now = Now } });
        await SoonAsync(async () =>
        {
            _clock.Advance(TimeSpan.FromMilliseconds(100));
            (await pair.ConnectionAsync())!.Connected.ShouldBeTrue();
        });
        running.IsCompleted.ShouldBeFalse();

        await SoonAsync(async () =>
        {
            _clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Yield();
            running.IsCompleted.ShouldBeTrue();
        });
        (await running).ShouldBe(new Ending(FedErrors.LinkSilentCode, true, false));
        (await pair.FromCentral.ReadAsync(Ct))!.Refused.Code.ShouldBe(FedErrors.LinkSilentCode);
        await DisconnectedAsync(pair.Central, FedErrors.LinkSilentCode);
    }

    [Fact]
    public async Task FED_U_076_Data_never_comes_back_to_a_site_over_others()
    {
        await using var pair = await PairAsync();
        var hello = pair.ChildHello();
        hello.Hello.Sites.Add(pair.Central.Id.Value.ToString("D"));
        var refused = pair.RunCentral();
        await pair.SayAsync(hello);
        (await refused).ShouldBe(new Ending(FedErrors.LoopDetectedCode, false, false));
        (await pair.FromCentral.ReadAsync(Ct))!.Refused.Code.ShouldBe(FedErrors.LoopDetectedCode);

        // Also when the ring is closed later, somewhere below the child.
        var running = pair.RunCentral();
        await pair.SayAsync(pair.ChildHello());
        await ConnectedAsync(pair.Central);
        var (own, third) = (pair.Child.Id.Value.ToString("D"), Guid.NewGuid());
        await pair.SayAsync(new Envelope { Sites = new Sites { Sites_ = { own, third.ToString("D") } } });
        await SoonAsync(async () => (await pair.Central.Sessions.SitesBelowAsync(Ct)).ShouldContain(third));
        running.IsCompleted.ShouldBeFalse();
        await pair.SayAsync(new Envelope { Sites = new Sites { Sites_ = { own, third.ToString("D"), pair.Central.Id.Value.ToString("D") } } });
        pair.ToCentral.Close();
        (await running).ShouldBe(new Ending(FedErrors.LoopDetectedCode, true, false));
    }

    [Fact]
    public async Task FED_U_077_Sites_of_other_versions_work_together_as_far_as_they_can()
    {
        await using var pair = await PairAsync();

        // No version in common, or none at all.
        foreach (var (protocol, oldest) in new[] { (9u, 7u), (0u, 0u) })
        {
            var hello = pair.ChildHello();
            (hello.Hello.Protocol, hello.Hello.OldestProtocol) = (protocol, oldest);
            var refused = pair.RunCentral();
            await pair.SayAsync(hello);
            (await refused).ShouldBe(new Ending(FedErrors.ProtocolUnsupportedCode, false, false));
            (await pair.FromCentral.ReadAsync(Ct))!.Refused.Code.ShouldBe(FedErrors.ProtocolUnsupportedCode);
        }

        // Something else than a greeting, and another site than the one of the link.
        var invalid = pair.RunCentral();
        await pair.SayAsync(new Envelope { Heartbeat = new Heartbeat() });
        (await invalid).Reason.ShouldBe(FedErrors.ProtocolInvalidCode);
        await pair.FromCentral.ReadAsync(Ct);
        var other = pair.ChildHello();
        other.Hello.SiteId = Guid.NewGuid().ToString("D");
        var mismatch = pair.RunCentral();
        await pair.SayAsync(other);
        (await mismatch).Reason.ShouldBe(FedErrors.PeerMismatchCode);
        await pair.FromCentral.ReadAsync(Ct);

        // A newer site that still speaks this version, without the fields that may miss and with a message nobody here knows.
        var newer = pair.ChildHello();
        (newer.Hello.Protocol, newer.Hello.OldestProtocol, newer.Hello.ProductVersion, newer.Hello.SiteName) = (9, 1, string.Empty, string.Empty);
        newer.Hello.Features.Add("something new");
        var running = pair.RunCentral();
        await pair.SayAsync(newer);
        await pair.SayAsync(Envelope.Parser.ParseFrom([0xFA, 0x3F, 0x02, 0x08, 0x01]));
        await pair.SayAsync(new Envelope { Batch = new Batch { Items = { new Item { Kind = "something new" } } } });
        await ConnectedAsync(pair.Central);
        running.IsCompleted.ShouldBeFalse();
        pair.ToCentral.Close();
        (await running).ShouldBe(new Ending(FedErrors.LinkLostCode, true, false));
    }

    [Fact]
    public async Task FED_U_077_A_request_of_a_kind_the_child_does_not_know_is_answered()
    {
        await using var pair = await PairAsync();
        var running = pair.RunChild();
        (await pair.ToCentral.ReadAsync(Ct))!.Hello.Sites.ShouldBe([pair.Child.Id.Value.ToString("D")]);
        await pair.FromCentral.WriteAsync(pair.CentralHello(), Ct);
        await pair.FromCentral.WriteAsync(new Envelope { Request = new Request { Id = "r1", Kind = "something new" } }, Ct);

        Envelope? answer;
        do
        {
            answer = await pair.ToCentral.ReadAsync(Ct);
        }
        while (answer?.BodyCase == Envelope.BodyOneofCase.Sites);
        (answer!.Response.Id, answer.Response.Error).ShouldBe(("r1", FedErrors.RequestUnsupportedCode));

        // The reason of the other site is shown to people: only what looks like one.
        await pair.FromCentral.WriteAsync(new Envelope { Refused = new Refused { Code = "Call <b>me</b>" } }, Ct);
        (await running).ShouldBe(new Ending(FedErrors.ProtocolInvalidCode, true, true));
    }

    [Fact]
    public async Task FED_U_078_Only_the_newest_session_of_a_link_writes_for_it()
    {
        await using var pair = await PairAsync();
        var first = pair.RunCentral();
        await pair.SayAsync(pair.ChildHello());
        await ConnectedAsync(pair.Central);
        var old = pair.Central.Sessions.Find(pair.Link)!;

        // The child dials another node of the central, which the first one does not know.
        var second = pair.Central.Node();
        await second.Links.ReloadAsync(Ct);
        var (to, from) = (new Wire(), new Wire());
        var newer = second.Sessions.RunAsync(second.Links.Find(pair.Link)!, to, from.WriteAsync, dials: false, Ct);
        await to.WriteAsync(pair.ChildHello(), Ct);
        await SoonAsync(async () => (await pair.ConnectionAsync())!.Node.ShouldBe("head-office-2"));

        second.Sessions.Find(pair.Link)!.Number.ShouldBe(old.Number + 1);
        (await pair.Central.States.EndedAsync(pair.Link, old.Number, new Ending(FedErrors.LinkLostCode, true, false), Ct)).ShouldBeFalse();
        pair.ToCentral.Close();
        await first;
        var now = (await pair.ConnectionAsync())!;
        (now.Connected, now.Node).ShouldBe((true, "head-office-2"));
        to.Close();
        await newer;
    }

    [Fact]
    public void FED_U_079_The_protocol_keeps_every_published_message_and_field()
    {
        var published = FileDescriptorSet.Parser.ParseFrom(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "descriptors", "federation.pb"))).File.ShouldHaveSingleItem();
        var current = FileDescriptorProto.Parser.ParseFrom(FederationReflection.Descriptor.SerializedData);
        static IEnumerable<string> Lines(FileDescriptorProto file) =>
        [
            .. file.MessageType.SelectMany(m => m.Field.Select(f => $"{file.Package}.{m.Name}.{f.Name} = {f.Number}: {f.Label} {f.Type} {f.TypeName}{(f.HasOneofIndex ? " oneof" : string.Empty)}")),
            .. file.Service.SelectMany(s => s.Method.Select(m => $"{file.Package}.{s.Name}.{m.Name}: {m.ClientStreaming} {m.InputType} {m.ServerStreaming} {m.OutputType}")),
        ];
        Lines(published).Count().ShouldBeGreaterThan(40);
        Lines(published).Except(Lines(current)).ShouldBeEmpty("a site of an older release would read something else");
    }

    [Fact]
    public async Task FED_U_080_The_difference_of_the_clocks_is_measured_and_followed()
    {
        await using var pair = await PairAsync();
        var hello = pair.ChildHello();
        hello.Hello.Now = Now - 90_000;
        var running = pair.RunCentral();
        await pair.SayAsync(hello);
        await ConnectedAsync(pair.Central);
        (await pair.ConnectionAsync())!.ClockDifference.ShouldBe(TimeSpan.FromSeconds(-90));

        // Somebody sets it right; the next sign of life says so.
        await pair.SayAsync(new Envelope { Heartbeat = new Heartbeat { Now = Now } });
        await SoonAsync(async () =>
        {
            _clock.Advance(TimeSpan.FromMilliseconds(500));
            (await pair.ConnectionAsync())!.ClockDifference!.Value.Duration().ShouldBeLessThan(TimeSpan.FromSeconds(30));
        });
        pair.ToCentral.Close();
        await running;
    }

    [Fact]
    public async Task FED_U_081_Nobody_opens_a_session_without_the_certificate_of_a_link()
    {
        await using var central = new TestSite("head-office", TimeProvider.System, options: _listens);
        await central.InviteAsync(FederationRole.Central, Ct);
        var ca = central.Certificates.GetCaCertificate().RawData;
        using var handler = new SocketsHttpHandler
        {
            SslOptions = new() { RemoteCertificateValidationCallback = (_, server, _, _) => LinkTrust.IsListener((X509Certificate2)server!, ca, DateTimeOffset.UtcNow) },
        };
        using var channel = GrpcChannel.ForAddress(central.Listener.Addresses[0], new GrpcChannelOptions { HttpHandler = handler });
        using var call = new SiteLink.SiteLinkClient(channel).Session(cancellationToken: Ct);
        (await Should.ThrowAsync<RpcException>(() => call.ResponseStream.MoveNext(Ct))).StatusCode.ShouldBe(StatusCode.Unauthenticated);
    }

    [Fact]
    public async Task FED_U_087_An_attempt_that_failed_writes_over_no_session_and_silence_over_no_word()
    {
        await using var pair = await PairAsync();
        var (states, link) = (pair.Central.States, pair.Link);
        var unreachable = new Ending(FedErrors.LinkUnreachableCode, false, false);
        var first = (await states.BeginAsync(link, Ct))!.Value;
        await states.ConnectedAsync(link, first, "1", 1, TimeSpan.Zero, [], Ct);

        // A refused second call, and a node that no longer has the lease.
        await states.FailedAsync(link, await states.LastAsync(link, Ct), new Ending(FedErrors.ProtocolInvalidCode, false, false), Ct);
        await states.FailedAsync(link, first - 1, unreachable, Ct);
        (await pair.ConnectionAsync())!.Connected.ShouldBeTrue();

        // The other site ended the link, and its port is closed from then on.
        await states.EndedAsync(link, first, new Ending(FedErrors.LinkRevokedCode, true, true), Ct);
        await states.FailedAsync(link, first, unreachable, Ct);
        (await pair.ConnectionAsync())!.Reason.ShouldBe(FedErrors.LinkRevokedCode);
        await states.FailedAsync(link, first, new Ending(FedErrors.LinkSuspendedCode, false, true), Ct);
        (await pair.ConnectionAsync())!.Reason.ShouldBe(FedErrors.LinkSuspendedCode);

        // What this site had against a session is over when the next attempt finds nobody.
        await states.EndedAsync(link, first, new Ending(FedErrors.LinkSuspendedCode, true, false), Ct);
        await states.FailedAsync(link, first, unreachable, Ct);
        (await pair.ConnectionAsync())!.Reason.ShouldBe(FedErrors.LinkUnreachableCode);

        // A node died with its session: nobody else says so.
        var second = (await states.BeginAsync(link, Ct))!.Value;
        await states.ConnectedAsync(link, second, "1", 1, TimeSpan.Zero, [], Ct);
        _clock.Advance(TimeSpan.FromMinutes(2));
        await states.FailedAsync(link, second, unreachable, Ct);
        using var db = pair.Central.Database();
        db.LinkStates.Single().Connected.ShouldBeFalse();
    }

    [Fact]
    public async Task FED_U_092_Sites_that_come_right_behind_the_greeting_are_stored()
    {
        await using var pair = await PairAsync();
        var third = Guid.NewGuid();
        var running = pair.RunCentral();
        await pair.SayAsync(pair.ChildHello());
        await pair.SayAsync(new Envelope { Sites = new Sites { Sites_ = { pair.Child.Id.Value.ToString("D"), third.ToString("D") } } });
        await SoonAsync(async () =>
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
            using var db = pair.Central.Database();
            (db.LinkStates.SingleOrDefault()?.Sites ?? "").ShouldContain(third.ToString("D"));
        });
        pair.ToCentral.Close();
        await running;
    }

    [Fact]
    public async Task FED_U_088_A_slow_database_or_none_ends_no_link()
    {
        await using var pair = await PairAsync();
        var (reached, stored) = (new TaskCompletionSource(), new TaskCompletionSource());
        pair.Central.Receiver.OnMessage = async (_, _) =>
        {
            reached.TrySetResult();
            await stored.Task;
        };
        var running = pair.RunCentral();
        await pair.SayAsync(pair.ChildHello());
        await ConnectedAsync(pair.Central);

        // Away: what the child says about its sites counts all the same, and is stored later.
        pair.Central.DatabaseFails = true;
        var third = Guid.NewGuid();
        await pair.SayAsync(new Envelope { Sites = new Sites { Sites_ = { pair.Child.Id.Value.ToString("D"), third.ToString("D") } } });
        await pair.SayAsync(new Envelope { Batch = new Batch() });
        await reached.Task.WaitAsync(Ct);
        _clock.Advance(TimeSpan.FromSeconds(10));
        pair.Central.DatabaseFails = false;
        (await pair.Central.Sessions.SitesBelowAsync(Ct)).ShouldContain(third);
        await SoonAsync(async () =>
        {
            _clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Yield();
            using var db = pair.Central.Database();
            db.LinkStates.Single().Sites.ShouldContain(third.ToString("D"));
        });

        // Slow: this site is at work on one message for minutes and reads none.
        for (var i = 0; i < 12; i++)
        {
            var seen = (await pair.ConnectionAsync())!;
            seen.Connected.ShouldBeTrue();
            _clock.Advance(TimeSpan.FromSeconds(10));
            await SoonAsync(() =>
            {
                using var db = pair.Central.Database();
                db.LinkStates.Single().SeenAt.ShouldBe(_clock.GetUtcNow());
                return Task.CompletedTask;
            });
        }

        running.IsCompleted.ShouldBeFalse();
        stored.SetResult();
        pair.ToCentral.Close();
        (await running).ShouldBe(new Ending(FedErrors.LinkLostCode, true, false));
    }

    [Fact]
    public async Task FED_U_089_A_link_that_another_node_deleted_gets_no_session_and_what_comes_from_outside_is_cleaned()
    {
        await using var pair = await PairAsync();
        var hello = pair.ChildHello();
        hello.Hello.ProductVersion = "1.2\n3600 all is well\u202e";
        var running = pair.RunCentral();
        await pair.SayAsync(hello);
        await ConnectedAsync(pair.Central);
        (await pair.ConnectionAsync())!.PeerVersion.ShouldBe("1.23600alliswell");
        pair.ToCentral.Close();
        await running;

        using (var db = pair.Central.Database())
        {
            db.Links.Where(l => l.Id == pair.Link.Value).ExecuteDelete();
        }

        var late = pair.RunCentral();
        await pair.SayAsync(pair.ChildHello());
        (await late.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBe(new Ending(FedErrors.LinkRevokedCode, false, false));
    }

    [Fact]
    public async Task FED_U_090_Reading_never_waits_for_writing_and_a_link_that_ends_at_once_is_not_dialled_at_once()
    {
        await using var pair = await PairAsync();

        // The central asks and asks, and takes no answer.
        var (to, taken) = (new Wire(), 0);
        var running = pair.Child.Sessions.RunAsync(pair.Child.Links.Find(pair.Link)!, to, (_, ct) => taken++ == 0 ? Task.CompletedTask : new TaskCompletionSource().Task.WaitAsync(ct), dials: true, Ct);
        await to.WriteAsync(pair.CentralHello(), Ct);
        for (var i = 0; i < 1_200; i++)
        {
            await to.WriteAsync(new Envelope { Request = new Request { Id = $"{i}", Kind = "something new" } }, Ct);
        }

        await SoonAsync(async () =>
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
            running.IsCompleted.ShouldBeTrue();
        });
        (await running).ShouldBe(new Ending(FedErrors.ProtocolInvalidCode, true, false));

        LinkDialer.Failures(5, TimeSpan.FromSeconds(2)).ShouldBe(6);
        LinkDialer.Failures(5, LinkDialer.Steady).ShouldBe(0);
        LinkDialer.Pause(0).ShouldBeLessThan(TimeSpan.FromSeconds(2));
        LinkDialer.Pause(7).ShouldBeGreaterThan(TimeSpan.FromSeconds(40));
    }

    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private static TestSite Dialling(string name) =>
        new(name, TimeProvider.System, new PairingClient(TimeProvider.System, NullLogger<PairingClient>.Instance));

    /// <summary>Pairs over the real port of the inviting site; the other one dials from then on.</summary>
    private static async Task<Kernel.Ids.FederationLinkId> PairOverNetworkAsync(TestSite inviting, FederationRole role, TestSite invited, IReadOnlyList<string>? before = null)
    {
        var (link, text) = await inviting.InviteAsync(role, Ct);
        await inviting.Listener.StartAsync(Ct);
        var invitation = invited.Service.Read(text).ShouldBeSuccess();
        var reachable = (invitation with { Addresses = [.. before ?? [], .. inviting.Listener.Addresses] }).Write();
        invited.First.Dialer.Start();
        (await invited.Service.AcceptAsync(reachable, "a link", LinkTrust.Fingerprint(invitation.Ca), invited.Admin, Ct)).ShouldBeSuccess();
        await DisconnectedAsync(invited, FedErrors.LinkUnconfirmedCode);
        (await inviting.Service.ConfirmAsync(link.Id, invited.Fingerprint, inviting.Admin, Ct)).ShouldBeSuccess();

        return link.Id;
    }

    private async Task<Pair> PairAsync()
    {
        var (central, child) = (new TestSite("head-office", _clock), new TestSite("plant", _clock));
        var (link, text) = await central.InviteAsync(FederationRole.Central, Ct, child);
        (await child.Service.AcceptAsync(text, "a link", central.Fingerprint, child.Admin, Ct)).ShouldBeSuccess();
        (await central.Service.ConfirmAsync(link.Id, child.Fingerprint, central.Admin, Ct)).ShouldBeSuccess();
        return new Pair(central, child, link.Id);
    }

    private static Task ConnectedAsync(TestSite site) => SoonAsync(async () => ((await site.ConnectionAsync(Ct))?.Connected).ShouldBe(true));

    private static Task DisconnectedAsync(TestSite site, string reason) => SoonAsync(async () =>
    {
        var connection = await site.ConnectionAsync(Ct);
        (connection?.Connected, connection?.Reason).ShouldBe((false, reason));
    });

    private static Task SoonAsync(Func<Task> check) => Eventually.UntilAsync(async () =>
    {
        try
        {
            await check();
            return true;
        }
        catch (ShouldAssertException)
        {
            return false;
        }
    }, ct: Ct);

    /// <summary>A paired central and child; a test plays one of them.</summary>
    private sealed class Pair(TestSite central, TestSite child, Kernel.Ids.FederationLinkId link) : IAsyncDisposable
    {
        public TestSite Central => central;

        public TestSite Child => child;

        public Kernel.Ids.FederationLinkId Link => link;

        public Wire ToCentral { get; private set; } = new();

        public Wire FromCentral { get; private set; } = new();

        public Task<Ending> RunCentral()
        {
            (ToCentral, FromCentral) = (new Wire(), new Wire());
            return Central.Sessions.RunAsync(Central.Links.Find(Link)!, ToCentral, FromCentral.WriteAsync, dials: false, Ct);
        }

        public Task<Ending> RunChild() => Child.Sessions.RunAsync(Child.Links.Find(Link)!, FromCentral, ToCentral.WriteAsync, dials: true, Ct);

        public Task SayAsync(Envelope message) => ToCentral.WriteAsync(message, Ct);

        public Task<FederationConnection?> ConnectionAsync() => Central.ConnectionAsync(Ct);

        public Envelope ChildHello() => Hello(Child, [Child.Id.Value]);

        public Envelope CentralHello() => Hello(Central, []);

        public async ValueTask DisposeAsync()
        {
            ToCentral.Close();
            FromCentral.Close();
            await Central.DisposeAsync();
            await Child.DisposeAsync();
        }

        private Envelope Hello(TestSite site, Guid[] sites) =>
            new() { Hello = Internal.Session.Handshake.Hello(site.Links.Find(Link)!, site.First.Site, sites, [], site.Time.GetUtcNow()) };
    }
}
