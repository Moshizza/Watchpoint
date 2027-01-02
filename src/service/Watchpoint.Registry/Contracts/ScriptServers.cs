using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Registry.Contracts;

/// <summary>
/// The servers of scripts, which hold the devices a script defines (spec SCR §8, REG §6 step 1b). The connection of such a server is the script itself: no
/// connection of the integration runtime has its id. Only that script makes it, and only it puts devices there.
/// </summary>
public static class ScriptServers
{
    /// <summary>The type of these servers, which nothing else has.</summary>
    public const string Type = "virtual.server";

    private const string Prefix = "script:";

    /// <summary>The origin of what a script changes itself.</summary>
    /// <param name="script">The script, as the connection of its server.</param>
    /// <returns>The origin.</returns>
    public static string OriginOf(ConnectionId script) => Prefix + script.Value.ToString("D");

    /// <summary>The script that an origin names.</summary>
    /// <param name="origin">The origin.</param>
    /// <returns>It; <see langword="null"/> when the origin is no script.</returns>
    public static ConnectionId? OwnerOf(string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        return origin.StartsWith(Prefix, StringComparison.Ordinal) && Guid.TryParseExact(origin.AsSpan(Prefix.Length), "D", out var id) ? ConnectionId.From(id) : null;
    }

    /// <summary>Whether a server belongs to a script.</summary>
    /// <param name="server">The server.</param>
    /// <returns>Whether it does.</returns>
    public static bool Is(Server server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return Is(server.Type);
    }

    /// <summary>Whether a type is that of the servers of scripts.</summary>
    /// <param name="type">The type.</param>
    /// <returns>Whether it is.</returns>
    public static bool Is(TypeRef type) => type.Id.Value == Type;
}
