using System.Security.Cryptography;
using System.Text;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>The devices that scripts define, in the registry (SCR §8 <i>Virtual devices</i>): each script has one server, whose connection is the script.</summary>
internal sealed class ScriptDevices(IRegistryReader registry)
{
    private static readonly SemVersion _version = new(1, 0, 0);

    /// <summary>The script as the connection of its server.</summary>
    /// <param name="script">The script.</param>
    /// <returns>The connection.</returns>
    public static ConnectionId ConnectionOf(Guid script) => ConnectionId.From(script);

    /// <summary>The server of a script.</summary>
    /// <param name="script">The script.</param>
    /// <returns>It; <see langword="null"/> while the script has defined nothing.</returns>
    public Server? ServerOf(Guid script) => registry.GetServersOfConnection(ConnectionOf(script)).FirstOrDefault(ScriptServers.Is);

    /// <summary>Every server of a script.</summary>
    /// <returns>The servers.</returns>
    public IReadOnlyList<Server> Servers() => [.. registry.QueryServers(new ServerQuery(), new PageRequest(int.MaxValue)).Items.Where(ScriptServers.Is)];

    /// <summary>A device of a script.</summary>
    /// <param name="script">The script.</param>
    /// <param name="id">The id the script gave it.</param>
    /// <returns>It, or <see langword="null"/>.</returns>
    public Device? Find(Guid script, string id) =>
        ServerOf(script) is { } server && registry.FindDeviceByNativeId(server.Id, id).TryGetValue(out var device, out _) ? device : null;

    /// <summary>The devices of a server.</summary>
    /// <param name="server">The server.</param>
    /// <returns>The devices.</returns>
    public IReadOnlyList<Device> Of(ServerId server) => registry.QueryDevices(new DeviceQuery(Servers: [server]), new PageRequest(int.MaxValue)).Items;

    /// <summary>
    /// The server a script gets with its first device. It stands at the site itself: the places of the script are those of its devices.
    /// </summary>
    /// <param name="script">The script.</param>
    /// <param name="key">Its key, the name of the server.</param>
    /// <returns>The server.</returns>
    public Server NewServer(Guid script, string key) => new(
        ServerId.From(IdOf(script, "server")), new TypeRef(TypeId.FromTrusted(ScriptServers.Type), _version), ConnectionOf(script), null, "script", null, key,
        registry.GetLocationTree().First(l => l.ParentId is null).Id, [], new Dictionary<string, WpValue>(), true, false, 0);

    /// <summary>A device as a script defines it for the first time.</summary>
    /// <param name="script">The script.</param>
    /// <param name="server">Its server.</param>
    /// <param name="id">The id the script gives it.</param>
    /// <param name="name">The name.</param>
    /// <param name="type">The type.</param>
    /// <param name="place">The place.</param>
    /// <returns>The device.</returns>
    public static Device NewDevice(Guid script, ServerId server, string id, string name, TypeRef type, LocationId place) => new(
        DeviceId.From(IdOf(script, $"device:{type.Id.Value}:{id}")), type, server, null, id, null, name, place, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(),
        new HashSet<CapabilityId>(), null, true, false, false, default, 0);

    /// <summary>
    /// The same id for the same device of the same script, each time it is made: what names it still fits when the script, a backup or an older version makes it again.
    /// Another type makes another device, whose history is its own.
    /// </summary>
    private static Guid IdOf(Guid script, string what)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{script:D}:{what}"), hash);
        var id = hash[..16];
        id[6] = (byte)((id[6] & 0x0F) | 0x80);
        id[8] = (byte)((id[8] & 0x3F) | 0x80);
        return new Guid(id, bigEndian: true);
    }
}
