using Watchpoint.Kernel.Results;

namespace Watchpoint.Secrets.Contracts;

/// <summary>
/// Messages between the nodes of a cluster that can hold a secret (spec SEC §6.5): encrypted with a key derived from the master key, which only the nodes have. It does not
/// depend on how the event log servers are connected.
/// </summary>
public interface INodeSeal
{
    /// <summary>Encrypts a message; only a node of this cluster can open it, or make one.</summary>
    /// <param name="name">What it is and for whom; it opens only under the same name.</param>
    /// <param name="message">The message.</param>
    /// <returns>The sealed message.</returns>
    byte[] Seal(string name, ReadOnlySpan<byte> message);

    /// <summary>Opens a message of <see cref="Seal"/>; the caller disposes it.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="sealedMessage">The sealed message.</param>
    /// <returns>The message, or <c>secrets.integrity.failed</c>.</returns>
    Result<SecretValue> Open(string name, ReadOnlySpan<byte> sealedMessage);
}
