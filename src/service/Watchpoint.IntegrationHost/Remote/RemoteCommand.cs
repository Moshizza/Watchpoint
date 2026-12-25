namespace Watchpoint.IntegrationHost.Remote;

/// <summary>
/// The remote host's commands (IHO §8): <c>pair &lt;code&gt; &lt;https://address&gt; [--ca-fingerprint &lt;sha256&gt;] [--data &lt;dir&gt;]</c>,
/// <c>run [--data &lt;dir&gt;]</c>, <c>service install [--data &lt;dir&gt;] [--user &lt;name&gt;]</c>, <c>service uninstall [--data &lt;dir&gt;]</c>.
/// </summary>
internal sealed record RemoteCommand
{
    /// <summary>Gets <c>pair</c>, <c>run</c>, <c>install</c> or <c>uninstall</c>.</summary>
    public string Verb { get; init; } = string.Empty;

    public string? Code { get; init; }

    public Uri? Address { get; init; }

    public string? CaFingerprint { get; init; }

    public string DataDirectory { get; init; } = RemoteHostStore.DefaultDirectory();

    public string? User { get; init; }

    /// <summary>Gets whether the service manager restarts the process (<see cref="ServiceRestart.Flag"/>, <c>run</c> only).</summary>
    public bool RestartedByService { get; init; }

    /// <summary>Gets why the arguments are not usable, if they are not.</summary>
    public string? Error { get; init; }

    /// <summary>Parses a remote host command, or returns <see langword="null"/> when the arguments are not one (an isolated host's).</summary>
    public static RemoteCommand? Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Count == 0 || args[0] is not ("pair" or "run" or "service"))
        {
            return null;
        }

        var verb = args[0];
        var rest = args.Skip(1).ToList();
        if (verb == "service")
        {
            if (rest.Count == 0 || rest[0] is not ("install" or "uninstall"))
            {
                return Fail("Usage: service install|uninstall [--data <dir>] [--user <name>]");
            }

            verb = rest[0];
            rest.RemoveAt(0);
        }

        List<string> positional = [];
        var command = new RemoteCommand { Verb = verb };
        for (var i = 0; i < rest.Count; i++)
        {
            switch (rest[i])
            {
                case "--data" when i + 1 < rest.Count:
                    command = command with { DataDirectory = rest[++i] };
                    break;
                case "--ca-fingerprint" when verb == "pair" && i + 1 < rest.Count:
                    command = command with { CaFingerprint = rest[++i] };
                    break;
                case "--user" when verb == "install" && i + 1 < rest.Count:
                    command = command with { User = rest[++i] };
                    break;
                case ServiceRestart.Flag when verb == "run":
                    command = command with { RestartedByService = true };
                    break;
                case var flag when flag.StartsWith("--", StringComparison.Ordinal):
                    return Fail($"Unknown or incomplete option '{flag}'.");
                default:
                    positional.Add(rest[i]);
                    break;
            }
        }

        if (verb != "pair")
        {
            return positional.Count == 0 ? command : Fail($"Unexpected argument '{positional[0]}'.");
        }

        if (positional.Count != 2)
        {
            return Fail("Usage: pair <code> <https://cluster-address> [--ca-fingerprint <sha256>] [--data <dir>]");
        }

        if (!Uri.TryCreate(positional[1], UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
        {
            return Fail($"'{positional[1]}' is not an https address.");
        }

        if (command.CaFingerprint is { } fingerprint && ServerTrust.NormalizeFingerprint(fingerprint).Length != 64)
        {
            return Fail("--ca-fingerprint must be a SHA-256 fingerprint (64 hex digits).");
        }

        return command with { Code = positional[0], Address = address };
    }

    private static RemoteCommand Fail(string error) => new() { Error = error };
}
