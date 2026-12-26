using System.Net;

namespace Watchpoint.Ctl;

/// <summary>The options of <c>wpctl cluster join</c>.</summary>
/// <param name="Address">A node of the cluster; <see langword="null"/> with <c>--continue</c>.</param>
/// <param name="TokenFile">The file with the token.</param>
/// <param name="WithoutWitness">Whether two nodes without a witness are accepted.</param>
/// <param name="Addresses">More names and addresses of this node.</param>
/// <param name="ConfigPath">The settings file, when it is not the default one.</param>
internal sealed record JoinOptions(Uri? Address, string? TokenFile, bool WithoutWitness, IReadOnlyList<string> Addresses, string? ConfigPath)
{
    /// <exception cref="CtlException">The command line cannot be used (exit code 2).</exception>
    public static JoinOptions Parse(IReadOnlyList<string> args)
    {
        string? address = null, tokenFile = null, config = null;
        var (without, resume) = (false, false);
        var more = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            string Value() => ++i < args.Count ? args[i] : throw Wrong($"{args[i - 1]} needs a value.");
            switch (args[i])
            {
                case "--token-file":
                    tokenFile = Value();
                    break;
                case "--config":
                    config = Value();
                    break;
                case "--address":
                    var name = Value();
                    more.Add(IPAddress.TryParse(name, out _) || Uri.CheckHostName(name) == UriHostNameType.Dns ? name : throw Wrong($"{name} is no name and no address."));
                    break;
                case "--without-witness":
                    without = true;
                    break;
                case "--continue":
                    resume = true;
                    break;
                case var option when option.StartsWith('-'):
                    // Not repeated: it could be a token somebody pasted.
                    throw Wrong("There is an option wpctl does not know.");
                case var text when address is null:
                    address = text;
                    break;
                default:
                    throw Wrong("One address is enough. The token is asked for, or read with --token-file: on the command line every user of this machine could see it.");
            }
        }

        if (resume)
        {
            return address is null && tokenFile is null
                ? new JoinOptions(null, null, without, more, config)
                : throw Wrong("--continue needs no address and no token.");
        }

        return new JoinOptions(ReadAddress(address), tokenFile, without, more, config);
    }

    private static Uri ReadAddress(string? text)
    {
        if (text is null)
        {
            throw Wrong("The address of a node of the cluster is missing.");
        }

        if (!Uri.TryCreate(text.Contains("://", StringComparison.Ordinal) ? text : "https://" + text, UriKind.Absolute, out var uri) || uri.Host.Length == 0
            || uri.AbsolutePath != "/" || uri.UserInfo.Length > 0 || uri.Query.Length > 0)
        {
            throw Wrong("The address cannot be read; expected https://name:port.");
        }

        return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) ? uri : throw Wrong("The address must begin with https://.");
    }

    private static CtlException Wrong(string text) => new(text, ExitCodes.Usage);
}
