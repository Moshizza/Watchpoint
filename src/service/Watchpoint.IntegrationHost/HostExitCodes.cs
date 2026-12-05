namespace Watchpoint.IntegrationHost;

/// <summary>Exit codes of the host process (read by the node's supervisor, IHO §6.2).</summary>
internal static class HostExitCodes
{
    /// <summary>The node asked the host to shut down.</summary>
    public const int Shutdown = 0;

    /// <summary>Bad command line.</summary>
    public const int BadArguments = 2;

    /// <summary>The node refused the session (token, protocol version).</summary>
    public const int Refused = 3;

    /// <summary>The link to the node was lost.</summary>
    public const int LinkLost = 4;
}
