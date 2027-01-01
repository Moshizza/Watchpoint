using System.Xml.Linq;
using Watchpoint.Integration.Cameras.Auth;

namespace Watchpoint.Integration.Cameras.Onvif;

/// <summary>A media profile of a camera.</summary>
/// <param name="Token">Its token.</param>
/// <param name="Name">Its name.</param>
/// <param name="Codec"><c>h264</c>, <c>h265</c>, <c>mjpeg</c>, or <see langword="null"/> for another.</param>
/// <param name="Width">The width in pixels, 0 when it is not known.</param>
/// <param name="Height">The height.</param>
/// <param name="FrameRate">The pictures per second.</param>
/// <param name="Bitrate">The limit in kbit/s.</param>
/// <param name="Audio">Whether it has sound.</param>
/// <param name="PtzConfiguration">The token of its PTZ configuration, if the camera can move with it.</param>
/// <param name="PtzNode">The token of the PTZ node of that configuration.</param>
internal sealed record MediaProfile(string Token, string? Name, string? Codec, int Width, int Height, double? FrameRate, double? Bitrate, bool Audio, string? PtzConfiguration,
    string? PtzNode = null)
{
    /// <summary>Gets the size of the picture.</summary>
    public long Pixels => (long)Width * Height;
}

/// <summary>
/// The media service of a camera: the new one (ver20) where the camera has it, since only that one knows H.265, else the old one (ver10).
/// </summary>
internal sealed class MediaService(OnvifClient client, CameraAddress address, CameraServices services, SignIn signIn = SignIn.Person)
{
    private const int MaxProfiles = 64;
    private const string Old = "http://www.onvif.org/ver10/media/wsdl";
    private const string New = "http://www.onvif.org/ver20/media/wsdl";
    private static readonly XNamespace _tt = "http://www.onvif.org/ver10/schema";
    private bool _new = services.Media2 is not null;

    /// <summary>The profiles.</summary>
    public async ValueTask<IReadOnlyList<MediaProfile>> GetProfilesAsync(CancellationToken ct)
    {
        if (_new)
        {
            try
            {
                var profiles = Read(await CallAsync("GetProfiles", ct, new XElement((XNamespace)New + "Type", "All")).ConfigureAwait(false));
                if (profiles.Count > 0 || services.Media is null)
                {
                    return profiles;
                }
            }
            catch (CameraException ex) when (services.Media is not null && ex.Failure is CameraFailure.NotSupported or CameraFailure.Fault or CameraFailure.BadAnswer)
            {
                // Announced and not there: the old one has the profiles.
            }

            _new = false;
        }

        return services.Media is null ? [] : Read(await CallAsync("GetProfiles", ct).ConfigureAwait(false));
    }

    /// <summary>The address of the stream of a profile, over TCP.</summary>
    public async ValueTask<Uri?> GetStreamAsync(string profile, CancellationToken ct)
    {
        var body = _new
            ? await CallAsync("GetStreamUri", ct, Element("Protocol", "RTSP"), Element("ProfileToken", profile)).ConfigureAwait(false)
            : await CallAsync("GetStreamUri", ct,
                Element("StreamSetup", new XElement(_tt + "Stream", "RTP-Unicast"), new XElement(_tt + "Transport", new XElement(_tt + "Protocol", "RTSP"))),
                Element("ProfileToken", profile)).ConfigureAwait(false);
        return address.Stream(body.First("Uri").Text(2048));
    }

    /// <summary>The address of the picture of a profile, or <see langword="null"/> when the camera has none.</summary>
    public async ValueTask<Uri?> GetSnapshotAsync(string profile, CancellationToken ct)
    {
        try
        {
            return address.Service((await CallAsync("GetSnapshotUri", ct, Element("ProfileToken", profile)).ConfigureAwait(false)).First("Uri").Text(2048));
        }
        catch (CameraException ex) when (ex.Failure is CameraFailure.NotSupported or CameraFailure.Fault or CameraFailure.BadAnswer)
        {
            return null;
        }
    }

    private XNamespace Space => _new ? New : Old;

    private XElement Element(string name, params object[] content) => new(Space + name, content);

    private ValueTask<XElement> CallAsync(string name, CancellationToken ct, params object[] content) =>
        client.CallAsync((_new ? services.Media2 : services.Media)!, $"{Space.NamespaceName}/{name}", new XElement(Space + name, content), signIn, ct);

    private static List<MediaProfile> Read(XElement body)
    {
        var profiles = new List<MediaProfile>();
        foreach (var profile in body.First("GetProfilesResponse").Children("Profiles").Take(MaxProfiles))
        {
            var configurations = profile.Child("Configurations");
            var video = configurations.Child("VideoEncoder") ?? profile.Child("VideoEncoderConfiguration");
            var ptz = configurations.Child("PTZ") ?? profile.Child("PTZConfiguration");
            if (profile.Token() is not { } token || video is null)
            {
                continue;
            }

            var (size, rate) = (video.Child("Resolution"), video.Child("RateControl"));
            profiles.Add(new MediaProfile(token, profile.Child("Name").Text(), Codec(video.Child("Encoding").Text()), Size(size.Child("Width")), Size(size.Child("Height")),
                rate.Child("FrameRateLimit").Number(), rate.Child("BitrateLimit").Number(),
                (configurations.Child("AudioEncoder") ?? profile.Child("AudioEncoderConfiguration")) is not null, ptz?.Token(), ptz.Child("NodeToken").Text(256)));
        }

        return profiles;
    }

    private static int Size(XElement? element) => element.Number() is { } number and > 0 and < 100_000 ? (int)number : 0;

    private static string? Codec(string? encoding) => encoding?.ToUpperInvariant() switch
    {
        "H264" => "h264",
        "H265" => "h265",
        "JPEG" => "mjpeg",
        _ => null,
    };
}

/// <summary>Which profiles are the main and the sub stream (spec C-RTSP §5.2).</summary>
internal static class ProfileSelection
{
    /// <summary>
    /// The largest and the smallest picture in H.264 or H.265, in other codecs only when there is nothing else; of two of the same size the one
    /// that more clients can show, then the one with more pictures. A configured token wins.
    /// </summary>
    /// <returns>The streams; no sub stream when the camera has one profile only. <c>Missing</c>: a configured token the camera does not have.</returns>
    public static (MediaProfile? Main, MediaProfile? Sub, bool Missing) Choose(IReadOnlyList<MediaProfile> profiles, string? mainToken, string? subToken)
    {
        MediaProfile? Named(string? token) => token is null ? null : profiles.FirstOrDefault(p => p.Token == token);
        var usable = profiles.Where(p => p.Codec is "h264" or "h265").ToList();
        if (usable.Count == 0)
        {
            usable = [.. profiles.Where(p => p.Codec is not null)];
        }

        IOrderedEnumerable<MediaProfile> Best(IOrderedEnumerable<MediaProfile> bySize) => bySize.ThenBy(p => p.Codec == "h264" ? 0 : 1).ThenByDescending(p => p.FrameRate ?? 0);
        var main = Named(mainToken) ?? Best(usable.OrderByDescending(p => p.Pixels)).FirstOrDefault();
        var sub = Named(subToken) ?? Best(usable.Where(p => p != main && p.Pixels < (main?.Pixels ?? 0)).OrderBy(p => p.Pixels)).FirstOrDefault();
        return (main, sub, (mainToken is not null && Named(mainToken) is null) || (subToken is not null && Named(subToken) is null));
    }
}
