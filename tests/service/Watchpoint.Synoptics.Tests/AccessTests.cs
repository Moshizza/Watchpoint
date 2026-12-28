using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Rights.Contracts;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal.Reading;
using Watchpoint.Testing.Async;
using Xunit;
using static Watchpoint.Synoptics.Tests.Harness;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Synoptics.Tests;

public sealed class AccessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void SYN_U_022_The_endpoints_only_read_and_need_the_right_to_view_devices()
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        app.MapSynopticsEndpoints();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).Cast<RouteEndpoint>().ToList();

        endpoints.Count.ShouldBe(11);

        // Reading never writes; the one write makes a background and is for those who change plans, from the configuration side.
        var job = endpoints.Single(e => e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains("POST"));
        job.Metadata.GetOrderedMetadata<PermissionRequirement>().Select(p => p.Permission.Value).ShouldBe(["config.synoptics.edit"]);
        job.Metadata.GetMetadata<OperationReadMarker>().ShouldBeNull();
        endpoints.Remove(job);
        foreach (var endpoint in endpoints)
        {
            endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.ShouldBe(["GET"]);

            // The definition of one smart symbol is for the editor only: who looks at a plan gets it with the plan.
            var editor = endpoint.RoutePattern.RawText!.EndsWith("/symbols/{id:guid}", StringComparison.Ordinal);
            (endpoint.Metadata.GetMetadata<OperationReadMarker>() is null).ShouldBe(editor, endpoint.DisplayName);

            // Plans need the right to view devices; tiles and symbols answer by the file's own rule, for editors too.
            var shared = endpoint.RoutePattern.RawText!.Contains("/tiles/", StringComparison.Ordinal) || endpoint.RoutePattern.RawText!.Contains("/symbols", StringComparison.Ordinal);
            endpoint.Metadata.GetOrderedMetadata<PermissionRequirement>().Select(p => p.Permission.Value).ShouldBe(shared ? [] : ["operate.devices.view"], endpoint.DisplayName);
        }
    }

    [Fact]
    public void SYN_U_118_Sight_is_what_rights_answer_and_an_administrator_sees_all()
    {
        var evaluator = new FakeEvaluator { Devices = [TestIds.Device(1)] };
        var sights = new RightsSights(evaluator, TimeProvider.System);
        var sight = sights.Of(Alice);

        sight.Sees(TestIds.Device(1)).ShouldBeTrue();
        sight.Sees(TestIds.Device(2)).ShouldBeFalse();
        sight.SeesLocation(TestIds.Location(1));
        sight.Covers(TestIds.Location(1));
        sight.Covers(null);
        sight.MayCommand(TestIds.Device(1), "lock.unlock");
        sight.Configures(TestIds.Location(1), change: true);
        sight.KnowsAsEditor(TestIds.Device(2));

        evaluator.Asked.ShouldBe(
        [
            ("operate.devices.view", new AuthorizationTarget.Location(TestIds.Location(1))),
            ("operate.devices.view", new AuthorizationTarget.WholeLocation(TestIds.Location(1))),
            ("operate.devices.view", new AuthorizationTarget.System()),
            ("commands.lock.unlock", new AuthorizationTarget.Device(TestIds.Device(1))),
            ("config.synoptics.edit", new AuthorizationTarget.WholeLocation(TestIds.Location(1))),
            ("config.synoptics.edit", new AuthorizationTarget.Device(TestIds.Device(2))),
        ]);
        var admin = sights.Of(Bob, administrator: true);
        admin.Sees(TestIds.Device(2)).ShouldBeTrue();
        admin.Configures(null, change: true).ShouldBeTrue();
    }

    [Fact]
    public async Task SYN_U_119_A_plan_file_is_read_by_its_sender_the_sites_configurators_and_who_may_open_a_plan_that_shows_it()
    {
        using var h = new Harness();
        var file = h.Files.Add(by: Bob);
        var plan = Plan(h.DoorElement(1));
        plan["canvas"]!["background"] = new System.Text.Json.Nodes.JsonObject { ["file"] = file.ToString(), ["kind"] = "image" };
        await h.ApplyAsync(1, Entry(plan));
        var info = (await h.Files.GetInfoAsync(FileId.From(file), Ct)).ShouldBeSuccess();
        var used = await h.Files.GetAsync(info.Id, Ct);
        var access = h.Get<PlanFileAccess>();
        ValueTask<bool> Reads(FakeSight sight) => access.MayReadAsync(info, used, Alice, sight, Ct);

        (await access.MayReadAsync(info, used, Bob, new FakeSight { Devices = [], Covered = [], Configured = [] }, Ct)).ShouldBeTrue("their own upload");
        (await Reads(new FakeSight { Devices = [], Covered = [], Configured = [] })).ShouldBeFalse();
        (await Reads(new FakeSight { Devices = [h.Door], Covered = [], Configured = [] })).ShouldBeTrue("they open the plan");
        (await Reads(new FakeSight { Devices = [], Covered = [], Configured = [null] })).ShouldBeTrue("they see the site's plan configuration");
        (await access.MayReadAsync(info, [], Alice, new FakeSight { Configured = [] }, Ct)).ShouldBeFalse("no published plan shows it");
    }

    [Fact]
    public async Task SYN_U_191_Tiles_come_with_a_plan_of_another_site_but_are_never_uploaded()
    {
        using var h = new Harness();
        IFileAccessPolicy Policy(string category) => h.Get<IEnumerable<IFileAccessPolicy>>().Single(p => p.Category == category);
        var (editor, viewer) = (new Person(true), new Person(false));

        (await Policy("synoptic.tiles").CanUploadAsync(null, editor, Ct)).ShouldBeFalse();
        (await Policy("synoptic.tiles").CanImportAsync(editor, Ct)).ShouldBeTrue();
        (await Policy("synoptic.plan").CanImportAsync(editor, Ct)).ShouldBeTrue();
        (await Policy("synoptic.tiles").CanImportAsync(viewer, Ct)).ShouldBeFalse();
        (await Policy("synoptic.plan").CanImportAsync(viewer, Ct)).ShouldBeFalse();
    }

    /// <summary>Somebody who may change plans, or only see them.</summary>
    private sealed class Person(bool edits) : Watchpoint.Api.Contracts.ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => Alice;

        public SessionId SessionId => default;

        public Watchpoint.Identity.Contracts.ClientKind ClientKind => Watchpoint.Identity.Contracts.ClientKind.Desktop;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(permission.Value == "config.synoptics.view" || (edits && permission.Value == "config.synoptics.edit"));

        public ValueTask<Watchpoint.Api.Contracts.IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();
    }
}

[Collection(Timed.Name)]
public sealed class OpeningTimingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SYN_U_120_Opening_a_plan_of_20000_elements_decides_the_rights_of_a_limited_user_once()
    {
        const int Count = 20_000;
        using var h = new Harness();
        var devices = Enumerable.Range(0, Count).Select(i => h.Registry.AddDevice(1000 + i, FakeTypes.Door, h.Floor)).ToList();
        h.Publish(Plan(), 1);
        await h.ApplyAsync(2, Entry(Plan([.. devices.Select((d, i) => h.DoorElement(i, d, x: i % 200 * 40))]), Watchpoint.Configuration.Contracts.EntryOperation.Update));
        var evaluator = new FakeEvaluator { Devices = [.. devices.Where((_, i) => i % 2 == 0)] };
        var sights = new RightsSights(evaluator, TimeProvider.System);
        var reader = h.Get<SynopticReader>();

        // The opening is measured, not the first call of its path.
        (await reader.GetAsync(PlanId, sights.Of(Alice), Ct)).ShouldBeSuccess();
        evaluator.Asked.Clear();
        var (scopes, lookups, reads, loads) = (evaluator.Scopes, evaluator.Lookups, h.Registry.DeviceReads, h.Store.Loads);

        var sight = sights.Of(Alice);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var opening = reader.GetAsync(PlanId, sight, Ct);
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        opening.IsCompleted.ShouldBeTrue("all of it ran on this thread, so all its memory is counted");
        var (plan, _) = (await opening).ShouldBeSuccess();
        (scopes, lookups, reads, loads) = (evaluator.Scopes - scopes, evaluator.Lookups - lookups, h.Registry.DeviceReads - reads, h.Store.Loads - loads);

        TestContext.Current.TestOutputHelper!.WriteLine(
            $"SYN-U-120: {allocated / Count} bytes for each element, {scopes} scopes, {evaluator.Asked.Count} decisions, {lookups} lookups, {reads} device reads, {loads} loads, {elapsed.TotalMilliseconds:F0} ms");
        plan["elements"]!.AsArray().Count.ShouldBe(Count / 2);

        // What rights decide and what is read are the same on every machine, the time is not (TST §4.7).
        scopes.ShouldBe(1, "the visible devices are decided once for the whole plan");
        evaluator.Asked.Count.ShouldBeLessThanOrEqualTo(2, "single decisions of rights, whatever the number of elements");
        lookups.ShouldBeLessThanOrEqualTo(Count + 1, "a lookup for each device, and the one that opens the plan");
        reads.ShouldBeLessThanOrEqualTo(Count + 1, "reads of devices");
        loads.ShouldBe(1, "loads of the document");
        allocated.ShouldBeLessThan(Count * 4_096L, "bytes allocated by the opening, about 2,744 for each element");
        if (Environment.GetEnvironmentVariable(TimingLimits.StrictVariable) == "1")
        {
            elapsed.ShouldBeLessThan(TimeSpan.FromMilliseconds(300));
        }
    }
}

internal sealed class FakeEvaluator : IRightsEvaluator
{
    public HashSet<DeviceId> Devices { get; init; } = [];

    /// <summary>Gets how often the visible devices were decided.</summary>
    public int Scopes { get; private set; }

    /// <summary>Gets how often a device was looked up in the visible ones.</summary>
    public int Lookups { get; private set; }

    public List<(string Permission, AuthorizationTarget Target)> Asked { get; } = [];

    public AuthorizationDecision Authorize(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now,
        Watchpoint.Identity.Contracts.ClientKind? client = null)
    {
        Asked.Add((permission.Value, target));
        return new AuthorizationDecision(false, GrantConstraints.None, "common.forbidden");
    }

    public Watchpoint.Rights.Contracts.IVisibleScope GetVisibleScope(UserId user, PermissionCode permission, DateTimeOffset now)
    {
        Scopes++;
        return new Scope(this);
    }

    public bool HasPermission(UserId user, PermissionCode permission, DateTimeOffset now) => false;

    public IReadOnlyList<PriorityScope> GetPriorityScopes(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

    public IReadOnlyList<GrantExplanation> Explain(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now) =>
        throw new NotSupportedException();

    private sealed class Scope(FakeEvaluator owner) : Watchpoint.Rights.Contracts.IVisibleScope
    {
        public bool Everything => false;

        public bool ContainsDevice(DeviceId id)
        {
            owner.Lookups++;
            return owner.Devices.Contains(id);
        }

        public IReadOnlySet<DeviceId> Devices => owner.Devices;

        public IReadOnlySet<LocationId> Locations => new HashSet<LocationId>();

        public DateTimeOffset ValidUntil => DateTimeOffset.MaxValue;

        public bool ContainsLocation(LocationId id) => false;
    }
}
