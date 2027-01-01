using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Cameras.Auth;

namespace Watchpoint.Integration.Cameras.Onvif;

/// <summary>What the PTZ node of a camera can do.</summary>
/// <param name="PanTilt">It turns at a speed.</param>
/// <param name="Zoom">It zooms at a speed.</param>
/// <param name="Presets">It keeps positions.</param>
/// <param name="Home">It has a home position.</param>
/// <param name="PanTiltInPicture">It can be told a point of the picture to look at.</param>
/// <param name="ZoomInPicture">It can be told a part of the picture to fill it with.</param>
internal sealed record PtzAbilities(bool PanTilt, bool Zoom, bool Presets, bool Home, bool PanTiltInPicture, bool ZoomInPicture)
{
    /// <summary>What every camera with a PTZ service must be able to do, for one that does not describe itself.</summary>
    public static readonly PtzAbilities Least = new(true, false, true, false, false, false);

    /// <summary>Gets the same for the node.</summary>
    public PtzFeatures Features => (PanTilt || Zoom ? PtzFeatures.ContinuousMove : 0) | (Presets ? PtzFeatures.Presets : 0) | (Home ? PtzFeatures.Home : 0)
        | (PanTiltInPicture ? PtzFeatures.ClickToCentre : 0) | (PanTiltInPicture && ZoomInPicture ? PtzFeatures.AreaZoom : 0);
}

/// <summary>The PTZ service (ver20) of a camera, for one profile (spec C-RTSP §5.4).</summary>
internal sealed class PtzService(OnvifClient client, Uri service, string profile)
{
    /// <summary>The camera turns to a point of the picture: the middle is (0, 0), the upper right corner (1, 1).</summary>
    public const string PanTiltInPicture = "http://www.onvif.org/ver10/tptz/PanTiltSpaces/TranslationSpaceFov";

    /// <summary>The width of the picture divided by that of the wanted part: more than 1 is closer.</summary>
    public const string ZoomInPicture = "http://www.onvif.org/ver10/tptz/ZoomSpaces/TranslationSpaceFov";

    private const int MaxPresets = 256;
    private const int MaxToken = 64;
    private static readonly XNamespace _ptz = "http://www.onvif.org/ver20/ptz/wsdl";
    private static readonly XNamespace _tt = "http://www.onvif.org/ver10/schema";

    /// <summary>Gets what the camera can do.</summary>
    public PtzAbilities Abilities { get; private set; } = PtzAbilities.Least;

    /// <summary>Gets a value indicating whether the camera ends a move by itself when it is told after which time.</summary>
    public bool KnowsLimit { get; private set; } = true;

    /// <summary>Asks the camera what it can do.</summary>
    /// <param name="node">The PTZ node of the profile; the first one when it is not known.</param>
    /// <param name="ct">Cancellation.</param>
    public async ValueTask<PtzAbilities> LearnAsync(string? node, CancellationToken ct)
    {
        try
        {
            var nodes = (await CallAsync("GetNodes", ct).ConfigureAwait(false)).First("GetNodesResponse").Children("PTZNode").ToList();
            if ((nodes.FirstOrDefault(n => node is not null && n.Token() == node) ?? nodes.FirstOrDefault()) is { } found)
            {
                var spaces = found.Child("SupportedPTZSpaces");
                bool Has(string name, string? uri = null) => spaces.Children(name).Any(s => uri is null || s.Child("URI").Text(256) == uri);
                Abilities = new PtzAbilities(Has("ContinuousPanTiltVelocitySpace"), Has("ContinuousZoomVelocitySpace"), found.Child("MaximumNumberOfPresets").Number() is not <= 0,
                    found.Child("HomeSupported").Text() is "true" or "1", Has("RelativePanTiltTranslationSpace", PanTiltInPicture), Has("RelativeZoomTranslationSpace", ZoomInPicture));
            }
        }
        catch (CameraException ex) when (ex.Failure is CameraFailure.NotSupported or CameraFailure.Fault or CameraFailure.BadAnswer)
        {
            // It does not describe itself: what it must be able to do is offered.
        }

        return Abilities;
    }

    /// <summary>Moves until the next operation, or for <paramref name="limit"/>. Without a limit for the camera <see cref="KnowsLimit"/> is false afterwards, and the caller stops it.</summary>
    public async ValueTask MoveAsync(double pan, double tilt, double zoom, TimeSpan limit, CancellationToken ct)
    {
        // An axis that is not named goes on as before, and one that the camera does not have is an error.
        var velocity = Element("Velocity", Abilities.PanTilt ? Vector("PanTilt", pan, tilt, null) : null, Abilities.Zoom ? Vector("Zoom", zoom, null, null) : null);
        if (KnowsLimit)
        {
            try
            {
                await CallAsync("ContinuousMove", ct, Profile, velocity, Element("Timeout", XmlConvert.ToString(limit))).ConfigureAwait(false);
                return;
            }
            catch (CameraException ex) when (ex.Code == "TimeoutNotSupported")
            {
                KnowsLimit = false;
            }
        }

        await CallAsync("ContinuousMove", ct, Profile, velocity).ConfigureAwait(false);
    }

    /// <summary>Ends a move.</summary>
    /// <param name="signIn"><see cref="SignIn.Stop"/> for the end of a move that the camera had accepted.</param>
    /// <param name="ct">Cancellation.</param>
    public async ValueTask StopAsync(SignIn signIn, CancellationToken ct) =>
        await CallAsync("Stop", signIn, ct, Profile, Element("PanTilt", "true"), Element("Zoom", "true")).ConfigureAwait(false);

    /// <summary>Looks at a point of the picture (0 to 1 from the left and from the top) and goes closer by a factor.</summary>
    public async ValueTask LookAtAsync(double x, double y, double? factor, CancellationToken ct) =>
        await CallAsync("RelativeMove", ct, Profile, Element("Translation", Vector("PanTilt", (2 * x) - 1, 1 - (2 * y), PanTiltInPicture),
            factor is { } closer && Abilities.ZoomInPicture ? Vector("Zoom", closer, null, ZoomInPicture) : null)).ConfigureAwait(false);

    /// <summary>Goes to a preset position.</summary>
    public async ValueTask GoToPresetAsync(string preset, CancellationToken ct) => await CallAsync("GotoPreset", ct, Profile, Element("PresetToken", preset)).ConfigureAwait(false);

    /// <summary>Goes to the home position.</summary>
    public async ValueTask GoHomeAsync(CancellationToken ct) => await CallAsync("GotoHomePosition", ct, Profile).ConfigureAwait(false);

    /// <summary>The preset positions.</summary>
    public async ValueTask<IReadOnlyList<PtzPreset>> GetPresetsAsync(CancellationToken ct) =>
        [.. (await CallAsync("GetPresets", ct, Profile).ConfigureAwait(false)).First("GetPresetsResponse").Children("Preset")
            .Select(p => (Token: p.Token(), Name: p.Child("Name").Text())).Where(p => p.Token is { Length: <= MaxToken })
            .DistinctBy(p => p.Token).Take(MaxPresets).Select(p => new PtzPreset(p.Token!, p.Name ?? p.Token!))];

    private XElement Profile => Element("ProfileToken", profile);

    private static XElement Element(string name, params object?[] content) => new(_ptz + name, content);

    private static XElement Vector(string name, double x, double? y, string? space) => new(_tt + name, new XAttribute("x", Number(x)),
        y is { } value ? new XAttribute("y", Number(value)) : null, space is null ? null : new XAttribute("space", space));

    private static string Number(double value) => Math.Round(value, 4).ToString("0.####", CultureInfo.InvariantCulture);

    private ValueTask<XElement> CallAsync(string name, CancellationToken ct, params object[] content) => CallAsync(name, SignIn.Person, ct, content);

    private ValueTask<XElement> CallAsync(string name, SignIn signIn, CancellationToken ct, params object[] content) =>
        client.CallAsync(service, $"{_ptz.NamespaceName}/{name}", new XElement(_ptz + name, content), signIn, ct);
}
