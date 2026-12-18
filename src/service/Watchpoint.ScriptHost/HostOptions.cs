namespace Watchpoint.ScriptHost;

/// <summary>How the script host was started (SCR §4): <c>--pipe &lt;endpoint&gt;</c>; the one-time token in its environment.</summary>
internal sealed record HostOptions
{
    /// <summary>The protocol version this host speaks.</summary>
    public const uint Protocol = 1;

    /// <summary>Environment variable holding the one-time session token (never on the command line).</summary>
    public const string TokenVariable = "WATCHPOINT_SCRIPT_HOST_TOKEN";

    /// <summary>Gets the Unix domain socket path (Linux, macOS) or pipe name (Windows) of the node's script host link.</summary>
    public required string Endpoint { get; init; }

    public string SessionToken { get; init; } = string.Empty;

    /// <summary>Parses the command line.</summary>
    public static (HostOptions? Options, string? Error) Parse(IReadOnlyList<string> args, Func<string, string?> environment)
    {
        string? endpoint = null;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Count:
                    endpoint = args[++i];
                    break;
                default:
                    return (null, $"Unknown argument '{args[i]}'.");
            }
        }

        return string.IsNullOrWhiteSpace(endpoint)
            ? (null, "--pipe is required.")
            : (new HostOptions { Endpoint = endpoint, SessionToken = environment(TokenVariable) ?? string.Empty }, null);
    }
}
