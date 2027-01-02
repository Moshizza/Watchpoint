using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Central;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Internal.Storage;
using Watchpoint.Federation.Protocol;
using Watchpoint.Host.Modules;
using Watchpoint.Kernel.Testing;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Federation;

/// <summary>The links to other sites, in the database (spec FED §4, §11).</summary>
[Trait("layer", "I")]
[Trait("spec", "FED")]
public sealed class FederationStorageTests(PostgresContainerFixture postgres) : Configuration.ModuleConfigTestBase(postgres)
{
    [Fact]
    public async Task FED_I_009_The_database_allows_one_link_between_two_sites_and_another_node_reads_what_one_wrote()
    {
        await using var node = await StartAsync("fed009", new StateModule(), new SchedulingModule(), new HistoryModule(), new EventsModule(), new AuditModule(), new IdentityModule(), new FederationModule());
        var databases = node.Services.GetRequiredService<IDbContextFactory<FederationDbContext>>();
        var links = node.Services.GetRequiredService<LinkStore>();
        using var other = new LinkStore(databases, Microsoft.Extensions.Logging.Abstractions.NullLogger<LinkStore>.Instance);
        var ca = node.Services.GetRequiredService<ISiteCertificateService>().GetCaCertificate().RawData;
        var site = Guid.CreateVersion7();
        LinkRecord Link(Guid peer) => new()
        {
            Id = Guid.CreateVersion7(),
            Name = "Plant",
            Role = (short)FederationRole.Central,
            Status = (short)FederationLinkStatus.Paired,
            Addresses = """["https://plant:7445"]""",
            PeerSiteId = peer,
            PeerName = "Plant",
            PeerCa = ca,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        var first = (await links.AddAsync(Link(site), Ct)).ShouldBeSuccess();
        first.Addresses.ShouldBe(["https://plant:7445"]);
        (await other.AddAsync(Link(site), Ct)).ShouldFailWith(FedErrors.LinkExistsCode);
        (await other.AddAsync(Link(Guid.CreateVersion7()), Ct)).ShouldBeSuccess();
        other.Find(first.Id).ShouldNotBeNull().PeerCa.ShouldBe(ca);

        // A revoked link leaves room for a new one; a change by what the other node saw before is refused.
        (await other.ChangeAsync(first.Id, first.Version, r =>
        {
            r.Status = (short)FederationLinkStatus.Revoked;
            r.RevokedAt = DateTimeOffset.UtcNow;
            return Kernel.Results.Result.Success();
        }, Ct)).ShouldBeSuccess().Version.ShouldBe(first.Version + 1);
        (await links.ChangeAsync(first.Id, first.Version, _ => Kernel.Results.Result.Success(), Ct)).ShouldFailWith("common.version.conflict");
        (await links.AddAsync(Link(site), Ct)).ShouldBeSuccess();

        // How a link stands: the newest session counts, and the sites below the child are kept when it is gone.
        var states = node.Services.GetRequiredService<LinkStates>();
        var link = links.All.Single(l => l.Peer!.Site.Value == site && l.Status == FederationLinkStatus.Paired).Id;
        await states.FailedAsync(link, 0, new Ending(FedErrors.LinkUnreachableCode, false, false), Ct);
        var older = (await states.BeginAsync(link, Ct))!.Value;
        var newer = (await states.BeginAsync(link, Ct))!.Value;
        newer.ShouldBe(older + 1);
        (await states.ConnectedAsync(link, older, "1.0", 1, TimeSpan.Zero, [], Ct)).ShouldBeFalse();
        (await states.ConnectedAsync(link, newer, "1.1", 1, TimeSpan.FromSeconds(-2), [site], Ct)).ShouldBeTrue();
        (await states.SeenAsync(link, newer, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(3), Ct)).ShouldBeTrue();
        var connected = (await states.ReadAsync(Ct)).ShouldHaveSingleItem();
        (connected.Connected, connected.Reason, connected.PeerVersion, connected.ClockDifference).ShouldBe((true, null, "1.1", TimeSpan.FromSeconds(3)));
        (await states.EndedAsync(link, newer, new Ending(FedErrors.LinkLostCode, true, true), Ct)).ShouldBeTrue();
        (await states.ReadAsync(Ct)).ShouldHaveSingleItem().Reason.ShouldBe(FedErrors.LinkLostCode);
        await states.FailedAsync(link, newer, new Ending(FedErrors.LinkUnreachableCode, false, false), Ct);
        (await states.ReadAsync(Ct)).ShouldHaveSingleItem().Reason.ShouldBe(FedErrors.LinkLostCode, "what the other site said stays");
        await states.FailedAsync(link, newer, new Ending(FedErrors.LinkSuspendedCode, false, true), Ct);
        (await states.ReadAsync(Ct)).ShouldHaveSingleItem().Reason.ShouldBe(FedErrors.LinkSuspendedCode);
        (await node.Services.GetRequiredService<LinkSessions>().SitesBelowAsync(Ct)).ShouldContain(site);

        // What was erased here, until the central has confirmed it.
        var child = Link(Guid.CreateVersion7());
        (child.Role, child.PairedAt) = ((short)FederationRole.Child, DateTimeOffset.UtcNow.AddDays(-1));
        var above = (await links.AddAsync(child, Ct)).ShouldBeSuccess();
        var erasures = node.Services.GetRequiredService<ErasureStore>();
        (await erasures.KeepAsync("h-1", Ct)).ShouldBe(1);
        await erasures.WithdrawAsync(above.Id, Ct);
        using var elsewhere = new ErasureStore(databases, links, TimeProvider.System);
        await elsewhere.ReadAsync(Ct);
        elsewhere.For(above).Select(e => e.Person).ShouldBe(["h-1", null]);
        (await elsewhere.ConfirmedAsync(above.Id, [.. elsewhere.For(above).Select(e => e.Id)], Ct)).ShouldBe(2);
        (await elsewhere.ConfirmedAsync(above.Id, [.. elsewhere.For(above).Select(e => e.Id)], Ct)).ShouldBe(0);
        await erasures.SweepAsync(Ct);
        erasures.For(above).Count.ShouldBe(2);
    }

    [Fact]
    public async Task FED_I_010_What_a_child_sends_is_stored_with_its_place_and_an_older_session_stores_nothing()
    {
        await using var node = await StartAsync("fed010", new StateModule(), new SchedulingModule(), new HistoryModule(), new EventsModule(), new AuditModule(), new IdentityModule(), new FederationModule());
        var databases = node.Services.GetRequiredService<IDbContextFactory<FederationDbContext>>();
        var links = node.Services.GetRequiredService<LinkStore>();
        var (site, now) = (Guid.CreateVersion7(), new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var link = (await links.AddAsync(new LinkRecord
        {
            Id = Guid.CreateVersion7(), Name = "Plant", Role = (short)FederationRole.Central, Status = (short)FederationLinkStatus.Paired, PeerSiteId = site, PeerName = "Plant",
            PeerCa = node.Services.GetRequiredService<ISiteCertificateService>().GetCaCertificate().RawData, CreatedAt = now,
        }, Ct)).ShouldBeSuccess();
        var states = node.Services.GetRequiredService<LinkStates>();
        var store = node.Services.GetRequiredService<ReceivedStore>();
        using var ends = new CancellationTokenSource();
        async Task<LinkSession> SessionAsync() => new(links.Find(link.Id)!, (await states.BeginAsync(link.Id, Ct))!.Value, new Hello(), ends) { Sites = new HashSet<Guid> { site } };
        Item Make<T>(string kind, Guid id, T document) =>
            new() { Kind = kind, Id = id.ToString("D"), At = now.ToUnixTimeMilliseconds(), SitePath = { site.ToString("D") }, Document = Google.Protobuf.ByteString.CopyFrom(Documents.Write(document)) };
        Item Event(Guid id, string kind) => Make(ItemKinds.Event, id, new EventDocument(id, kind, global::Watchpoint.History.Contracts.EventCategory.Device, global::Watchpoint.Model.Contracts.Severity.Normal, null, now, null, null, "events.title",
            new Dictionary<string, string>(), new Dictionary<string, Kernel.Values.WpValue>(), []));
        Item Alarm(Guid id, bool closed = false) => Make(ItemKinds.Alarm, id, new AlarmDocument(id, "raised", Guid.NewGuid(), "door.forced", null, global::Watchpoint.History.Contracts.AlarmHistoryState.Active, 500, 1, "alarms.title",
            new Dictionary<string, string>(), null, now.ToOffset(TimeSpan.FromHours(2)), now, null, null, null, closed ? now : null, null, null, null, 0, false));
        static Batch Batch(string log, ulong place, ulong end, params IEnumerable<Item> items) => new() { Upto = new Position { Log = log, Incarnation = "1", Position_ = place }, End = end, Items = { items } };
        async Task<Progress> StoreAsync(LinkSession session, Progress progress, Batch batch) => (await store.StoreAsync(session, progress, batch, Ct)).ShouldNotBeNull();

        var older = await SessionAsync();
        Guid[] ids = [.. Enumerable.Range(0, 500).Select(_ => Guid.CreateVersion7())];
        var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var at = await StoreAsync(older, Progress.Of(older.Number), Batch("log", 10, 500, Make(ItemKinds.SetBegin, Guid.NewGuid(), new SetDocument(ItemKinds.Alarm)), Alarm(first), Make(ItemKinds.SetEnd, Guid.NewGuid(), new SetDocument(ItemKinds.Alarm))));
        at = await StoreAsync(older, at, Batch("log", 400, 500, [.. ids.Take(300).Select(i => Event(i, "nul\0l")), Alarm(second)]));
        at = await StoreAsync(older, at, Batch("log", 500, 500, ids.Select(i => Event(i, "again"))));
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            (await db.Events.CountAsync(e => e.Kind == "null" && e.At == now, Ct)).ShouldBe(300);
            (await db.Events.CountAsync(Ct)).ShouldBe(500);
            (await db.Alarms.CountAsync(a => a.Open && !a.Held, Ct)).ShouldBe(2);
        }

        // Another node takes the link while this one still stores: the newer session goes on from what is there.
        var newer = await SessionAsync();
        (await store.StoreAsync(older, at, Batch("log", 600, 600, Event(Guid.NewGuid(), "late")), Ct)).ShouldBeNull();
        var place = (await store.PositionsAsync(link.Id, Ct)).ShouldHaveSingleItem();
        (place.Log, place.Incarnation, place.Position_).ShouldBe(("log", "1", 500UL));
        at = await StoreAsync(newer, Progress.Of(newer.Number), Batch("log", 500, 500, Make(ItemKinds.SetBegin, Guid.NewGuid(), new SetDocument(ItemKinds.Alarm)), Alarm(second), Make(ItemKinds.SetEnd, Guid.NewGuid(), new SetDocument(ItemKinds.Alarm))));
        at = await StoreAsync(newer, at, Batch("log", 501, 501, Make(ItemKinds.Removed, Guid.NewGuid(), new RemovedDocument(ItemKinds.Alarm, [second]))));
        var device = Guid.NewGuid();
        var model = new StateDocument(device, global::Watchpoint.Model.Contracts.OverallState.Normal, global::Watchpoint.Model.Contracts.OverallState.Normal, global::Watchpoint.Kernel.Values.Connectivity.Online, [], false, new Dictionary<string, PropertyDocument>(), [], now.ToOffset(TimeSpan.FromHours(-5)));
        at = await StoreAsync(newer, at, Batch("now", 1, 0, Make(ItemKinds.Location, device, new LocationDocument(device, null, Kernel.Text.LocalizedName.Of("Hall"), "room", 0)),
            Make(ItemKinds.Device, device, new DeviceDocument(device, "Door", "ac.door", "1.0.0", device, true, false)), Make(ItemKinds.State, device, model), Make(ItemKinds.PersonalLimit, device, new PersonalLimitDocument(30))));
        at = await StoreAsync(newer, at, Batch("now", 2, 0, Make(ItemKinds.State, device, model with { Overall = global::Watchpoint.Model.Contracts.OverallState.Alarm })));
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            (await db.Alarms.CountAsync(a => a.Open, Ct)).ShouldBe(0);
            (await db.States.SingleAsync(Ct)).Overall.ShouldBe((short)global::Watchpoint.Model.Contracts.OverallState.Alarm);
            (await db.ChildSites.SingleAsync(Ct)).PersonalDays.ShouldBe(30);
        }

        await StoreAsync(newer, at, Batch("now", 3, 0, Make(ItemKinds.Removed, Guid.NewGuid(), new RemovedDocument(ItemKinds.Device, [device]))));
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            ((await db.Devices.CountAsync(Ct)) + (await db.States.CountAsync(Ct))).ShouldBe(0);
        }
    }
}
