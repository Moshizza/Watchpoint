using System.Globalization;
using System.Net;
using System.Text.Json;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Discovery;
using Watchpoint.Integration.Cameras.Onvif;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Cameras;

/// <summary>Diagnostics of the cameras (spec C-RTSP §5.5, §7): discover, probe, topics, rtsp. None changes a camera, and no result holds what is secret.</summary>
public sealed partial class CamerasConnector : IDiagnostics
{
    /// <summary>Searches the networks of the node for cameras.</summary>
    public const string DiscoverAction = "discover";

    /// <summary>What a camera has: services, profiles, PTZ.</summary>
    public const string ProbeAction = "probe";

    /// <summary>What a camera can tell by itself, and has told.</summary>
    public const string TopicsAction = "topics";

    /// <summary>Whether the streams of a camera are there.</summary>
    public const string RtspAction = "rtsp";

    internal const string UnknownCameraCode = "cameras.diagnostics.unknown_camera";
    internal const string UnknownActionCode = "cameras.diagnostics.unknown_action";
    internal const string UnknownInterfaceCode = "cameras.diagnostics.unknown_interface";
    internal const string WithoutOnvifCode = "cameras.diagnostics.without_onvif";
    internal const string SwitchedOffCode = "cameras.diagnostics.switched_off";

    /// <summary>Every code above, for the test of the translations.</summary>
    internal static IReadOnlyList<string> DiagnosticCodes { get; } = [UnknownCameraCode, UnknownActionCode, UnknownInterfaceCode, WithoutOnvifCode, SwitchedOffCode];

    /// <summary>Every value of <see cref="GetDiagnosticsAsync"/>, for the test of the translations.</summary>
    internal static IReadOnlyList<string> DiagnosticItems { get; } = ["camerasOnline", "camerasDegraded", "camerasOffline", "camerasUnknown"];

    /// <summary>Gets or sets where cameras are searched: another place than all cameras of the network in a test.</summary>
    internal (Func<IReadOnlyList<IPAddress>> From, IPEndPoint To) Search { get; set; } = (WsDiscoveryProbe.Interfaces, WsDiscoveryProbe.Group);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<DiagnosticItem>> GetDiagnosticsAsync(CancellationToken ct)
    {
        var states = _cameras.Values.Select(c => c.State?.Connectivity).ToList();
        DiagnosticItem Item(string id, Connectivity? connectivity, DiagnosticLevel level)
        {
            var count = states.Count(s => s == connectivity);
            return new(id, ConnectorMessage.Of(CamerasMessages.Item(id)), WpValue.Int(count), count > 0 ? level : DiagnosticLevel.Info);
        }

        return ValueTask.FromResult<IReadOnlyList<DiagnosticItem>>(
        [
            Item("camerasOnline", Connectivity.Online, DiagnosticLevel.Info),
            Item("camerasDegraded", Connectivity.Degraded, DiagnosticLevel.Warning),
            Item("camerasOffline", Connectivity.Offline, DiagnosticLevel.Error),
            Item("camerasUnknown", null, DiagnosticLevel.Info),
        ]);
    }

    /// <inheritdoc />
    public async ValueTask<Result<ConnectorMessage>> RunActionAsync(string actionId, JsonElement args, CancellationToken ct)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        if (actionId == DiscoverAction)
        {
            return await DiscoverAsync(args, both.Token).ConfigureAwait(false);
        }

        if (actionId is not (ProbeAction or TopicsAction or RtspAction))
        {
            return CommonErrors.ValidationFailed([FieldError.Create("/actionId", ErrorCode.FromTrusted(UnknownActionCode), ("actionId", actionId))]);
        }

        if (Argument(args, "cameraId") is not { } id)
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/cameraId")]);
        }

        if (!_cameras.TryGetValue(id, out var session))
        {
            return Wrong("/cameraId", UnknownCameraCode, ("cameraId", id));
        }

        if (Context.Devices.Disabled.Contains(session.Key))
        {
            return Wrong("/cameraId", SwitchedOffCode, ("camera", session.Camera.Name));
        }

        if (actionId != RtspAction && session.Client is null)
        {
            return Wrong("/cameraId", WithoutOnvifCode, ("camera", session.Camera.Name));
        }

        try
        {
            return actionId switch
            {
                ProbeAction => await ProbeAsync(session, both.Token).ConfigureAwait(false),
                TopicsAction => await TopicsAsync(session, both.Token).ConfigureAwait(false),
                _ => await StreamsAsync(session, both.Token).ConfigureAwait(false),
            };
        }
        catch (CameraException ex)
        {
            return Problem(session, ex, CameraProblems.OnvifFailed);
        }
    }

    private async ValueTask<Result<ConnectorMessage>> DiscoverAsync(JsonElement args, CancellationToken ct)
    {
        var from = Search.From();
        if (Argument(args, "interface") is { } wanted)
        {
            var all = from;
            from = [.. all.Where(a => a.ToString() == wanted)];
            if (from.Count == 0)
            {
                return Wrong("/interface", UnknownInterfaceCode, ("interface", wanted), ("interfaces", string.Join(", ", all)));
            }
        }

        var found = await WsDiscoveryProbe.FindAsync(from, Search.To, Context.Time, ct).ConfigureAwait(false);
        var places = string.Join(", ", from);
        CamerasLog.Discovered(Logger, found.Count, places);
        var here = _settings.Cameras.Select(c => c.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var others = found.Where(f => !here.Contains(f.Address.Host)).ToList();
        return ConnectorMessage.Of(CamerasMessages.Diagnostic(DiscoverAction), ("count", found.Count), ("interfaces", places), ("known", found.Count - others.Count),
            ("cameras", Lines(others.Select(f => string.Join(" · ", new[] { f.Address.AbsoluteUri, f.Name, f.Hardware, f.Location }.OfType<string>())))));
    }

    private static async ValueTask<Result<ConnectorMessage>> ProbeAsync(CameraSession session, CancellationToken ct)
    {
        var services = await ServicesAsync(session, ct).ConfigureAwait(false);
        var profiles = await session.AskAsync("onvif.profiles", CommandPriority.Normal, new MediaService(session.Client!, session.Address!, services).GetProfilesAsync, ct).ConfigureAwait(false);
        var (main, sub, _) = ProfileSelection.Choose(profiles, session.Camera.ProfileMain, session.Camera.ProfileSub);
        var ptz = PtzFeatures.None;
        if (services.Ptz is { } service && profiles.FirstOrDefault(p => p.PtzConfiguration is not null) is { } moving)
        {
            ptz = (await session.AskAsync("onvif.ptzNodes", CommandPriority.Normal, t => new PtzService(session.Client!, service, moving.Token).LearnAsync(moving.PtzNode, t), ct).ConfigureAwait(false)).Features;
        }

        string[] names = [.. new[] { ("Media", services.Media), ("Media2", services.Media2), ("PTZ", services.Ptz), ("Events", services.Events) }.Where(s => s.Item2 is not null).Select(s => s.Item1)];
        return ConnectorMessage.Of(CamerasMessages.Diagnostic(ProbeAction), ("camera", session.Camera.Name), ("services", names.Length == 0 ? "–" : string.Join(", ", names)),
            ("ptz", ptz == PtzFeatures.None ? "–" : ptz.ToString()), ("main", KnownCameras.Text(main?.Token) ?? "–"), ("sub", KnownCameras.Text(sub?.Token) ?? "–"),
            ("profiles", Lines(profiles.Select(Line))));
    }

    private static string Line(MediaProfile profile)
    {
        var parts = new List<string?>
        {
            KnownCameras.Text(profile.Token), KnownCameras.Text(profile.Name), profile.Codec ?? "?", $"{profile.Width}×{profile.Height}",
            profile.FrameRate is { } rate ? rate.ToString("0.##", CultureInfo.InvariantCulture) + " fps" : null,
            profile.Bitrate is { } bits ? bits.ToString("0", CultureInfo.InvariantCulture) + " kbit/s" : null,
            profile.Audio ? "audio" : null, profile.PtzConfiguration is not null ? "PTZ" : null,
        };
        return string.Join(" · ", parts.OfType<string>());
    }

    private static async ValueTask<Result<ConnectorMessage>> TopicsAsync(CameraSession session, CancellationToken ct)
    {
        var services = await ServicesAsync(session, ct).ConfigureAwait(false);
        IReadOnlyList<string> offered = services.Events is not { } service ? []
            : await session.AskAsync("onvif.topics", CommandPriority.Normal, new EventsService(session.Client!, session.Address!, service).GetTopicsAsync, ct).ConfigureAwait(false);
        var seen = session.Events?.Topics ?? [];
        static string Used(CameraSignal? signal) => signal is { } s ? " → " + s.ToString().ToLowerInvariant() : string.Empty;
        return ConnectorMessage.Of(CamerasMessages.Diagnostic(TopicsAction), ("camera", session.Camera.Name),
            ("offered", Lines(offered.Select(t => t + Used(CameraEvents.SignalOf(t))))), ("seen", Lines(seen.Select(t => $"{t.Topic}: {t.Count}{Used(t.Signal)}"))));
    }

    private async ValueTask<Result<ConnectorMessage>> StreamsAsync(CameraSession session, CancellationToken ct)
    {
        if (session.Client is not null && session.Streams is null)
        {
            // Nobody has asked the camera yet for the addresses.
            await session.LookAsync(ct).ConfigureAwait(false);
        }

        var (main, sub) = (session.Streams?.Main ?? session.Camera.MainUrl, session.Streams?.Sub ?? session.Camera.SubUrl);
        if (main is null)
        {
            return ConnectorMessage.Of(CamerasMessages.Problem(session.Problem ?? CameraProblems.NoStream), ("camera", session.Camera.Name));
        }

        var lines = new List<string>();
        foreach (var (name, stream) in new[] { ("main", main), ("sub", sub) })
        {
            if (stream is null)
            {
                continue;
            }

            // Not the query: some cameras want the password there.
            var line = $"{name} · {stream.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)} · ";
            try
            {
                var found = await session.DescribeAsync(stream, ct).ConfigureAwait(false);
                lines.Add(line + (found.Codec ?? "?") + (found.Audio ? " · audio" : string.Empty));
            }
            catch (CameraException ex) when (ex.Failure is not (CameraFailure.Refused or CameraFailure.ClearPasswordOnly))
            {
                lines.Add(line + ex.Message);
            }
            catch (CameraException ex)
            {
                return Problem(session, ex, CameraProblems.StreamFailed);
            }
        }

        return ConnectorMessage.Of(CamerasMessages.Diagnostic(RtspAction), ("camera", session.Camera.Name), ("streams", Lines(lines)));
    }

    private static ValueTask<CameraServices> ServicesAsync(CameraSession session, CancellationToken ct) =>
        session.AskAsync("onvif.services", CommandPriority.Normal, new DeviceService(session.Client!, session.Address!).GetServicesAsync, ct);

    /// <summary>The same text as in the state of the camera: it says what to do.</summary>
    private ConnectorMessage Problem(CameraSession session, CameraException ex, string other) => ex is { Failure: CameraFailure.Refused, NextTry: { } next }
        ? ConnectorMessage.Of(CamerasMessages.PasswordNotSent, ("camera", session.Camera.Name), ("minutes", Math.Max(1, (int)Math.Ceiling((next - Time.GetUtcNow()).TotalMinutes))))
        : ConnectorMessage.Of(CamerasMessages.Problem(CameraProblems.Of(ex.Failure, ex.Answered ? other : CameraProblems.Unreachable)), ("camera", session.Camera.Name));

    private static Result<ConnectorMessage> Wrong(string path, string code, params (string, object?)[] args) =>
        CommonErrors.ValidationFailed([FieldError.Create(path, ErrorCode.FromTrusted(code), args)]);

    private static string Lines(IEnumerable<string> lines) => string.Join('\n', lines) is { Length: > 0 } text ? text : "–";

    private static string? Argument(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
}
