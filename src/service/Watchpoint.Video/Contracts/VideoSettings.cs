namespace Watchpoint.Video.Contracts;

/// <summary>The settings of video (spec VID §12), section <c>Video</c>.</summary>
public sealed record VideoSettings
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Video";

    /// <summary>Gets the port of the media (UDP and TCP), the only one of the gateway that others reach.</summary>
    public int WebRtcPort { get; init; } = 8555;

    /// <summary>Gets more addresses of this node to offer to clients, e.g. the one a router shows: <c>host</c> or <c>host:port</c>. Its own are offered always.</summary>
    public IReadOnlyList<string> WebRtcCandidates { get; init; } = [];

    /// <summary>Gets how long a stream stays registered after its last viewer.</summary>
    public TimeSpan StreamIdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets the most streams of a person at a time.</summary>
    public int MaxStreamsPerUser { get; init; } = 32;

    /// <summary>Gets the most recordings this node plays at a time.</summary>
    public int MaxPlaybackSessions { get; init; } = 64;

    /// <summary>Gets how long the pictures that people take are kept. Those of alarms go with their alarm.</summary>
    public TimeSpan SnapshotRetention { get; init; } = TimeSpan.FromDays(90);

    /// <summary>Gets how long somebody keeps a camera they do not move any more (spec VID §7).</summary>
    public TimeSpan PtzHoldTime { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the longest range of an export.</summary>
    public TimeSpan MaxExportDuration { get; init; } = TimeSpan.FromHours(2);

    /// <summary>Gets how many exports of a person run at a time, on the whole site; more of them wait.</summary>
    public int MaxExportsPerUser { get; init; } = 2;

    /// <summary>Gets how long an export waits for a second person.</summary>
    public TimeSpan ExportApprovalWindow { get; init; } = TimeSpan.FromHours(4);

    /// <summary>Checks the values.</summary>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    public string? Problem() =>
        WebRtcPort is < 1 or > 65535 ? "WebRtcPort must be between 1 and 65535."
        : StreamIdleTimeout < TimeSpan.FromSeconds(1) || StreamIdleTimeout > TimeSpan.FromHours(1) ? "StreamIdleTimeout must be between 1 second and 1 hour."
        : MaxStreamsPerUser is < 1 or > 1000 ? "MaxStreamsPerUser must be between 1 and 1000."
        : MaxPlaybackSessions is < 1 or > 1000 ? "MaxPlaybackSessions must be between 1 and 1000."
        : SnapshotRetention < TimeSpan.FromDays(1) || SnapshotRetention > TimeSpan.FromDays(3650) ? "SnapshotRetention must be between 1 day and 10 years."
        : PtzHoldTime < TimeSpan.FromSeconds(1) || PtzHoldTime > TimeSpan.FromMinutes(10) ? "PtzHoldTime must be between 1 second and 10 minutes."
        : MaxExportDuration < TimeSpan.FromMinutes(1) || MaxExportDuration > TimeSpan.FromDays(1) ? "MaxExportDuration must be between 1 minute and 1 day."
        : MaxExportsPerUser is < 1 or > 100 ? "MaxExportsPerUser must be between 1 and 100."
        : ExportApprovalWindow < TimeSpan.FromMinutes(1) || ExportApprovalWindow > TimeSpan.FromHours(12) ? "ExportApprovalWindow must be between 1 minute and 12 hours."
        : WebRtcCandidates.FirstOrDefault(c => !IsAddress(c)) is { } bad ? $"WebRtcCandidates: '{bad}' is not host or host:port."
        : null;

    private static bool IsAddress(string text) =>
        Uri.TryCreate("tcp://" + text, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.PathAndQuery is "" or "/" && uri.UserInfo.Length == 0;
}
