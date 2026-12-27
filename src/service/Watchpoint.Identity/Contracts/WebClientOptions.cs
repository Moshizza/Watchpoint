using System.Globalization;
using System.Net;
using Microsoft.Extensions.Configuration;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Contracts;

/// <summary>The settings of the web client (spec WEB §7), section <c>Web</c>.</summary>
public sealed record WebClientOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Web";

    /// <summary>Where a node serves the web client.</summary>
    public const string AppPath = "/app/web";

    private static readonly string[] _knownKeys = ["Enabled", "AllowedNetworks", "SsoOnly", "MaxSessionsPerUser", "PublicUrl", "Hsts"];

    /// <summary>Gets a value indicating whether the node serves the web client and lets its sessions in.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Gets the networks a web session may come from; empty: all.</summary>
    public IReadOnlyList<IPNetwork> AllowedNetworks { get; init; } = [];

    /// <summary>Gets a value indicating whether the web client signs in through an OIDC provider only.</summary>
    public bool SsoOnly { get; init; }

    /// <summary>Gets the web sessions a user can have at once; one more ends the oldest.</summary>
    public int MaxSessionsPerUser { get; init; } = 3;

    /// <summary>Gets the address people open the web client with (scheme, host, port), or <see langword="null"/>.</summary>
    public Uri? PublicUrl { get; init; }

    /// <summary>Gets a value indicating whether browsers are told to use <see cref="PublicUrl"/> over https only (HSTS).</summary>
    public bool Hsts { get; init; }

    /// <summary>Binds and validates the section. Unknown keys are refused, as in <see cref="IdentitySettings.Bind"/>.</summary>
    /// <param name="configuration">The configuration root.</param>
    /// <param name="problems">Receives one entry per problem, with the configuration key as path.</param>
    /// <returns>The settings; not to be used when there is a problem.</returns>
    public static WebClientOptions Bind(IConfiguration configuration, ICollection<FieldError> problems)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(problems);
        var section = configuration.GetSection(SectionName);
        foreach (var key in section.GetChildren().Select(c => c.Key).Where(k => !_knownKeys.Contains(k, StringComparer.OrdinalIgnoreCase)))
        {
            problems.Add(FieldError.Create(Path(key), ErrorCode.FromTrusted("identity.settings.unknown_key")));
        }

        var options = new WebClientOptions();
        options = options with
        {
            Enabled = Bool("Enabled", options.Enabled),
            AllowedNetworks = Networks(),
            SsoOnly = Bool("SsoOnly", options.SsoOnly),
            MaxSessionsPerUser = Sessions(options.MaxSessionsPerUser),
            PublicUrl = Url(),
            Hsts = Bool("Hsts", options.Hsts),
        };
        if (options.Hsts && options.PublicUrl?.Scheme != Uri.UriSchemeHttps)
        {
            problems.Add(FieldError.Create(Path("Hsts"), CommonErrorCodes.ValueNotAllowed, ("reason", "Web:PublicUrl is not an https address")));
        }

        return options;

        bool Bool(string key, bool fallback)
        {
            if (string.IsNullOrWhiteSpace(section[key]))
            {
                return fallback;
            }

            if (bool.TryParse(section[key]!.Trim(), out var value))
            {
                return value;
            }

            problems.Add(FieldError.Create(Path(key), CommonErrorCodes.ValueInvalidFormat, ("expected", "true or false")));
            return fallback;
        }

        int Sessions(int fallback)
        {
            const string key = "MaxSessionsPerUser";
            if (string.IsNullOrWhiteSpace(section[key]))
            {
                return fallback;
            }

            if (int.TryParse(section[key]!.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value is >= 1 and <= 100)
            {
                return value;
            }

            problems.Add(FieldError.Create(Path(key), CommonErrorCodes.ValueOutOfRange, ("min", 1), ("max", 100)));
            return fallback;
        }

        IReadOnlyList<IPNetwork> Networks()
        {
            const string key = "AllowedNetworks";
            var networks = new List<IPNetwork>();
            if (!string.IsNullOrWhiteSpace(section[key]))
            {
                // A text in place of the list would otherwise read as "all networks".
                problems.Add(FieldError.Create(Path(key), CommonErrorCodes.ValueInvalidFormat, ("expected", "a list of networks")));
            }

            foreach (var entry in section.GetSection(key).GetChildren())
            {
                if (IPNetwork.TryParse(entry.Value?.Trim(), out var network))
                {
                    networks.Add(network);
                }
                else
                {
                    problems.Add(FieldError.Create(Path(key + ":" + entry.Key), CommonErrorCodes.ValueInvalidFormat, ("expected", "a network, e.g. 10.0.0.0/8")));
                }
            }

            return networks.Count == 0 ? options.AllowedNetworks : networks;
        }

        Uri? Url()
        {
            const string key = "PublicUrl";
            if (string.IsNullOrWhiteSpace(section[key]))
            {
                return null;
            }

            if (Uri.TryCreate(section[key]!.Trim(), UriKind.Absolute, out var url) && url.PathAndQuery == "/" && url.Fragment.Length == 0 && url.UserInfo.Length == 0
                && (url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)))
            {
                return url;
            }

            problems.Add(FieldError.Create(Path(key), CommonErrorCodes.ValueInvalidFormat, ("expected", "https://host[:port]")));
            return null;
        }
    }

    private static string Path(string key) => "/" + SectionName + "/" + key.Replace(':', '/');
}

/// <summary>Whether a web session is let in from where it comes (spec WEB §7): asked at every sign-in, refresh and request. Other clients always are.</summary>
/// <param name="options">The settings.</param>
public sealed class WebAccess(WebClientOptions options)
{
    /// <summary>Gets the settings.</summary>
    public WebClientOptions Options { get; } = options;

    /// <summary>Checks a client.</summary>
    /// <param name="kind">Its kind.</param>
    /// <param name="address">The address it comes from; behind a proxy the one the API took from it (API §4).</param>
    /// <returns><c>identity.client_kind.disabled</c>, <c>identity.web.network_not_allowed</c> or <see langword="null"/>.</returns>
    public Error? Refuse(ClientKind kind, IPAddress? address)
    {
        if (kind != ClientKind.Web)
        {
            return null;
        }

        if (!Options.Enabled)
        {
            return IdentityErrors.ClientKindDisabled();
        }

        if (Options.AllowedNetworks.Count == 0)
        {
            return null;
        }

        var from = address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;
        return from is not null && Options.AllowedNetworks.Any(n => n.Contains(from)) ? null : IdentityErrors.WebNetworkNotAllowed();
    }
}

/// <summary>The reasons of an ended session that a client shows in its own words; the others are free text.</summary>
public static class SessionEndReasons
{
    /// <summary>The same person signed in once more than <see cref="WebClientOptions.MaxSessionsPerUser"/> allows.</summary>
    public const string SignedInElsewhere = "signedInElsewhere";
}
