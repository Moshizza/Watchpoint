using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Adapters;
using Xunit;

namespace Watchpoint.Rights.Tests;

/// <summary>Who may change which configuration (spec RGT §6.2).</summary>
[Trait("layer", "U")]
[Trait("spec", "RGT")]
public sealed class ConfigurationAuthorizerTests : IDisposable
{
    private const string Edit = "config.registry.edit";
    private const string Location = "registry.location";
    private const string Device = "registry.device";
    private const string Server = "registry.server";
    private const string Link = "registry.link";

    private readonly Harness _h = new();
    private readonly ConfigurationAuthorizer _authorizer;

    public ConfigurationAuthorizerTests() => _authorizer = new ConfigurationAuthorizer(_h.Evaluator, _h.Catalogue, _h.Registry, _h.Time);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task RGT_U_096_A_change_needs_a_grant_for_the_place_before_and_after()
    {
        var user = await UserAsync(new GrantScope(LocationsSubtree: [_h.BuildingA]));

        // In the own building: change, move within it, add, delete.
        (await MayAsync(user, DeviceEntry(_h.DoorA1, _h.Floor1))).ShouldBeTrue();
        (await MayAsync(user, DeviceEntry(_h.DoorA1, _h.BuildingA))).ShouldBeTrue();
        (await MayAsync(user, DeviceEntry(TestIds.Device(90), _h.Floor1, EntryOperation.Create))).ShouldBeTrue();
        (await MayAsync(user, Delete(Device, _h.DoorA1.Value))).ShouldBeTrue();

        // Out of it, into it, and elsewhere.
        (await MayAsync(user, DeviceEntry(_h.DoorA1, _h.BuildingB))).ShouldBeFalse();
        (await MayAsync(user, DeviceEntry(_h.DoorB, _h.BuildingA))).ShouldBeFalse();
        (await MayAsync(user, DeviceEntry(_h.DoorB, _h.BuildingB))).ShouldBeFalse();
        (await MayAsync(user, DeviceEntry(TestIds.Device(90), _h.BuildingB, EntryOperation.Create))).ShouldBeFalse();
        (await MayAsync(user, Delete(Device, _h.DoorB.Value))).ShouldBeFalse();
        (await MayAsync(user, Delete(Device, TestIds.Device(90).Value))).ShouldBeFalse("nobody knows where it was");

        // Locations: the own one, one below it, and neither the site nor a move to the other building.
        (await MayAsync(user, LocationEntry(_h.BuildingA.Value, _h.Root.Value))).ShouldBeTrue();
        (await MayAsync(user, LocationEntry(Guid.NewGuid(), _h.Floor1.Value, EntryOperation.Create))).ShouldBeTrue();
        (await MayAsync(user, LocationEntry(_h.Floor1.Value, _h.BuildingB.Value))).ShouldBeFalse();
        (await MayAsync(user, LocationEntry(_h.Root.Value, null))).ShouldBeFalse();
        (await MayAsync(user, LocationEntry(Guid.NewGuid(), _h.Root.Value, EntryOperation.Create))).ShouldBeFalse();
        (await MayAsync(user, LocationEntry(Guid.NewGuid(), null, EntryOperation.Create))).ShouldBeFalse();

        // The fake registry puts every server at the site's root.
        (await MayAsync(user, Entry(Server, _h.Server1.Value, new { locationId = _h.BuildingA.Value }))).ShouldBeFalse();
        (await MayAsync(user, Entry(Server, Guid.NewGuid(), new { locationId = _h.BuildingA.Value }, EntryOperation.Create))).ShouldBeTrue();
        (await MayAsync(user, Entry(Server, Guid.NewGuid(), new { locationId = "?" }, EntryOperation.Create))).ShouldBeFalse();
    }

    [Fact]
    public async Task RGT_U_097_A_grant_for_some_devices_changes_those_devices_only()
    {
        // Each covers DoorA1 or CameraA, both in building A, but not the building.
        foreach (var (scope, device, at) in new[]
        {
            (new GrantScope(Devices: [_h.DoorA1]), _h.DoorA1, _h.Floor1),
            (new GrantScope(TagsAny: [_h.TagFront]), _h.DoorA1, _h.Floor1),
            (new GrantScope(LocationsSubtree: [_h.BuildingA], Categories: [Watchpoint.Model.Documents.Category.Video]), _h.CameraA, _h.BuildingA),
        })
        {
            var user = await UserAsync(scope);
            _h.Evaluator.Authorize(user, PermissionCode.FromTrusted(Edit), new AuthorizationTarget.Location(at), _h.Now).Allowed.ShouldBeTrue("they see the location");
            (await MayAsync(user, DeviceEntry(device, at))).ShouldBeTrue();
            (await MayAsync(user, DeviceEntry(device, _h.Root))).ShouldBeFalse();
            (await MayAsync(user, DeviceEntry(TestIds.Device(90), at, EntryOperation.Create))).ShouldBeFalse();
            (await MayAsync(user, LocationEntry(_h.BuildingA.Value, _h.Root.Value))).ShouldBeFalse();
            (await MayAsync(user, Delete(Location, at.Value))).ShouldBeFalse();
            (await MayAsync(user, LocationEntry(Guid.NewGuid(), at.Value, EntryOperation.Create))).ShouldBeFalse();

            // Another tag could take the device out of the grant.
            (await MayAsync(user, Entry(Device, device.Value, new { locationId = at.Value, tags = Array.Empty<Guid>() }))).ShouldBeFalse();
        }

        var whole = await UserAsync(new GrantScope(LocationsSubtree: [_h.BuildingA]));
        (await MayAsync(whole, Entry(Device, _h.DoorA1.Value, new { locationId = _h.Floor1.Value, tags = Array.Empty<Guid>() }))).ShouldBeTrue();
    }

    [Fact]
    public async Task RGT_U_098_A_location_created_in_the_draft_is_where_its_parent_is()
    {
        var user = await UserAsync(new GrantScope(LocationsSubtree: [_h.BuildingA]));
        Guid wing = Guid.NewGuid(), room = Guid.NewGuid(), elsewhere = Guid.NewGuid(), loop = Guid.NewGuid();
        var draft = new View(
            LocationEntry(room, wing, EntryOperation.Create), LocationEntry(wing, _h.BuildingA.Value, EntryOperation.Create),
            LocationEntry(elsewhere, _h.BuildingB.Value, EntryOperation.Create), LocationEntry(loop, loop, EntryOperation.Create));

        (await MayAsync(user, DeviceEntry(TestIds.Device(90), LocationId.From(room), EntryOperation.Create), draft)).ShouldBeTrue();
        (await MayAsync(user, draft.Entries.First(), draft)).ShouldBeTrue();
        (await MayAsync(user, DeviceEntry(_h.DoorA1, LocationId.From(room)), draft)).ShouldBeTrue();
        (await MayAsync(user, DeviceEntry(_h.DoorA1, LocationId.From(elsewhere)), draft)).ShouldBeFalse();
        (await MayAsync(user, DeviceEntry(_h.DoorA1, LocationId.From(loop)), draft)).ShouldBeFalse();
        (await MayAsync(user, DeviceEntry(_h.DoorA1, LocationId.New()), draft)).ShouldBeFalse("a location nobody knows");
    }

    [Fact]
    public async Task RGT_U_099_Links_need_both_devices_and_what_has_no_place_a_site_wide_grant()
    {
        var link = LinkId.New();
        _h.Registry.Links.Add(new DeviceLink(link, LinkKind.CameraViews, _h.CameraA, _h.DoorB, 1));
        var limited = await UserAsync(new GrantScope(LocationsSubtree: [_h.BuildingA]));
        var site = await UserAsync(GrantScope.All);

        (await MayAsync(limited, LinkEntry(Guid.NewGuid(), _h.CameraA, _h.DoorA1, EntryOperation.Create))).ShouldBeTrue();
        (await MayAsync(limited, LinkEntry(Guid.NewGuid(), _h.CameraA, _h.DoorB, EntryOperation.Create))).ShouldBeFalse();
        (await MayAsync(limited, LinkEntry(link.Value, _h.CameraA, _h.DoorA1))).ShouldBeFalse();
        (await MayAsync(limited, Delete(Link, link.Value))).ShouldBeFalse();
        (await MayAsync(site, Delete(Link, link.Value))).ShouldBeTrue();

        foreach (var type in new[] { "registry.site", "registry.tag", "registry.tagFamily", "registry.customField" })
        {
            (await MayAsync(limited, Entry(type, Guid.NewGuid(), new { }, EntryOperation.Create))).ShouldBeFalse(type);
            (await MayAsync(site, Entry(type, Guid.NewGuid(), new { }, EntryOperation.Create))).ShouldBeTrue(type);
        }
    }

    [Fact]
    public async Task RGT_U_149_The_check_of_a_link_reads_no_device_however_many_there_are()
    {
        var user = await UserAsync(new GrantScope(LocationsSubtree: [_h.BuildingA]));
        for (var n = 0; n < 200; n++)
        {
            _h.Registry.AddDevice(1_000 + n, _h.BuildingA, _h.Server1, TypeId.FromTrusted("ac.door"));
            _h.Registry.Links.Add(new DeviceLink(LinkId.New(), LinkKind.CameraViews, _h.CameraA, n % 2 == 0 ? _h.DoorA1 : _h.DoorB, 1));
        }

        // What the evaluator reads for itself is read before.
        _h.Registry.Raise();
        (await MayAsync(user, DeviceEntry(_h.DoorA1, _h.BuildingA))).ShouldBeTrue();
        var direct = new RegistryWriteAuthorizer(_h.Evaluator, _h.Registry, _h.Time);
        var before = _h.Registry.DevicesRead;

        foreach (var link in _h.Registry.Links)
        {
            (await MayAsync(user, Delete(Link, link.Id.Value))).ShouldBe(link.To == _h.DoorA1);
            direct.MayApply(user, new RegistryChangeBatch([new RegistryChange.DeleteLink(link.Id)])).ShouldBe(link.To == _h.DoorA1);
        }

        // A link that only the draft holds is not live: the devices its entry names decide.
        foreach (var (to, allowed) in new[] { (_h.DoorA1, true), (_h.DoorB, false) })
        {
            var created = LinkEntry(Guid.NewGuid(), _h.CameraA, to, EntryOperation.Create);
            (await MayAsync(user, created, new View(created))).ShouldBe(allowed);
            (await MayAsync(user, LinkEntry(created.Ref.Id, _h.CameraA, _h.DoorA1), new View(created))).ShouldBeTrue();
            (await MayAsync(user, Delete(Link, created.Ref.Id), new View(created))).ShouldBeFalse();
        }

        (_h.Registry.DevicesRead - before).ShouldBe(0);
    }

    [Fact]
    public async Task RGT_U_100_The_grants_decide_who_holds_a_configuration_permission()
    {
        var limited = await UserAsync(new GrantScope(LocationsSubtree: [_h.BuildingA]));
        (await AllowedAsync(limited, Edit)).ShouldBeTrue("somewhere");
        (await AllowedAsync(limited, Edit, new ConfigObjectRef(Device, _h.DoorA1.Value))).ShouldBeTrue();
        (await AllowedAsync(limited, Edit, new ConfigObjectRef(Device, _h.DoorB.Value))).ShouldBeFalse();
        (await AllowedAsync(limited, Edit, new ConfigObjectRef(Device, Guid.NewGuid()))).ShouldBeFalse();
        (await AllowedAsync(limited, "config.publish")).ShouldBeFalse();
        (await AllowedAsync(limited, "config.users.edit")).ShouldBeFalse();

        // A permission without places has none, whatever the scope of its grant says; approving is not part of publishing.
        var publisher = _h.NewUser();
        await _h.Give(publisher, Harness.Grant(publisher, "config.publish", new GrantScope(LocationsSubtree: [_h.BuildingA])));
        (await AllowedAsync(publisher, "config.publish", new ConfigObjectRef(Device, _h.DoorB.Value))).ShouldBeTrue();
        (await AllowedAsync(publisher, "config.approve")).ShouldBeFalse();

        var admin = _h.NewUser(admin: true);
        (await MayAsync(admin, LocationEntry(_h.Root.Value, null))).ShouldBeTrue();
        (await AllowedAsync(admin, "config.approve")).ShouldBeTrue();
        var disabled = _h.NewUser(admin: true, enabled: false);
        (await AllowedAsync(disabled, "config.publish")).ShouldBeFalse();
        (await AllowedAsync(UserId.New(), "config.publish")).ShouldBeFalse();
    }

    [Fact]
    public void RGT_U_101_The_module_replaces_the_administrators_only_fallback()
    {
        // CFG registers its fallback before or after this module.
        foreach (var fallbackFirst in new[] { true, false })
        {
            var services = new ServiceCollection();
            if (fallbackFirst)
            {
                services.TryAddSingleton(Substitute);
            }

            services.AddWatchpointRights();
            services.TryAddSingleton(Substitute);
            services.Single(d => d.ServiceType == typeof(IConfigurationAuthorizer)).ImplementationType.ShouldBe(typeof(ConfigurationAuthorizer));
        }

        static IConfigurationAuthorizer Substitute(IServiceProvider services) => throw new NotSupportedException();
    }

    private static DraftEntry Entry(string type, Guid id, object? content, EntryOperation operation = EntryOperation.Update) =>
        new(Guid.NewGuid(), new ConfigObjectRef(type, id), operation, null, content is null ? null : JsonSerializer.SerializeToElement(content), default);

    private static DraftEntry Delete(string type, Guid id) => Entry(type, id, null, EntryOperation.Delete);

    private static DraftEntry LocationEntry(Guid id, Guid? parent, EntryOperation operation = EntryOperation.Update) =>
        Entry(Location, id, parent is { } p ? new { parentId = p } : new { }, operation);

    private static DraftEntry LinkEntry(Guid id, DeviceId from, DeviceId to, EntryOperation operation = EntryOperation.Update) =>
        Entry(Link, id, new { from = from.Value, to = to.Value }, operation);

    private DraftEntry DeviceEntry(DeviceId id, LocationId at, EntryOperation operation = EntryOperation.Update) =>
        Entry(Device, id.Value, new { locationId = at.Value, tags = _h.Registry.GetDevice(id).TryGetValue(out var d, out _) ? d.Tags.Select(t => t.Value).ToArray() : [] }, operation);

    private async Task<UserId> UserAsync(GrantScope scope)
    {
        var user = _h.NewUser();
        await _h.Give(user, Harness.Grant(user, Edit, scope));
        return user;
    }

    private async Task<bool> MayAsync(UserId user, DraftEntry entry, View? draft = null) =>
        await _authorizer.MayChangeAsync(user, PermissionCode.FromTrusted(Edit), entry, draft ?? new View(entry), Ct);

    private async Task<bool> AllowedAsync(UserId user, string permission, ConfigObjectRef? scope = null) =>
        await _authorizer.IsAllowedAsync(user, PermissionCode.FromTrusted(permission), scope, Ct);

    private sealed class View(params DraftEntry[] entries) : IDraftView
    {
        public IReadOnlyCollection<DraftEntry> Entries => entries;

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) =>
            ValueTask.FromResult(entries.FirstOrDefault(e => e.Ref == reference) is { Content: { } content }
                ? new DraftObjectState(DraftObjectSource.Draft, new ConfigDocument(reference, 0, content), null)
                : new DraftObjectState(DraftObjectSource.Missing, null, null));
    }
}
