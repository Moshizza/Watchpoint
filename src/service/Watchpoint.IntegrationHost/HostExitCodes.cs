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

    /// <summary>A remote host is not paired, or its data folder is unusable.</summary>
    public const int NotPaired = 5;

    /// <summary>A service install or uninstall step failed.</summary>
    public const int ServiceFailed = 6;

    /// <summary>Another process uses the data folder of a remote host (IHO §8).</summary>
    public const int FolderInUse = 8;

    /// <summary>A remote host ended to end an instance that would not (T4.01g); the service manager starts it again.</summary>
    public const int Restart = 7;
}
