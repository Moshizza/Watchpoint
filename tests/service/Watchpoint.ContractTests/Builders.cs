using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Xunit;

namespace Watchpoint.ContractTests;

/// <summary>Registry entities and batches for the contract tests (real REG on a <see cref="ContractNode"/>).</summary>
internal static class Builders
{
    public static readonly ChangeContext Context = new(null, "contract-test");

    public static TypeRef Type(string id, string version = "1.0.0") => new(TypeId.FromTrusted(id), SemVersion.Parse(version).Value);

    public static Server Server(LocationId location, ConnectionId? connection = null, string type = "generic.server", string? nativeId = null) => new(
        ServerId.New(), Type(type), connection ?? ConnectionId.New(), null, nativeId ?? "srv-" + Guid.NewGuid().ToString("N")[..8], null, "Server", location, [],
        new Dictionary<string, WpValue>(), true, false, 0);

    public static Device Device(
        ServerId server,
        LocationId location,
        string type = "ac.door",
        string? nativeId = null,
        IReadOnlyList<TagId>? tags = null,
        IReadOnlyDictionary<string, WpValue>? attributes = null,
        string typeVersion = "1.0.0") => new(
        DeviceId.New(), Type(type, typeVersion), server, null, nativeId ?? "dev-" + Guid.NewGuid().ToString("N")[..8], null, "Device", location, tags ?? [],
        attributes ?? new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false,
        DateTimeOffset.UtcNow, 0);

    public static Location Location(LocationId parent, string name) =>
        new(LocationId.New(), parent, LocalizedName.Of(name), LocationKind.Zone, string.Empty, 0, null, null, null, 0, 0);

    public static LocationId Root(this IRegistryReader registry) => registry.GetLocationTree().Single(l => l.ParentId is null).Id;

    public static Task<Result> TryApplyAsync(this ContractNode node, params RegistryChange[] changes) =>
        node.Get<IRegistryWriter>().ApplyAsync(new RegistryChangeBatch(changes), Context, TestContext.Current.CancellationToken);

    public static async Task ApplyAsync(this ContractNode node, params RegistryChange[] changes)
    {
        var result = await node.TryApplyAsync(changes);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value + " " + result.Error.DeveloperDetail);
    }
}
