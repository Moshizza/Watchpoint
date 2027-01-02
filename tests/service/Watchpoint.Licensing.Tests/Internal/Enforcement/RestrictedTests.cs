using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Enforcement;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Watchpoint.Licensing.Tests.Internal.Validation;
using Watchpoint.Model.Documents;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Enforcement;

/// <summary>
/// What a restricted site refuses and what goes on (spec LIC §10), the same for every reason. What is never asked (events, alarms,
/// commands, video, backup…) is LIC-U-124; each kind of entry of a publish is LIC-U-071 and LIC-U-120.
/// </summary>
public sealed class RestrictedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<LicenceIssueKind> Kinds => [.. Reason.All.Select(r => r.Kind)];

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task LIC_U_067_Whatever_the_reason_a_restricted_site_configures_nothing_new_and_keeps_what_it_needs(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await ShouldBeOpenAsync(node);

        await reason.BeginAsync(node);
        await node.EvaluateAsync();
        await ShouldBeOpenAsync(node);

        site.Time.Advance(TimeSpan.FromDays(reason.Days) + TimeSpan.FromSeconds(1));
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
        await ShouldBeRestrictedAsync(node);

        await reason.RepairAsync(node);
        await node.EvaluateAsync();
        await ShouldBeOpenAsync(node);
    }

    private static async Task ShouldBeOpenAsync(SiteNode node)
    {
        (await PublishAsync(node, "registry.location", EntryOperation.Create, null, """{"name":"a"}""")).ShouldBeEmpty();
        Connect(node).IsSuccess.ShouldBeTrue();
        new HistoryWindowGuard(node.Guard, node.Clock).OldestShown.ShouldBeNull();
        new LicenceGate(node.Validator, node.Clock).ReportSchedulesPaused.ShouldBeFalse();
        await ShouldGoOnAsync(node);
    }

    private static async Task ShouldBeRestrictedAsync(SiteNode node)
    {
        (await PublishAsync(node, "registry.location", EntryOperation.Create, null, """{"name":"a"}""")).ShouldHaveSingleItem().Code.ShouldBe(ConfigurationErrors.LicenceRestricted);
        Connect(node).Error.Code.Value.ShouldBe(LicensingErrors.Restricted);
        new HistoryWindowGuard(node.Guard, node.Clock).OldestShown.ShouldBe(node.Clock.GetUtcNow() - HistoryWindowGuard.Shown);
        new LicenceGate(node.Validator, node.Clock).ReportSchedulesPaused.ShouldBeTrue();
        await ShouldGoOnAsync(node);
    }

    // Restricted or not: people sign in, are given rights and are told; a connection finds its system; a device comes back on after a repair.
    private static async Task ShouldGoOnAsync(SiteNode node)
    {
        (await PublishAsync(node, "identity.user", EntryOperation.Create, null, """{"login":"a"}""")).ShouldBeEmpty();
        (await PublishAsync(node, "rights.grants", EntryOperation.Update, """{"grants":[]}""", """{"grants":[1]}""")).ShouldBeEmpty();
        (await PublishAsync(node, "notifications.contact", EntryOperation.Update, """{"address":"a"}""", """{"address":"b"}""")).ShouldBeEmpty();
        (await PublishAsync(node, "integrations.connection", EntryOperation.Update, """{"host":"a"}""", """{"host":"b"}""")).ShouldBeEmpty();
        (await PublishAsync(node, "registry.device", EntryOperation.Update, """{"enabled":false}""", """{"enabled":true}""")).ShouldBeEmpty();
        var seats = new SeatGuard(node.Guard, () => new FakeSessionRegistry(), () => node.Usage);
        foreach (var client in new[] { ClientKind.Desktop, ClientKind.Web })
        {
            (await seats.AdmitAsync(Someone(), new ClientContext(client, "one"), AdmissionPhase.SignIn, Ct)).IsSuccess.ShouldBeTrue();
        }
    }

    private static Result Connect(SiteNode node) => new ConnectionGuard(node.Guard, () => []).Admit(
        new PackageInfo(PackageId.FromTrusted("vendor.p"), new SemVersion(1, 0, 0), PackageState.Active, "v", "c", "s", null, [], new LicenceRequirement("included", null), [],
            "inProcessAllowed", [], false, DateTimeOffset.UnixEpoch), "s");

    private static User Someone() => new(UserId.New(), "a", "A", null, null, "en", null, UserKind.Person, true, false, AuthSource.Local, null, null, null, null,
        new HashSet<ClientKind>(), [], null!, default!, null, false, null, null, 0);

    private static async Task<IReadOnlyList<Problem>> PublishAsync(SiteNode node, string type, EntryOperation operation, string? live, string next)
    {
        var reference = new ConfigObjectRef(type, Guid.CreateVersion7());
        var view = new View(live is null ? null : new ConfigDocument(reference, 1, Json(live)));
        var entry = new DraftEntry(Guid.CreateVersion7(), reference, operation, live is null ? null : 1, Json(next), node.Clock.GetUtcNow());
        return await new PublishGuard(node.Guard, node.Usage, node.Site.Classes, () => null).ProjectAsync([entry], view, Ct);
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private sealed class View(ConfigDocument? live) : IDraftView
    {
        public ValueTask<ConfigDocument?> GetLiveAsync(ConfigObjectRef reference, CancellationToken ct) => ValueTask.FromResult(live);

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
    }
}
