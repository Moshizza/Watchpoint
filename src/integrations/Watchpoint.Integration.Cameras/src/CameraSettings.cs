using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Security;
using static Watchpoint.Integration.Sdk.Settings.JsonFields;

namespace Watchpoint.Integration.Cameras;

/// <summary>One camera of the settings (spec C-RTSP §4).</summary>
/// <param name="Id">Its native id.</param>
/// <param name="Name">Its name.</param>
/// <param name="DeviceService">The ONVIF device service; <see langword="null"/> for a camera that has RTSP only.</param>
/// <param name="PinSha256">The public key its certificate must have.</param>
/// <param name="Credentials">The id of its credential set.</param>
/// <param name="AllowBasic">Whether the password may go out in clear.</param>
/// <param name="MainUrl">The main stream, instead of what the camera reports.</param>
/// <param name="SubUrl">The sub stream, instead of what the camera reports.</param>
/// <param name="ProfileMain">The ONVIF profile of the main stream, instead of the chosen one.</param>
/// <param name="ProfileSub">The ONVIF profile of the sub stream, instead of the chosen one.</param>
/// <param name="Ptz">Whether the camera may be moved, if it can.</param>
/// <param name="Events">Whether the camera is asked for its events.</param>
internal sealed record CameraDefinition(
    string Id,
    string Name,
    Uri? DeviceService,
    string? PinSha256,
    string Credentials,
    bool AllowBasic,
    Uri? MainUrl,
    Uri? SubUrl,
    string? ProfileMain,
    string? ProfileSub,
    bool Ptz,
    bool Events)
{
    /// <summary>Gets the host: of the device service, or of the stream.</summary>
    public string Address => (DeviceService ?? MainUrl)!.Host;
}

/// <summary>The settings of a connection.</summary>
internal sealed record CameraSettings(
    IReadOnlyList<CameraDefinition> Cameras,
    IReadOnlyList<string> CredentialSets,
    bool AllowInsecureHttp,
    string? CustomCaPem,
    TimeSpan HealthInterval,
    TimeSpan RequestTimeout,
    int MaxConcurrency)
{
    public const int MaxCameras = 2_000;

    /// <summary>Gets the certificates of <see cref="CustomCaPem"/>; empty for the authorities of the system.</summary>
    public X509Certificate2Collection Authorities { get; init; } = [];

    public static CameraSettings Empty { get; } = new([], ["default"], false, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(5), 64);

    /// <summary>The secret with the user of a credential set.</summary>
    public static string UserSecret(string set) => "user:" + set;

    /// <summary>The secret with the password of a credential set.</summary>
    public static string PasswordSecret(string set) => "password:" + set;
}

/// <summary>Reads and checks the settings of a connection.</summary>
internal static class CameraSettingsParser
{
    public const string CredentialsUnknownCode = "cameras.settings.credentials_unknown";
    public const string HttpNotAllowedCode = "cameras.settings.http_not_allowed";
    public const string AddressInvalidCode = "cameras.settings.address_invalid";
    public const string UrlInvalidCode = "cameras.settings.url_invalid";
    public const string UrlCredentialsCode = "cameras.settings.url_credentials";
    public const string PinInvalidCode = "cameras.settings.pin_invalid";
    public const string CaInvalidCode = "cameras.settings.ca_invalid";

    private const string DefaultSet = "default";
    private const int MaxUrl = 2048;
    private static readonly Regex _id = new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly string[] _modes = ["onvif", "rtsp"];
    private static readonly string[] _ptz = ["auto", "off"];

    /// <summary>Every code above, for the test of the translations.</summary>
    public static IReadOnlyList<string> Codes { get; } =
        [CredentialsUnknownCode, HttpNotAllowedCode, AddressInvalidCode, UrlInvalidCode, UrlCredentialsCode, PinInvalidCode, CaInvalidCode];

    public static Result<CameraSettings> Parse(JsonElement settings)
    {
        if (settings.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return CameraSettings.Empty;
        }

        if (settings.ValueKind != JsonValueKind.Object)
        {
            return CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt(string.Empty, "object")]);
        }

        var errors = new List<FieldError>();
        var sets = ParseCredentialSets(settings, errors);
        var insecure = Bool(settings, "allowInsecureHttp", "/allowInsecureHttp", false, errors);
        var authorities = new X509Certificate2Collection();
        var ca = String(settings, "customCaPem", "/customCaPem", 64 * 1024, false, errors);
        if (string.IsNullOrWhiteSpace(ca))
        {
            ca = null;
        }
        else if (Certificates(ca) is { Count: > 0 } found)
        {
            authorities = found;
        }
        else
        {
            errors.Add(Error("/customCaPem", CaInvalidCode));
        }

        var defaults = CameraSettings.Empty;
        var interval = Duration(settings, "healthInterval", "/healthInterval", defaults.HealthInterval, TimeSpan.FromSeconds(10), TimeSpan.FromHours(1), errors);
        var timeout = Duration(settings, "requestTimeout", "/requestTimeout", defaults.RequestTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), errors);
        var concurrency = Int(settings, "maxConcurrency", "/maxConcurrency", defaults.MaxConcurrency, 2, 128, errors);

        var cameras = new List<CameraDefinition>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var items = Array(settings, "cameras", "/cameras", CameraSettings.MaxCameras, errors);
        for (var i = 0; i < items.Count; i++)
        {
            var path = At("/cameras", i);
            if (ParseCamera(items[i], path, sets, insecure, errors) is not { } camera)
            {
                continue;
            }

            if (!ids.Add(camera.Id))
            {
                errors.Add(CommonErrors.DuplicateAt(path + "/id", camera.Id));
            }

            cameras.Add(camera);
        }

        return errors.Count > 0 ? CommonErrors.ValidationFailed(errors) : new CameraSettings(cameras, sets, insecure, ca, interval, timeout, concurrency) { Authorities = authorities };
    }

    private static List<string> ParseCredentialSets(JsonElement settings, List<FieldError> errors)
    {
        var sets = new List<string>();
        var items = Array(settings, "credentialSets", "/credentialSets", 200, errors);
        for (var i = 0; i < items.Count; i++)
        {
            var path = At("/credentialSets", i) + "/id";
            var id = String(items[i], "id", path, 64, true, errors);
            if (id is null)
            {
                continue;
            }

            if (!_id.IsMatch(id))
            {
                errors.Add(CommonErrors.InvalidFormatAt(path, _id.ToString()));
            }
            else if (sets.Contains(id))
            {
                errors.Add(CommonErrors.DuplicateAt(path, id));
            }
            else
            {
                sets.Add(id);
            }
        }

        return items.Count == 0 ? [DefaultSet] : sets;
    }

    private static CameraDefinition? ParseCamera(JsonElement item, string path, List<string> sets, bool insecure, List<FieldError> errors)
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
        var onvif = Enum(item, "mode", path + "/mode", "onvif", _modes, errors) == "onvif";
        var https = Bool(item, "https", path + "/https", false, errors);
        var address = String(item, "address", path + "/address", 253, false, errors);
        var port = Int(item, "port", path + "/port", https ? 443 : 80, 1, 65535, errors);
        var serviceUrl = Url(item, "deviceServiceUrl", path, [Uri.UriSchemeHttp, Uri.UriSchemeHttps], errors);
        var pin = String(item, "pinSha256", path + "/pinSha256", 128, false, errors);
        var credentials = String(item, "credentials", path + "/credentials", 64, false, errors) ?? DefaultSet;
        var basic = Bool(item, "allowBasic", path + "/allowBasic", false, errors);
        var main = Url(item, "mainUrl", path, ["rtsp", "rtsps"], errors);
        var sub = Url(item, "subUrl", path, ["rtsp", "rtsps"], errors);
        var profileMain = String(item, "profileMain", path + "/profileMain", 64, false, errors);
        var profileSub = String(item, "profileSub", path + "/profileSub", 64, false, errors);
        var ptz = Enum(item, "ptz", path + "/ptz", "auto", _ptz, errors) == "auto";
        var events = Bool(item, "events", path + "/events", false, errors);

        if (!sets.Contains(credentials))
        {
            errors.Add(Error(path + "/credentials", CredentialsUnknownCode, ("credentials", credentials)));
        }

        if (!string.IsNullOrWhiteSpace(pin) && ServerCertificate.ParsePin(pin) is null)
        {
            errors.Add(Error(path + "/pinSha256", PinInvalidCode));
        }

        if (errors.Count > count)
        {
            return null;
        }

        Uri? service = null;
        if (onvif)
        {
            service = serviceUrl ?? Service(address, https, port);
            if (service is null)
            {
                errors.Add(string.IsNullOrWhiteSpace(address) ? CommonErrors.RequiredAt(path + "/address") : Error(path + "/address", AddressInvalidCode));
            }
            else if (service.Scheme == Uri.UriSchemeHttp && !insecure)
            {
                errors.Add(Error(path + (serviceUrl is null ? "/https" : "/deviceServiceUrl"), HttpNotAllowedCode, ("camera", name ?? id)));
            }
        }
        else if (main is null)
        {
            errors.Add(CommonErrors.RequiredAt(path + "/mainUrl"));
        }

        return errors.Count > count ? null : new CameraDefinition(id!, string.IsNullOrWhiteSpace(name) ? id! : name, service, string.IsNullOrWhiteSpace(pin) ? null : pin.Trim(),
            credentials, basic, main, sub, Token(profileMain), Token(profileSub), ptz && onvif, events && onvif);
    }

    private static string? Token(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static Uri? Service(string? address, bool https, int port)
    {
        var host = address?.Trim().Trim('[', ']');
        return Uri.CheckHostName(host) switch
        {
            UriHostNameType.Unknown => null,
            UriHostNameType.IPv6 => new UriBuilder(https ? "https" : "http", $"[{host}]", port, "/onvif/device_service").Uri,
            _ => new UriBuilder(https ? "https" : "http", host, port, "/onvif/device_service").Uri,
        };
    }

    /// <summary>Reads an address. What is wrong is said without repeating it: it can hold a password.</summary>
    private static Uri? Url(JsonElement item, string name, string path, string[] schemes, List<FieldError> errors)
    {
        path += "/" + name;
        var text = String(item, name, path, MaxUrl, false, errors)?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !schemes.Contains(uri.Scheme) || uri.Host.Length == 0 || uri.Fragment.Length > 0
            || text.AsSpan().IndexOfAny("{}\\") >= 0 || text.Any(char.IsControl))
        {
            errors.Add(Error(path, UrlInvalidCode, ("schemes", string.Join(", ", schemes))));
            return null;
        }

        if (uri.UserInfo.Length > 0 || uri.Authority.Contains('@', StringComparison.Ordinal))
        {
            errors.Add(Error(path, UrlCredentialsCode));
            return null;
        }

        return uri;
    }

    private static X509Certificate2Collection Certificates(string pem)
    {
        var certificates = new X509Certificate2Collection();
        try
        {
            certificates.ImportFromPem(pem);
        }
        catch (CryptographicException)
        {
            // Said by the caller, as when there is none.
            certificates.Clear();
        }

        return certificates;
    }

    private static FieldError Error(string path, string code, params (string, object?)[] args) => FieldError.Create(path, ErrorCode.FromTrusted(code), args);
}
