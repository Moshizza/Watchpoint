using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Internal.Storage;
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
}
