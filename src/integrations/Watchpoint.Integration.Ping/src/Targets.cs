using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integration.Ping;

/// <summary>The kind of check a target runs (spec C-PING §6.3).</summary>
internal enum CheckKind
{
    /// <summary>ICMP echo.</summary>
    Icmp,

    /// <summary>TCP connect.</summary>
    Tcp,

    /// <summary>HTTP(S) request.</summary>
    Http,
}

/// <summary>How an HTTPS target's certificate is trusted (passed to <c>ISecureHttp</c>; never "ignore errors").</summary>
internal enum TlsMode
{
    /// <summary>The system trust store.</summary>
    System,

    /// <summary>A custom CA in PEM.</summary>
    CustomCa,

    /// <summary>A SHA-256 public key pin.</summary>
    Pin,
}

/// <summary>An inclusive range of expected HTTP status codes.</summary>
internal readonly record struct StatusRange(int Min, int Max)
{
    public bool Contains(int status) => status >= Min && status <= Max;
}

/// <summary>The HTTP part of a target.</summary>
internal sealed record HttpOptions(string Method, IReadOnlyList<StatusRange> ExpectedStatus, string? ContentMatch, Regex? ContentRegex,
    IReadOnlyDictionary<string, string> Headers, TlsMode Tls, string? CustomCaPem, string? PinSha256, bool AllowHttp, int CertificateWarningDays)
{
    public static HttpOptions Default { get; } = new("GET", [new StatusRange(200, 399)], null, null, new Dictionary<string, string>(), TlsMode.System, null, null, false, 30);

    public bool Expected(int status) => ExpectedStatus.Any(r => r.Contains(status));
}

/// <summary>One check target with its effective settings (per-target overrides applied to the defaults).</summary>
internal sealed record PingTarget(string Id, string Name, CheckKind Kind, string Address, int? Port, TimeSpan Interval, TimeSpan Timeout, int Samples,
    int DownAfter, int UpAfter, TimeSpan DegradedRtt, double DegradedLoss, string? Parent, HttpOptions? Http)
{
    /// <summary>Gets the device type of the target.</summary>
    public string TypeId => Kind switch
    {
        CheckKind.Icmp => "net.host",
        CheckKind.Tcp => "net.tcp-service",
        _ => "net.http-endpoint",
    };

    /// <summary>Gets the capability holding the target's status and measures.</summary>
    public string Capability => Kind switch
    {
        CheckKind.Icmp => "net.reachability",
        CheckKind.Tcp => "net.tcpCheck",
        _ => "net.httpCheck",
    };
}

/// <summary>The parsed connection settings (spec C-PING §5).</summary>
internal sealed record PingSettings(int MaxConcurrency, IReadOnlyList<PingTarget> Targets)
{
    public const int MaxTargets = 10_000;
    public static PingSettings Empty { get; } = new(64, []);
}

/// <summary>Parses and validates the settings; every problem is a field error with its JSON pointer (PING-U-001).</summary>
internal static class PingSettingsParser
{
    public const string ParentUnknownCode = "ping.settings.parent_unknown";
    public const string ParentCycleCode = "ping.settings.parent_cycle";
    public const string TimeoutNotBelowIntervalCode = "ping.settings.timeout_not_below_interval";
    public const string InvalidRegexCode = "ping.settings.invalid_regex";
    public const string HttpNotAllowedCode = "ping.settings.http_not_allowed";
    public const string InvalidStatusCode = "ping.settings.invalid_expected_status";

    private static readonly TimeSpan _regexTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex _id = new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant, _regexTimeout);

    private sealed record Defaults(TimeSpan Interval, TimeSpan Timeout, int Samples, int DownAfter, int UpAfter, TimeSpan DegradedRtt, double DegradedLoss);

    public static Result<PingSettings> Parse(JsonElement settings)
    {
        var errors = new List<FieldError>();
        if (settings.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return PingSettings.Empty;
        }

        if (settings.ValueKind != JsonValueKind.Object)
        {
            return CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt(string.Empty, "object")]);
        }

        var d = settings.TryGetProperty("defaults", out var defaults) && defaults.ValueKind == JsonValueKind.Object ? defaults : default;
        var defs = new Defaults(
            Duration(d, "interval", "/defaults/interval", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), TimeSpan.FromHours(1), errors),
            Duration(d, "timeout", "/defaults/timeout", TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(30), errors),
            Int(d, "samples", "/defaults/samples", 3, 1, 10, errors),
            Int(d, "downAfter", "/defaults/downAfter", 3, 1, 20, errors),
            Int(d, "upAfter", "/defaults/upAfter", 2, 1, 20, errors),
            Duration(d, "degradedRtt", "/defaults/degradedRtt", TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(30), errors),
            Number(d, "degradedLoss", "/defaults/degradedLoss", 20, 0, 100, errors));
        if (defs.Timeout >= defs.Interval)
        {
            errors.Add(FieldError.Create("/defaults/timeout", ErrorCode.FromTrusted(TimeoutNotBelowIntervalCode), ("interval", Iso(defs.Interval))));
        }

        var maxConcurrency = Int(settings, "maxConcurrency", "/maxConcurrency", 64, 1, 512, errors);
        var targets = new List<PingTarget>();
        if (settings.TryGetProperty("targets", out var list) && list.ValueKind != JsonValueKind.Null)
        {
            if (list.ValueKind != JsonValueKind.Array)
            {
                errors.Add(CommonErrors.InvalidFormatAt("/targets", "array"));
            }
            else if (list.GetArrayLength() > PingSettings.MaxTargets)
            {
                errors.Add(CommonErrors.OutOfRangeAt("/targets", 0, PingSettings.MaxTargets));
            }
            else
            {
                var index = 0;
                foreach (var item in list.EnumerateArray())
                {
                    if (ParseTarget(item, "/targets/" + index.ToString(CultureInfo.InvariantCulture), defs, errors) is { } target)
                    {
                        targets.Add(target);
                    }

                    index++;
                }
            }
        }

        CheckIdsAndParents(targets, list, errors);
        return errors.Count > 0 ? CommonErrors.ValidationFailed(errors) : new PingSettings(maxConcurrency, targets);
    }

    private static PingTarget? ParseTarget(JsonElement item, string path, Defaults defs, List<FieldError> errors)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "object"));
            return null;
        }

        var count = errors.Count;
        var id = String(item, "id", path + "/id", 64, required: true, errors);
        if (id is not null && !_id.IsMatch(id))
        {
            errors.Add(CommonErrors.InvalidFormatAt(path + "/id", "^[A-Za-z0-9._-]{1,64}$"));
        }

        var name = String(item, "name", path + "/name", 200, required: false, errors) ?? id;
        var kindText = String(item, "kind", path + "/kind", 8, required: false, errors) ?? "icmp";
        CheckKind? kind = kindText switch
        {
            "icmp" => CheckKind.Icmp,
            "tcp" => CheckKind.Tcp,
            "http" => CheckKind.Http,
            _ => null,
        };
        if (kind is null)
        {
            errors.Add(CommonErrors.NotAllowedAt(path + "/kind", ["icmp", "tcp", "http"]));
        }

        var address = String(item, "address", path + "/address", 2048, required: true, errors);
        int? port = item.TryGetProperty("port", out var p) && p.ValueKind != JsonValueKind.Null ? Int(item, "port", path + "/port", 0, 1, 65535, errors) : null;
        if (kind == CheckKind.Tcp && port is null)
        {
            errors.Add(CommonErrors.RequiredAt(path + "/port"));
        }

        var interval = Duration(item, "interval", path + "/interval", defs.Interval, TimeSpan.FromSeconds(5), TimeSpan.FromHours(1), errors);
        var timeout = Duration(item, "timeout", path + "/timeout", defs.Timeout, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(30), errors);
        var overridden = Present(item, "interval") || Present(item, "timeout");
        if (overridden && timeout >= interval)
        {
            errors.Add(FieldError.Create(path + "/timeout", ErrorCode.FromTrusted(TimeoutNotBelowIntervalCode), ("interval", Iso(interval))));
        }

        var samples = Int(item, "samples", path + "/samples", defs.Samples, 1, 10, errors);
        var downAfter = Int(item, "downAfter", path + "/downAfter", defs.DownAfter, 1, 20, errors);
        var upAfter = Int(item, "upAfter", path + "/upAfter", defs.UpAfter, 1, 20, errors);
        var degradedRtt = Duration(item, "degradedRtt", path + "/degradedRtt", defs.DegradedRtt, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(30), errors);
        var degradedLoss = Number(item, "degradedLoss", path + "/degradedLoss", defs.DegradedLoss, 0, 100, errors);
        var parent = String(item, "parent", path + "/parent", 64, required: false, errors);
        HttpOptions? http = null;
        if (kind == CheckKind.Http)
        {
            http = ParseHttp(item, path, address, errors);
        }

        return errors.Count > count || id is null || address is null || kind is null
            ? null
            : new PingTarget(id, name!, kind.Value, address, port, interval, timeout, samples, downAfter, upAfter, degradedRtt, degradedLoss, parent, http);
    }

    private static HttpOptions? ParseHttp(JsonElement item, string path, string? address, List<FieldError> errors)
    {
        var h = item.TryGetProperty("http", out var http) && http.ValueKind == JsonValueKind.Object ? http : default;
        var hp = path + "/http";
        var method = String(h, "method", hp + "/method", 8, required: false, errors) ?? "GET";
        if (method is not ("GET" or "HEAD"))
        {
            errors.Add(CommonErrors.NotAllowedAt(hp + "/method", ["GET", "HEAD"]));
        }

        var expectedText = String(h, "expectedStatus", hp + "/expectedStatus", 200, required: false, errors) ?? "200-399";
        var expected = ParseExpectedStatus(expectedText);
        if (expected is null)
        {
            errors.Add(FieldError.Create(hp + "/expectedStatus", ErrorCode.FromTrusted(InvalidStatusCode), ("value", expectedText)));
        }

        var contentMatch = String(h, "contentMatch", hp + "/contentMatch", 200, required: false, errors);
        Regex? regex = null;
        if (contentMatch is not null)
        {
            try
            {
                regex = new Regex(contentMatch, RegexOptions.CultureInvariant, _regexTimeout);
            }
            catch (ArgumentException)
            {
                errors.Add(FieldError.Create(hp + "/contentMatch", ErrorCode.FromTrusted(InvalidRegexCode)));
            }
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (h.ValueKind == JsonValueKind.Object && h.TryGetProperty("headers", out var hs) && hs.ValueKind != JsonValueKind.Null)
        {
            if (hs.ValueKind != JsonValueKind.Object)
            {
                errors.Add(CommonErrors.InvalidFormatAt(hp + "/headers", "object"));
            }
            else
            {
                foreach (var header in hs.EnumerateObject())
                {
                    if (header.Value.ValueKind != JsonValueKind.String)
                    {
                        errors.Add(CommonErrors.InvalidFormatAt(hp + "/headers/" + header.Name, "string"));
                        continue;
                    }

                    headers[header.Name] = header.Value.GetString()!;
                }

                if (headers.Count > 10)
                {
                    errors.Add(CommonErrors.OutOfRangeAt(hp + "/headers", 0, 10));
                }
            }
        }

        var tls = h.ValueKind == JsonValueKind.Object && h.TryGetProperty("tls", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
        var modeText = String(tls, "mode", hp + "/tls/mode", 16, required: false, errors) ?? "system";
        TlsMode? mode = modeText switch
        {
            "system" => TlsMode.System,
            "customCa" => TlsMode.CustomCa,
            "pin" => TlsMode.Pin,
            _ => null,
        };
        if (mode is null)
        {
            errors.Add(CommonErrors.NotAllowedAt(hp + "/tls/mode", ["system", "customCa", "pin"]));
        }

        var customCa = String(tls, "customCaPem", hp + "/tls/customCaPem", 65_536, required: mode == TlsMode.CustomCa, errors);
        var pin = String(tls, "pinSha256", hp + "/tls/pinSha256", 128, required: mode == TlsMode.Pin, errors);
        var allowHttp = h.ValueKind == JsonValueKind.Object && h.TryGetProperty("allowHttp", out var ah) && ah.ValueKind == JsonValueKind.True;
        var warningDays = Int(h, "certificateWarningDays", hp + "/certificateWarningDays", 30, 0, 365, errors);
        if (address is not null)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add(CommonErrors.InvalidFormatAt(path + "/address", "http(s) URL"));
            }
            else if (uri.Scheme == Uri.UriSchemeHttp && !allowHttp)
            {
                errors.Add(FieldError.Create(path + "/address", ErrorCode.FromTrusted(HttpNotAllowedCode)));
            }
        }

        return expected is null || mode is null ? null
            : new HttpOptions(method, expected, contentMatch, regex, headers, mode.Value, customCa, pin, allowHttp, warningDays);
    }

    private static bool Present(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

    /// <summary>Parses <c>200-399</c>, <c>200,204</c> or a mix (<c>200-299,304</c>); <see langword="null"/> when invalid (PING-U-009).</summary>
    public static IReadOnlyList<StatusRange>? ParseExpectedStatus(string text)
    {
        var ranges = new List<StatusRange>();
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries))
        {
            var bounds = part.Split('-', StringSplitOptions.TrimEntries);
            if (bounds.Length is < 1 or > 2 || !int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out var min)
                || !int.TryParse(bounds[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var max) || min < 100 || max > 599 || min > max)
            {
                return null;
            }

            ranges.Add(new StatusRange(min, max));
        }

        return ranges.Count == 0 ? null : ranges;
    }

    private static void CheckIdsAndParents(List<PingTarget> targets, JsonElement list, List<FieldError> errors)
    {
        string PathOf(string id, string field)
        {
            var index = 0;
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.String && v.GetString() == id)
                {
                    return "/targets/" + index.ToString(CultureInfo.InvariantCulture) + "/" + field;
                }

                index++;
            }

            return "/targets";
        }

        var byId = new Dictionary<string, PingTarget>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            if (!byId.TryAdd(target.Id, target))
            {
                // the second occurrence: its own index in the list
                var seen = 0;
                var position = 0;
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.String && v.GetString() == target.Id && seen++ == 1)
                    {
                        break;
                    }

                    position++;
                }

                errors.Add(CommonErrors.DuplicateAt("/targets/" + position.ToString(CultureInfo.InvariantCulture) + "/id", target.Id));
            }
        }

        foreach (var target in targets.Where(t => t.Parent is not null))
        {
            if (!byId.ContainsKey(target.Parent!))
            {
                errors.Add(FieldError.Create(PathOf(target.Id, "parent"), ErrorCode.FromTrusted(ParentUnknownCode), ("parent", target.Parent)));
            }
        }

        // cycles: follow parents; a chain longer than the target count, or one returning to its start, is a cycle
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { target.Id };
            var current = target;
            while (current.Parent is { } parentId && byId.TryGetValue(parentId, out var parent))
            {
                if (!visited.Add(parentId))
                {
                    if (parentId == target.Id && reported.Add(target.Id))
                    {
                        errors.Add(FieldError.Create(PathOf(target.Id, "parent"), ErrorCode.FromTrusted(ParentCycleCode), ("parent", target.Parent)));
                    }

                    break;
                }

                current = parent;
            }
        }
    }

    /// <summary>The ISO 8601 text of a duration.</summary>
    public static string Iso(TimeSpan value) => XmlConvert.ToString(value);

    private static string? String(JsonElement o, string name, string path, int maxLength, bool required, List<FieldError> errors)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            if (required)
            {
                errors.Add(CommonErrors.RequiredAt(path));
            }

            return null;
        }

        if (v.ValueKind != JsonValueKind.String)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "string"));
            return null;
        }

        var s = v.GetString()!;
        if (s.Length > maxLength)
        {
            errors.Add(CommonErrors.TooLongAt(path, maxLength));
            return null;
        }

        if (required && string.IsNullOrWhiteSpace(s))
        {
            errors.Add(CommonErrors.RequiredAt(path));
            return null;
        }

        return s;
    }

    private static int Int(JsonElement o, string name, string path, int fallback, int min, int max, List<FieldError> errors)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var value))
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "integer"));
            return fallback;
        }

        if (value < min || value > max)
        {
            errors.Add(CommonErrors.OutOfRangeAt(path, min, max));
            return fallback;
        }

        return value;
    }

    private static double Number(JsonElement o, string name, string path, double fallback, double min, double max, List<FieldError> errors)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        if (v.ValueKind != JsonValueKind.Number)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "number"));
            return fallback;
        }

        var value = v.GetDouble();
        if (value < min || value > max)
        {
            errors.Add(CommonErrors.OutOfRangeAt(path, (long)min, (long)max));
            return fallback;
        }

        return value;
    }

    private static TimeSpan Duration(JsonElement o, string name, string path, TimeSpan fallback, TimeSpan min, TimeSpan max, List<FieldError> errors)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        TimeSpan value;
        try
        {
            value = v.ValueKind == JsonValueKind.String ? XmlConvert.ToTimeSpan(v.GetString()!) : throw new FormatException();
        }
        catch (FormatException)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "ISO 8601 duration"));
            return fallback;
        }

        if (value < min || value > max)
        {
            errors.Add(FieldError.Create(path, CommonErrorCodes.ValueOutOfRange, ("min", Iso(min)), ("max", Iso(max))));
            return fallback;
        }

        return value;
    }
}
