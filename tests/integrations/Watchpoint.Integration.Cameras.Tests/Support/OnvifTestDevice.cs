using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Watchpoint.Integration.Cameras.Tests.Support;

/// <summary>How the test camera wants to see its user.</summary>
public enum DeviceAuth
{
    None,
    UsernameToken,
    Digest,
    Basic,
}

/// <summary>A request the test camera got.</summary>
internal sealed record DeviceRequest(string Action, string Path, bool Token, string? Header);

/// <summary>
/// A camera that speaks ONVIF, on a port of this machine. It believes that it is at <see cref="ReportedHost"/>, port 80, as one behind
/// address translation does. What it answers can be replaced for each action.
/// </summary>
internal sealed partial class OnvifTestDevice : IAsyncDisposable
{
    public const string User = "watch";
    public const string Password = "p&ss<w0rd>\"é";
    private const string Tds = "http://www.onvif.org/ver10/device/wsdl";
    private const string Trt = "http://www.onvif.org/ver10/media/wsdl";
    private const string Tr2 = "http://www.onvif.org/ver20/media/wsdl";
    private const string Tptz = "http://www.onvif.org/ver20/ptz/wsdl";
    private const string Tt = "http://www.onvif.org/ver10/schema";
    private readonly WebApplication _app;
    private readonly TimeProvider _time;
    private readonly ConcurrentQueue<DeviceRequest> _requests = new();

    private OnvifTestDevice(WebApplication app, TimeProvider time)
    {
        (_app, _time, Ptz) = (app, time, new PtzTestNode(time));
        Events = new EventTestService(time, () => ReportedHost);
    }

    public Uri Address => new(_app.Urls.Single() + "/onvif/device_service");

    public DeviceAuth Auth { get; set; } = DeviceAuth.UsernameToken;

    /// <summary>Gets or sets the password it knows.</summary>
    public string Secret { get; set; } = Password;

    public TimeSpan ClockOffset { get; set; }

    /// <summary>Gets or sets whether its services can be asked for without a user, as ONVIF has it (PRE_AUTH).</summary>
    public bool NamesServicesToAll { get; set; }

    /// <summary>Gets or sets whether connections end without an answer, as if nobody was there.</summary>
    public bool Down { get; set; }

    public bool KnowsGetServices { get; set; } = true;

    public bool KnowsMedia2 { get; set; } = true;

    public bool KnowsPtz { get; set; } = true;

    /// <summary>Gets or sets whether it names its events service.</summary>
    public bool KnowsEvents { get; set; }

    /// <summary>Gets what it tells by itself.</summary>
    public EventTestService Events { get; }

    /// <summary>Gets what turns the camera.</summary>
    public PtzTestNode Ptz { get; }

    public string ReportedHost { get; set; } = "http://192.168.77.10";

    public string StreamUri { get; set; } = "rtsp://admin:secret@192.168.77.10:8554/{0}?a=1#x";

    /// <summary>Gets the answers that replace the usual one, by action.</summary>
    public ConcurrentDictionary<string, Func<HttpContext, Task>> Instead { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<DeviceRequest> Requests => [.. _requests];

    public int Count(string action) => _requests.Count(r => r.Action == action);

    public static async Task<OnvifTestDevice> StartAsync(TimeProvider time, int port = 0, X509Certificate2? certificate = null)
    {
        var device = Create(time, port, certificate);
        await device._app.StartAsync();
        return device;
    }

    /// <summary>A camera for where nothing can be awaited.</summary>
    public static OnvifTestDevice Start(TimeProvider time)
    {
        var device = Create(time, 0, null);
        device._app.Start();
        return device;
    }

    private static OnvifTestDevice Create(TimeProvider time, int port, X509Certificate2? certificate)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port, listen =>
        {
            if (certificate is not null)
            {
                listen.UseHttps(certificate);
            }
        }));
        var app = builder.Build();
        var device = new OnvifTestDevice(app, time);
        app.Run(device.HandleAsync);
        return device;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    public static Task WriteAsync(HttpContext context, string body, int status = 200)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/soap+xml; charset=utf-8";
        return context.Response.WriteAsync($"""<?xml version="1.0" encoding="UTF-8"?><e:Envelope xmlns:e="http://www.w3.org/2003/05/soap-envelope" xmlns:tt="{Tt}" xmlns:ter="http://www.onvif.org/ver10/error"><e:Body>{body}</e:Body></e:Envelope>""");
    }

    public static Task FaultAsync(HttpContext context, string code, int status = 400) => WriteAsync(context,
        $"<e:Fault><e:Code><e:Value>e:Sender</e:Value><e:Subcode><e:Value>ter:InvalidArgVal</e:Value><e:Subcode><e:Value>ter:{code}</e:Value></e:Subcode></e:Subcode></e:Code><e:Reason><e:Text xml:lang=\"en\">no, {User}</e:Text></e:Reason></e:Fault>",
        status);

    private async Task HandleAsync(HttpContext context)
    {
        if (Down)
        {
            context.Abort();
            return;
        }

        using var reader = new StreamReader(context.Request.Body);
        var envelope = context.Request.Method == "POST" ? XDocument.Parse(await reader.ReadToEndAsync()).Root! : null;
        var body = envelope?.Elements().Single(e => e.Name.LocalName == "Body").Elements().Single();
        var token = envelope?.Descendants().FirstOrDefault(e => e.Name.LocalName == "UsernameToken");
        var action = body?.Name.LocalName ?? "GET";
        _requests.Enqueue(new DeviceRequest(action, context.Request.Path + context.Request.QueryString, token is not null, context.Request.Headers.Authorization.ToString() is { Length: > 0 } h ? h : null));
        if (Instead.TryGetValue(action, out var instead))
        {
            await instead(context);
            return;
        }

        if (action != "GetSystemDateAndTime" && !(NamesServicesToAll && action is "GetServices" or "GetCapabilities") && !await AllowedAsync(context, token))
        {
            return;
        }

        if (body is not null && await Events.AnswerAsync(context, envelope!, body))
        {
            return;
        }

        await AnswerAsync(context, action, body);
    }

    private async Task<bool> AllowedAsync(HttpContext context, XElement? token)
    {
        var header = context.Request.Headers.Authorization.ToString();
        switch (Auth)
        {
            case DeviceAuth.UsernameToken:
                string Part(string name) => token?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value ?? string.Empty;
                var created = Part("Created");
#pragma warning disable CA5350 // As the profile says.
                var expected = Convert.ToBase64String(SHA1.HashData([.. Convert.FromBase64String(Part("Nonce")), .. Encoding.UTF8.GetBytes(created + Secret)]));
#pragma warning restore CA5350
                if (Part("Username") == User && Part("Password") == expected
                    && (DateTimeOffset.Parse(created, CultureInfo.InvariantCulture) - _time.GetUtcNow() - ClockOffset).Duration() <= TimeSpan.FromSeconds(5))
                {
                    return true;
                }

                await FaultAsync(context, "NotAuthorized");
                return false;
            case DeviceAuth.Digest when header.StartsWith("Digest ", StringComparison.Ordinal) && DigestCheck.Valid(header[7..], context.Request.Method, User, Secret):
            case DeviceAuth.Basic when header == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(User + ":" + Secret)):
            case DeviceAuth.None:
                return true;
            default:
                context.Response.StatusCode = 401;
                context.Response.Headers.WWWAuthenticate = Auth == DeviceAuth.Basic ? "Basic realm=\"cam\"" : DigestCheck.Challenge;
                return false;
        }
    }

    private Task AnswerAsync(HttpContext context, string action, XElement? body)
    {
        var profile = body?.Descendants().FirstOrDefault(e => e.Name.LocalName == "ProfileToken")?.Value;
        var media2 = body?.Name.NamespaceName == Tr2;
        var ns = body?.Name.NamespaceName;
        switch (action)
        {
            case "GetSystemDateAndTime":
                var now = (_time.GetUtcNow() + ClockOffset).UtcDateTime;
                return WriteAsync(context, $"<d:GetSystemDateAndTimeResponse xmlns:d=\"{Tds}\"><d:SystemDateAndTime><tt:UTCDateTime><tt:Time><tt:Hour>{now.Hour}</tt:Hour><tt:Minute>{now.Minute}</tt:Minute><tt:Second>{now.Second}</tt:Second></tt:Time><tt:Date><tt:Year>{now.Year}</tt:Year><tt:Month>{now.Month}</tt:Month><tt:Day>{now.Day}</tt:Day></tt:Date></tt:UTCDateTime></d:SystemDateAndTime></d:GetSystemDateAndTimeResponse>");
            case "GetServices" when KnowsGetServices:
                string Service(string space, string path) => $"<d:Service><d:Namespace>{space}</d:Namespace><d:XAddr>{ReportedHost}{path}</d:XAddr></d:Service>";
                return WriteAsync(context, $"<d:GetServicesResponse xmlns:d=\"{Tds}\">{Service(Tds, "/onvif/device_service")}{Service(Trt, "/onvif/media")}{Service(Tr2, "/onvif/media2")}{(KnowsPtz ? Service(Tptz, "/onvif/ptz") : "")}{(KnowsEvents ? Service("http://www.onvif.org/ver10/events/wsdl", "/onvif/events") : "")}</d:GetServicesResponse>");
            case "GetCapabilities":
                return WriteAsync(context, $"<d:GetCapabilitiesResponse xmlns:d=\"{Tds}\"><d:Capabilities><tt:Device><tt:XAddr>{ReportedHost}/onvif/device_service</tt:XAddr></tt:Device><tt:Events><tt:XAddr>{ReportedHost}/onvif/events</tt:XAddr></tt:Events><tt:Media><tt:XAddr>{ReportedHost}/onvif/media</tt:XAddr></tt:Media></d:Capabilities></d:GetCapabilitiesResponse>");
            case "GetDeviceInformation":
                return WriteAsync(context, $"<d:GetDeviceInformationResponse xmlns:d=\"{Tds}\"><d:Manufacturer>Acme &amp; Söhne</d:Manufacturer><d:Model>Dome \u0627</d:Model><d:FirmwareVersion>1.2.3</d:FirmwareVersion><d:SerialNumber>SN-1</d:SerialNumber></d:GetDeviceInformationResponse>");
            case "GetProfiles" when media2 && KnowsMedia2:
                return WriteAsync(context, $"<m:GetProfilesResponse xmlns:m=\"{Tr2}\">{Profile2("p-main", "H265", 3840, 2160)}{Profile2("p-sub", "H264", 640, 360)}{Profile2("p-jpeg", "JPEG", 320, 180)}</m:GetProfilesResponse>");
            case "GetProfiles" when !media2:
                return WriteAsync(context, $"<m:GetProfilesResponse xmlns:m=\"{Trt}\">{Profile1("old-main", "H264", 1920, 1080)}{Profile1("old-sub", "H264", 640, 360)}</m:GetProfilesResponse>");
            case "GetStreamUri":
                var uri = string.Format(CultureInfo.InvariantCulture, StreamUri, profile).Replace("&", "&amp;", StringComparison.Ordinal);
                return WriteAsync(context, $"<m:GetStreamUriResponse xmlns:m=\"{ns}\"><m:MediaUri><tt:Uri>{uri}</tt:Uri></m:MediaUri></m:GetStreamUriResponse>");
            case "GetSnapshotUri":
                return WriteAsync(context, $"<m:GetSnapshotUriResponse xmlns:m=\"{ns}\"><m:Uri>{ReportedHost}/snap/{profile}.jpg?x=1</m:Uri></m:GetSnapshotUriResponse>");
            default:
                return ns == Tptz && Ptz.Answer(body!) is { } answer
                    ? answer.Fault ? FaultAsync(context, answer.Text) : WriteAsync(context, $"<z:{action}Response xmlns:z=\"{Tptz}\">{answer.Text}</z:{action}Response>")
                    : FaultAsync(context, "ActionNotSupported");
        }
    }

    private static string Profile2(string token, string encoding, int width, int height) =>
        $"<m:Profiles token=\"{token}\" fixed=\"true\"><m:Name>{token}</m:Name><m:Configurations><m:VideoEncoder token=\"v\"><tt:Encoding>{encoding}</tt:Encoding>{Size(width, height)}</m:VideoEncoder><m:AudioEncoder token=\"a\"/><m:PTZ token=\"ptz1\"><tt:NodeToken>node2</tt:NodeToken></m:PTZ></m:Configurations></m:Profiles>";

    private static string Profile1(string token, string encoding, int width, int height) =>
        $"<m:Profiles token=\"{token}\"><tt:Name>{token}</tt:Name><tt:VideoEncoderConfiguration token=\"v\"><tt:Encoding>{encoding}</tt:Encoding>{Size(width, height)}</tt:VideoEncoderConfiguration></m:Profiles>";

    private static string Size(int width, int height) =>
        $"<tt:Resolution><tt:Width>{width}</tt:Width><tt:Height>{height}</tt:Height></tt:Resolution><tt:RateControl><tt:FrameRateLimit>25</tt:FrameRateLimit><tt:BitrateLimit>4096</tt:BitrateLimit></tt:RateControl>";
}

/// <summary>Checks digest answers with code of its own.</summary>
internal static partial class DigestCheck
{
    public const string Nonce = "abc/+=1";
    public const string Challenge = "Digest realm=\"the \\\"cam\\\"\", nonce=\"" + Nonce + "\", qop=\"auth,auth-int\", algorithm=MD5";

    public static bool Valid(string header, string method, string user, string password)
    {
        var parts = Part().Matches(header).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Success ? Regex.Unescape(m.Groups[2].Value) : m.Groups[3].Value, StringComparer.Ordinal);
        var name = parts.TryGetValue("username", out var plain) ? plain : Uri.UnescapeDataString(parts["username*"]["UTF-8''".Length..]);
        var ha1 = Md5($"{user}:the \"cam\":{password}");
        return name == user && parts["nonce"] == Nonce
            && parts["response"] == Md5($"{ha1}:{Nonce}:{parts["nc"]}:{parts["cnonce"]}:auth:{Md5(method + ":" + parts["uri"])}");
    }

#pragma warning disable CA5351 // As RFC 2617 says.
    private static string Md5(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
#pragma warning restore CA5351

    [GeneratedRegex("([a-z*]+)=(?:\"((?:[^\"\\\\]|\\\\.)*)\"|([^,\\s]+))")]
    private static partial Regex Part();
}
