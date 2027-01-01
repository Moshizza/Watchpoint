using Microsoft.Extensions.Logging;

namespace Watchpoint.Integration.Cameras;

/// <summary>Log events of the camera connector (spec C-RTSP §8, ids 5500–5599). Errors are texts of <see cref="CameraException"/>: none holds what is secret.</summary>
internal static partial class CamerasLog
{
    [LoggerMessage(EventId = 5500, Level = LogLevel.Information, Message = "Camera {CameraId} ONVIF session ready ({Manufacturer} {Model}, {Profiles} profiles)")]
    public static partial void SessionReady(ILogger logger, string cameraId, string? manufacturer, string? model, int profiles);

    [LoggerMessage(EventId = 5501, Level = LogLevel.Warning, Message = "Camera {CameraId} unreachable: {Error}")]
    public static partial void Unreachable(ILogger logger, string cameraId, string error);

    [LoggerMessage(EventId = 5502, Level = LogLevel.Warning, Message = "Camera {CameraId} clock drift {Drift}")]
    public static partial void ClockDrift(ILogger logger, string cameraId, TimeSpan drift);

    [LoggerMessage(EventId = 5503, Level = LogLevel.Information, Message = "Camera {CameraId} answers again")]
    public static partial void Reachable(ILogger logger, string cameraId);

    [LoggerMessage(EventId = 5504, Level = LogLevel.Warning, Message = "Camera {CameraId} answers, but ONVIF does not work: {Error}")]
    public static partial void SessionFailed(ILogger logger, string cameraId, string error);

    [LoggerMessage(EventId = 5505, Level = LogLevel.Warning, Message = "Camera {CameraId} answers, but its main stream does not work: {Error}")]
    public static partial void StreamFailed(ILogger logger, string cameraId, string error);

    [LoggerMessage(EventId = 5506, Level = LogLevel.Error, Message = "The supervision of camera {CameraId} failed once and goes on")]
    public static partial void RoundFailed(ILogger logger, Exception exception, string cameraId);

    [LoggerMessage(EventId = 5507, Level = LogLevel.Information, Message = "Camera connector started: {Onvif} cameras with ONVIF, {Rtsp} with RTSP only")]
    public static partial void Started(ILogger logger, int onvif, int rtsp);

    [LoggerMessage(EventId = 5508, Level = LogLevel.Warning, Message = "Camera {CameraId} gives no events: {Error}")]
    public static partial void EventsFailed(ILogger logger, string cameraId, string error);

    [LoggerMessage(EventId = 5520, Level = LogLevel.Information, Message = "WS-Discovery found {Count} devices on {Interface}")]
    public static partial void Discovered(ILogger logger, int count, string @interface);
}

/// <summary>The message keys the connector emits, resolved as <c>packages.watchpoint.integration.cameras.&lt;key&gt;</c>.</summary>
internal static class CamerasMessages
{
    public const string TestSummary = "messages.test.summary";
    public const string TestEmpty = "messages.test.empty";

    /// <summary>What a problem is and what to do, with the name of the camera.</summary>
    public static string Problem(string problem) => "messages.problem." + problem;

    /// <summary>The password was refused before, so nothing was sent; with the name of the camera and the minutes to the next try.</summary>
    public const string PasswordNotSent = "messages.passwordNotSent";

    /// <summary>The result of a diagnostic action.</summary>
    public static string Diagnostic(string action) => "messages.diagnostics." + action;

    /// <summary>The name of a value in the diagnostics.</summary>
    public static string Item(string id) => "diagnostics." + id;

    /// <summary>The camera does not answer a command.</summary>
    public const string CameraOffline = "messages.command.offline";

    /// <summary>The preset of a command does not exist.</summary>
    public const string PresetNotFound = "messages.command.presetNotFound";

    /// <summary>The camera did not do what a command says.</summary>
    public const string MoveRefused = "messages.command.refused";

    /// <summary>The connection does not have the camera.</summary>
    public const string CameraUnknown = "messages.command.cameraUnknown";

    /// <summary>Every key, for the test of the translations.</summary>
    public static IReadOnlyList<string> All { get; } = [TestSummary, TestEmpty, CameraOffline, PresetNotFound, MoveRefused, CameraUnknown, PasswordNotSent, .. CameraProblems.All.Select(Problem),
        .. new[] { CamerasConnector.DiscoverAction, CamerasConnector.ProbeAction, CamerasConnector.TopicsAction, CamerasConnector.RtspAction }.SelectMany(a => new[] { Diagnostic(a), "diagnostics.actions." + a }),
        .. CamerasConnector.DiagnosticItems.Select(Item)];
}
