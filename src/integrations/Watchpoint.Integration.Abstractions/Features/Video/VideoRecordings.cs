using Watchpoint.Integration.Abstractions.Model;

namespace Watchpoint.Integration.Abstractions.Features.Video;

/// <summary>A part of a recording.</summary>
/// <param name="From">The start.</param>
/// <param name="To">The end.</param>
public sealed record VideoRange(DateTimeOffset From, DateTimeOffset To);

/// <summary>A mark in a recording.</summary>
/// <param name="At">The time.</param>
/// <param name="Duration">How long the marked part is, if it is more than a moment.</param>
/// <param name="Text">The text.</param>
public sealed record VideoBookmark(DateTimeOffset At, TimeSpan? Duration, string Text);

/// <summary>What is recorded in a range, each list by time.</summary>
/// <param name="Recordings">Where there is video.</param>
/// <param name="Motion">Where something moved.</param>
/// <param name="Bookmarks">The bookmarks.</param>
public sealed record RecordingTimeline(IReadOnlyList<VideoRange> Recordings, IReadOnlyList<VideoRange> Motion, IReadOnlyList<VideoBookmark> Bookmarks);

/// <summary>What to export.</summary>
/// <param name="Cameras">The cameras, all of one connection.</param>
/// <param name="From">The start.</param>
/// <param name="To">The end.</param>
/// <param name="Format">One of <see cref="VideoCapabilities.ExportFormats"/>.</param>
/// <param name="Password">The password of the file, if it gets one.</param>
public sealed record VideoExportRequest(IReadOnlyList<DeviceHandle> Cameras, DateTimeOffset From, DateTimeOffset To, string Format, string? Password)
{
    /// <summary>Returns a text without the password.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => $"{nameof(VideoExportRequest)} {{ {Cameras.Count}, {From:O}, {To:O}, {Format} }}";
}

/// <summary>An export in the system.</summary>
/// <param name="Id">The id the connector gave it; it stays valid when the connection starts again, if the system allows it.</param>
public sealed record VideoExportHandle(string Id);

/// <summary>How far an export is.</summary>
public enum VideoExportState
{
    /// <summary>The system works on it.</summary>
    Running,

    /// <summary>The file can be read.</summary>
    Ready,

    /// <summary>There will be no file.</summary>
    Failed,
}

/// <summary>The status of an export.</summary>
/// <param name="State">The state.</param>
/// <param name="Progress">How much is done, 0 to 1, if known.</param>
/// <param name="Bytes">The size of the finished file, if known.</param>
/// <param name="ContentType">The content type of the finished file.</param>
/// <param name="Message">Why it failed.</param>
public sealed record VideoExportStatus(VideoExportState State, double? Progress = null, long? Bytes = null, string? ContentType = null, ConnectorMessage? Message = null)
{
    /// <summary>The most bytes <see cref="IVideoProvider.ReadExportAsync"/> is asked for.</summary>
    public const int MaxChunk = 1024 * 1024;
}
