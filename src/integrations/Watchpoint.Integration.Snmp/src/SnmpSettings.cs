using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using static Watchpoint.Integration.Sdk.Settings.JsonFields;

namespace Watchpoint.Integration.Snmp;

/// <summary>The SNMP protocol version of an agent.</summary>
internal enum SnmpVersionCode
{
    /// <summary>SNMPv1 (community, no GETBULK).</summary>
    V1,

    /// <summary>SNMPv2c (community).</summary>
    V2c,

    /// <summary>SNMPv3 (USM).</summary>
    V3,
}

/// <summary>A USM authentication protocol.</summary>
internal enum AuthProtocol
{
    None,
    Md5,
    Sha1,
    Sha224,
    Sha256,
    Sha384,
    Sha512,
}

/// <summary>A USM privacy protocol.</summary>
internal enum PrivProtocol
{
    None,
    Des,
    Aes128,
    Aes192,
    Aes256,
}

/// <summary>A credential set; its secrets are <c>community:&lt;id&gt;</c>, <c>authKey:&lt;id&gt;</c> and <c>privKey:&lt;id&gt;</c>.</summary>
internal sealed record CredentialSet(string Id, SnmpVersionCode? Version, string? User, AuthProtocol Auth, PrivProtocol Priv, string? ContextName)
{
    public string CommunitySecret => "community:" + Id;

    public string AuthSecret => "authKey:" + Id;

    public string PrivSecret => "privKey:" + Id;
}

/// <summary>One polled agent.</summary>
internal sealed record SnmpAgent(
    string Id,
    string Name,
    string Address,
    int Port,
    SnmpVersionCode Version,
    string Credentials,
    IReadOnlyList<string> Profiles,
    TimeSpan Interval,
    TimeSpan Timeout,
    int Retries,
    int MaxRepetitions,
    int MaxVarbinds,
    IReadOnlyList<IPNetwork> TrapSources);

/// <summary>Trap reception settings.</summary>
internal sealed record TrapSettings(bool Enabled, int Port, string? BindAddress, bool AcceptUnknownSources)
{
    public static TrapSettings Default { get; } = new(true, 162, null, false);
}

/// <summary>A site MIB stored in the settings.</summary>
internal sealed record SiteMib(string Name, string Text);

/// <summary>The parsed connection settings (C-SNMP §6.1).</summary>
internal sealed record SnmpSettings(
    IReadOnlyList<SnmpAgent> Agents,
    IReadOnlyList<CredentialSet> CredentialSets,
    TrapSettings Traps,
    IReadOnlyList<JsonElement> SiteProfiles,
    IReadOnlyList<SiteMib> Mibs)
{
    public const int MaxAgents = 5_000;

    public static CredentialSet DefaultCredentials { get; } = new("default", null, null, AuthProtocol.None, PrivProtocol.None, null);

    public static SnmpSettings Empty { get; } = new([], [DefaultCredentials], TrapSettings.Default, [], []);

    public CredentialSet? Credentials(string id) => CredentialSets.FirstOrDefault(c => c.Id == id);
}

/// <summary>Parses and validates the connection settings; profile ids are checked once profiles are loaded.</summary>
internal static class SnmpSettingsParser
{
    public const string CredentialsUnknownCode = "snmp.settings.credentials_unknown";
    public const string VersionMismatchCode = "snmp.settings.version_mismatch";
    public const string UserRequiredCode = "snmp.settings.user_required";
    public const string PrivWithoutAuthCode = "snmp.settings.priv_without_auth";
    public const string InvalidSourceCode = "snmp.settings.invalid_source";
    public const string TimeoutNotBelowIntervalCode = "snmp.settings.timeout_not_below_interval";

    private static readonly Regex _id = new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly string[] _versions = ["v1", "v2c", "v3"];
    private static readonly string[] _auth = ["none", "md5", "sha1", "sha224", "sha256", "sha384", "sha512"];
    private static readonly string[] _priv = ["none", "des", "aes128", "aes192", "aes256"];

    public static Result<SnmpSettings> Parse(JsonElement settings)
    {
        if (settings.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return SnmpSettings.Empty;
        }

        if (settings.ValueKind != JsonValueKind.Object)
        {
            return CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt(string.Empty, "object")]);
        }

        var errors = new List<FieldError>();
        var sets = ParseCredentialSets(settings, errors);
        var agents = new List<SnmpAgent>();
        var items = Array(settings, "agents", "/agents", SnmpSettings.MaxAgents, errors);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            var path = At("/agents", i);
            if (ParseAgent(items[i], path, sets, errors) is { } agent)
            {
                if (!ids.Add(agent.Id))
                {
                    errors.Add(CommonErrors.DuplicateAt(path + "/id", agent.Id));
                }

                agents.Add(agent);
            }
        }

        var t = Present(settings, "traps") ? settings.GetProperty("traps") : default;
        if (t.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
        {
            errors.Add(CommonErrors.InvalidFormatAt("/traps", "object"));
        }

        var traps = new TrapSettings(
            Bool(t, "enabled", "/traps/enabled", true, errors),
            Int(t, "port", "/traps/port", 162, 1, 65535, errors),
            ParseBindAddress(t, errors),
            Bool(t, "acceptUnknownSources", "/traps/acceptUnknownSources", false, errors));

        var profiles = Array(settings, "profiles", "/profiles", 100, errors);
        var mibs = new List<SiteMib>();
        var mibItems = Array(settings, "mibs", "/mibs", Mib.MibRepository.MaxSiteModules, errors);
        for (var i = 0; i < mibItems.Count; i++)
        {
            var path = At("/mibs", i);
            var name = String(mibItems[i], "name", path + "/name", 128, true, errors);
            var text = String(mibItems[i], "text", path + "/text", Mib.MibRepository.MaxTextSize, true, errors);
            if (name is not null && text is not null)
            {
                mibs.Add(new SiteMib(name, text));
            }
        }

        return errors.Count > 0 ? CommonErrors.ValidationFailed(errors) : new SnmpSettings(agents, sets, traps, profiles, mibs);
    }

    public static string VersionText(SnmpVersionCode version) => _versions[(int)version];

    private static string? ParseBindAddress(JsonElement traps, List<FieldError> errors)
    {
        var bind = String(traps, "bindAddress", "/traps/bindAddress", 64, false, errors);
        if (bind is not null && !IPAddress.TryParse(bind, out _))
        {
            errors.Add(CommonErrors.InvalidFormatAt("/traps/bindAddress", "IP address"));
            return null;
        }

        return bind;
    }

    private static List<CredentialSet> ParseCredentialSets(JsonElement settings, List<FieldError> errors)
    {
        if (!Present(settings, "credentialSets"))
        {
            return [SnmpSettings.DefaultCredentials];
        }

        var sets = new List<CredentialSet>();
        var items = Array(settings, "credentialSets", "/credentialSets", 100, errors);
        for (var i = 0; i < items.Count; i++)
        {
            var path = At("/credentialSets", i);
            var item = items[i];
            var id = String(item, "id", path + "/id", 64, true, errors);
            if (id is not null && !_id.IsMatch(id))
            {
                errors.Add(CommonErrors.InvalidFormatAt(path + "/id", _id.ToString()));
                id = null;
            }

            var version = Enum(item, "version", path + "/version", null, _versions, errors);
            var user = String(item, "user", path + "/user", 32, false, errors);
            var auth = (AuthProtocol)System.Array.IndexOf(_auth, Enum(item, "authProtocol", path + "/authProtocol", "none", _auth, errors));
            var priv = (PrivProtocol)System.Array.IndexOf(_priv, Enum(item, "privProtocol", path + "/privProtocol", "none", _priv, errors));
            var context = String(item, "contextName", path + "/contextName", 32, false, errors);
            if (id is null)
            {
                continue;
            }

            SnmpVersionCode? parsedVersion = version is null ? null : (SnmpVersionCode)System.Array.IndexOf(_versions, version);
            var isV3 = parsedVersion == SnmpVersionCode.V3 || user is not null || auth != AuthProtocol.None || priv != PrivProtocol.None;
            if (isV3 && string.IsNullOrWhiteSpace(user))
            {
                errors.Add(FieldError.Create(path + "/user", ErrorCode.FromTrusted(UserRequiredCode)));
            }

            if (priv != PrivProtocol.None && auth == AuthProtocol.None)
            {
                errors.Add(FieldError.Create(path + "/privProtocol", ErrorCode.FromTrusted(PrivWithoutAuthCode)));
            }

            if (sets.Any(s => s.Id == id))
            {
                errors.Add(CommonErrors.DuplicateAt(path + "/id", id));
                continue;
            }

            sets.Add(new CredentialSet(id, parsedVersion, user, auth, priv, context));
        }

        return sets;
    }

    private static SnmpAgent? ParseAgent(JsonElement item, string path, List<CredentialSet> sets, List<FieldError> errors)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "object"));
            return null;
        }

        var count = errors.Count;
        var id = String(item, "id", path + "/id", 64, true, errors);
        if (id is not null && !_id.IsMatch(id))
        {
            errors.Add(CommonErrors.InvalidFormatAt(path + "/id", _id.ToString()));
        }

        var name = String(item, "name", path + "/name", 200, false, errors);
        var address = String(item, "address", path + "/address", 253, true, errors);
        var port = Int(item, "port", path + "/port", 161, 1, 65535, errors);
        var version = (SnmpVersionCode)System.Array.IndexOf(_versions, Enum(item, "version", path + "/version", "v2c", _versions, errors));
        var credentials = String(item, "credentials", path + "/credentials", 64, false, errors) ?? "default";
        var profiles = Present(item, "profiles") ? Strings(item, "profiles", path + "/profiles", 20, 64, errors) : ["generic-mib2"];
        var interval = Duration(item, "interval", path + "/interval", TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10), TimeSpan.FromHours(1), errors);
        var timeout = Duration(item, "timeout", path + "/timeout", TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30), errors);
        var retries = Int(item, "retries", path + "/retries", 1, 0, 5, errors);
        var repetitions = Int(item, "maxRepetitions", path + "/maxRepetitions", 20, 1, 100, errors);
        var varbinds = Int(item, "maxVarbinds", path + "/maxVarbinds", 30, 1, 100, errors);
        var sources = new List<IPNetwork>();
        var sourceTexts = Strings(item, "trapSources", path + "/trapSources", 32, 64, errors);
        for (var i = 0; i < sourceTexts.Count; i++)
        {
            if (ParseSource(sourceTexts[i]) is { } network)
            {
                sources.Add(network);
            }
            else
            {
                errors.Add(FieldError.Create(At(path + "/trapSources", i), ErrorCode.FromTrusted(InvalidSourceCode), ("value", sourceTexts[i])));
            }
        }

        if (sourceTexts.Count == 0 && address is not null && IPAddress.TryParse(address, out var ip))
        {
            sources.Add(new IPNetwork(ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
        }

        if (timeout * (retries + 1) >= interval)
        {
            errors.Add(FieldError.Create(path + "/timeout", ErrorCode.FromTrusted(TimeoutNotBelowIntervalCode), ("interval", Iso(interval))));
        }

        var set = sets.FirstOrDefault(s => s.Id == credentials);
        if (set is null)
        {
            errors.Add(FieldError.Create(path + "/credentials", ErrorCode.FromTrusted(CredentialsUnknownCode), ("credentials", credentials)));
        }
        else if ((set.Version is { } setVersion && setVersion != version) || (version == SnmpVersionCode.V3) != (set.User is not null))
        {
            errors.Add(FieldError.Create(path + "/credentials", ErrorCode.FromTrusted(VersionMismatchCode),
                ("credentials", credentials), ("version", VersionText(version))));
        }

        return errors.Count > count || id is null || address is null
            ? null
            : new SnmpAgent(id, name ?? id, address, port, version, credentials, profiles, interval, timeout, retries, repetitions, varbinds, sources);
    }

    internal static IPNetwork? ParseSource(string text)
    {
        if (IPNetwork.TryParse(text, out var network))
        {
            return network;
        }

        return IPAddress.TryParse(text, out var ip)
            ? new IPNetwork(ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128)
            : null;
    }
}
