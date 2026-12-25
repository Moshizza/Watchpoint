using Watchpoint.Kernel.Results;

namespace Watchpoint.Secrets.Contracts;

/// <summary>
/// What the join of a cluster node needs of the secrets module (spec CLU §4, SEC §6.4), and nothing else may use: values kept under the master key
/// outside the vault, and the secrets a new node gets.
/// </summary>
public interface IClusterJoinSecrets
{
    /// <summary>Encrypts a value with the master key; only a node of this cluster can open it.</summary>
    /// <param name="name">What it is; it opens only under the same name.</param>
    /// <param name="value">The value.</param>
    /// <returns>The sealed value.</returns>
    byte[] Seal(string name, ReadOnlySpan<byte> value);

    /// <summary>Opens a value of <see cref="Seal"/>; the caller disposes it.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="sealedValue">The sealed value.</param>
    /// <returns>The value, or <c>secrets.integrity.failed</c>.</returns>
    Result<SecretValue> Open(string name, ReadOnlySpan<byte> sealedValue);

    /// <summary>
    /// The secrets every node of the cluster shares: the master key, the key of the site CA and the token of the event log server, with the given
    /// bootstrap secrets (database passwords). As JSON <c>{ masterKey, bootstrap: { name: value } }</c>, base64. The caller encrypts it for the new
    /// node and disposes it.
    /// </summary>
    /// <param name="bootstrapNames">Names of further bootstrap secrets; one that does not exist is left out.</param>
    /// <returns>The secrets, or why one cannot be read.</returns>
    Result<SecretValue> Export(IReadOnlyCollection<string> bootstrapNames);
}
