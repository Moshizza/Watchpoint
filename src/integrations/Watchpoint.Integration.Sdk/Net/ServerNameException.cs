using System.Security.Authentication;

namespace Watchpoint.Integration.Sdk.Net;

/// <summary>The certificate of a server does not carry the name of its address (INT §10). The inner exception of a failed request.</summary>
/// <param name="host">The host that was asked for.</param>
public sealed class ServerNameException(string host) : AuthenticationException(
    $"The certificate of the server does not carry the name '{host}'. Give the server a certificate with this name, or pin its public key (SHA-256).")
{
    /// <summary>Gets the host that was asked for.</summary>
    public string Host { get; } = host;
}
