using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>
/// Who may make the servers of scripts and put devices there (REG §6 step 1b): the script itself, and nobody else. A script changes nothing but its own server and
/// the devices of it.
/// </summary>
internal static class ScriptServerRules
{
    /// <summary>Looks for a change that breaks the rule.</summary>
    /// <param name="batch">The changes.</param>
    /// <param name="context">Who makes them.</param>
    /// <param name="current">The registry before them.</param>
    /// <returns>The connection of the server it is about; <see langword="null"/> when all are fine.</returns>
    public static ConnectionId? Refuse(RegistryChangeBatch batch, ChangeContext context, RegistrySnapshot current)
    {
        var script = ScriptServers.OwnerOf(context.Origin);
        var made = batch.Changes.OfType<RegistryChange.UpsertServer>().GroupBy(c => c.Server.Id).ToDictionary(c => c.Key, c => c.Last().Server);
        foreach (var change in batch.Changes)
        {
            var refused = change switch
            {
                RegistryChange.UpsertServer c => OfServer(c.Server),
                RegistryChange.UpsertDevice c => OfDevice(c.Device),
                RegistryChange.DeleteServer c => Foreign(c.Id),
                RegistryChange.DeleteDevice c => current.Devices.TryGetValue(c.Id, out var device) ? Foreign(device.ServerId) : null,
                _ => script,
            };
            if (refused is not null)
            {
                return refused;
            }
        }

        return null;

        ConnectionId? OfServer(Server server)
        {
            if (current.Servers.TryGetValue(server.Id, out var before))
            {
                // People give it another name or switch it off; what it is and whose it is stays.
                var same = ScriptServers.Is(before) == ScriptServers.Is(server) && (!ScriptServers.Is(before) || before.ConnectionId == server.ConnectionId);
                return same ? Foreign(server.Id) : server.ConnectionId;
            }

            return ScriptServers.Is(server) ? (script == server.ConnectionId ? null : server.ConnectionId) : script;
        }

        ConnectionId? OfDevice(Device device)
        {
            var before = current.Devices.GetValueOrDefault(device.Id);
            if (before?.ServerId == device.ServerId)
            {
                return Foreign(device.ServerId);
            }

            // New there. A server that does not exist is refused with the other rules.
            return Find(device.ServerId) is { } server && (ScriptServers.Is(server) || script is not null) && script != server.ConnectionId ? server.ConnectionId
                : before is not null && Find(before.ServerId) is { } left && ScriptServers.Is(left) ? left.ConnectionId
                : null;
        }

        // What a script may not touch: everything that is not its own.
        ConnectionId? Foreign(ServerId id) => script is not null && Find(id) is { } server && (server.ConnectionId != script || !ScriptServers.Is(server)) ? server.ConnectionId : null;

        Server? Find(ServerId id) => current.Servers.GetValueOrDefault(id) ?? made.GetValueOrDefault(id);
    }
}
