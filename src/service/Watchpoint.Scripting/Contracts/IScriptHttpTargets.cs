using System.Net;

namespace Watchpoint.Scripting.Contracts;

/// <summary>Where scripts never send a request to, although it is in the network of the site (SCR §9): the product itself.</summary>
public interface IScriptHttpTargets
{
    /// <summary>Reads which addresses are refused now: those of the nodes, and the database and log servers.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether an address and port is refused.</returns>
    Task<Func<IPEndPoint, bool>> RefusedAsync(CancellationToken ct);
}
