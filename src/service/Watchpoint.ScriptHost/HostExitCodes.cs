namespace Watchpoint.ScriptHost;

/// <summary>Exit codes of the script host (read by the node's supervisor).</summary>
internal static class HostExitCodes
{
    public const int Shutdown = 0;

    public const int BadArguments = 2;

    public const int Refused = 3;

    public const int LinkLost = 4;
}
