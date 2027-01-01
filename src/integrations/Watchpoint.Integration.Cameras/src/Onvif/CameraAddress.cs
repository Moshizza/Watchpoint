namespace Watchpoint.Integration.Cameras.Onvif;

/// <summary>
/// The addresses of one camera (spec C-RTSP §5.2). A camera behind address translation reports its inner address, and one that is not
/// what it should be could report any: of what it says only the path, the query and the port are used. Host and scheme are always the
/// configured ones.
/// </summary>
internal sealed class CameraAddress
{
    private const int MaxLength = 2048;

    /// <summary>The port the camera believes its device service has, when it said so.</summary>
    private int? _reportedPort;

    /// <summary>Creates the addresses of a camera.</summary>
    /// <param name="deviceService">The configured address of the device service, without user and password.</param>
    public CameraAddress(Uri deviceService) => DeviceService = deviceService;

    /// <summary>Gets the device service.</summary>
    public Uri DeviceService { get; }

    /// <summary>Whether SOAP and pictures are encrypted.</summary>
    public bool Encrypted => DeviceService.Scheme == Uri.UriSchemeHttps;

    /// <summary>Remembers where the camera believes its device service is: that port was translated to the configured one.</summary>
    public void LearnOwn(string? reported) => _reportedPort = Read(reported, Uri.UriSchemeHttp, Uri.UriSchemeHttps) is { } own && own.Scheme == DeviceService.Scheme ? own.Port : null;

    /// <summary>The address to use for a service or a picture, or <see langword="null"/> when the camera reported none that is usable.</summary>
    public Uri? Service(string? reported)
    {
        if (Read(reported, Uri.UriSchemeHttp, Uri.UriSchemeHttps) is not { } uri)
        {
            return null;
        }

        // The other scheme has another port: the configured one is the only one known for ours.
        var known = uri.Scheme == DeviceService.Scheme && uri.Port != (_reportedPort ?? DeviceService.Port);
        return On(DeviceService.Scheme, known ? uri.Port : DeviceService.Port, uri);
    }

    /// <summary>The address to use for a stream, or <see langword="null"/> when the camera reported none that is usable.</summary>
    public Uri? Stream(string? reported) => Read(reported, "rtsp", "rtsps") is { } uri ? On(uri.Scheme, uri.Port > 0 ? uri.Port : DefaultPort(uri.Scheme), uri) : null;

    /// <summary>The port of a scheme of RTSP.</summary>
    public static int DefaultPort(string scheme) => scheme == "rtsps" ? 322 : 554;

    private Uri? On(string scheme, int port, Uri reported)
    {
        var host = DeviceService.HostNameType == UriHostNameType.IPv6 ? DeviceService.Host : DeviceService.IdnHost;
        return Uri.TryCreate($"{scheme}://{host}:{port}{Escaped(reported.PathAndQuery)}", UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 ? uri : null;
    }

    /// <summary>What the media gateway takes for text only (VID §4) is written as an escape.</summary>
    private static string Escaped(string path) =>
        path.Replace("{", "%7B", StringComparison.Ordinal).Replace("}", "%7D", StringComparison.Ordinal).Replace("\\", "%5C", StringComparison.Ordinal);

    private static Uri? Read(string? text, params ReadOnlySpan<string> schemes) =>
        text is { Length: > 0 and <= MaxLength } && !text.Any(char.IsControl) && Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)
        && schemes.Contains(uri.Scheme) && uri.PathAndQuery.StartsWith('/') ? uri : null;
}
