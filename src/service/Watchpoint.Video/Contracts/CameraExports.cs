using MessagePack;

namespace Watchpoint.Video.Contracts;

/// <summary>Where an export is (spec VID §10).</summary>
public enum CameraExportState
{
    /// <summary>It waits: for the connection, for another export of it, or because the person has as many running as allowed.</summary>
    Waiting,

    /// <summary>The system is asked to begin. It is never asked twice.</summary>
    Starting,

    /// <summary>The system works on it, or its file is fetched.</summary>
    Running,

    /// <summary>The file is there.</summary>
    Ready,

    /// <summary>There will be no file.</summary>
    Failed,

    /// <summary>The person ended it.</summary>
    Cancelled,

    /// <summary>It waits for a second person, because the right of who asked wants one.</summary>
    AwaitingApproval,
}

/// <summary>What to export.</summary>
/// <param name="Cameras">1 to 16 cameras, all of one system.</param>
/// <param name="From">The start.</param>
/// <param name="To">The end.</param>
/// <param name="Format">One of the formats of the cameras.</param>
/// <param name="Password">The password of the file, when the system can set one.</param>
/// <param name="Reason">Why, when the right asks for it.</param>
/// <param name="StepUpToken">A fresh proof of who asks, when the right asks for it.</param>
public sealed record ExportRequest(IReadOnlyList<Guid> Cameras, DateTimeOffset From, DateTimeOffset To, string Format, string? Password = null, string? Reason = null, string? StepUpToken = null)
{
    /// <summary>Returns a text without the password and the proof.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => $"{nameof(ExportRequest)} {{ {Cameras?.Count}, {From:O}, {To:O}, {Format} }}";
}

/// <summary>An export; the content of its file is at <c>/api/v1/files/{fileId}</c>.</summary>
/// <param name="Id">The export.</param>
/// <param name="Cameras">The cameras.</param>
/// <param name="From">The start.</param>
/// <param name="To">The end.</param>
/// <param name="Format">The format.</param>
/// <param name="HasPassword">Whether the file has a password.</param>
/// <param name="Reason">Why.</param>
/// <param name="State">Where it is.</param>
/// <param name="Progress">How much is done, 0 to 100.</param>
/// <param name="RequestedAt">When it was asked for.</param>
/// <param name="FinishedAt">When it ended.</param>
/// <param name="FileId">The file, once it is ready.</param>
/// <param name="FileName">Its name.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Sha256">Its SHA-256: whoever has a copy can prove that it was not changed.</param>
/// <param name="Error">Why there is no file.</param>
/// <param name="RequestedBy">Who asked.</param>
/// <param name="DecidedBy">The second person, once they approved or refused it.</param>
/// <param name="DecisionReason">Why they refused it.</param>
/// <param name="ApprovalExpiresAt">Until when somebody can decide, while it waits for that.</param>
public sealed record ExportDto(Guid Id, IReadOnlyList<Guid> Cameras, DateTimeOffset From, DateTimeOffset To, string Format, bool HasPassword, string? Reason, CameraExportState State, int Progress,
    DateTimeOffset RequestedAt, DateTimeOffset? FinishedAt, Guid? FileId, string? FileName, long? Size, string? Sha256, string? Error,
    ExportPerson RequestedBy, ExportPerson? DecidedBy, string? DecisionReason, DateTimeOffset? ApprovalExpiresAt);

/// <summary>A person of an export.</summary>
/// <param name="Id">The user.</param>
/// <param name="Name">Their name, if they are still there.</param>
public sealed record ExportPerson(Guid Id, string? Name);

/// <summary>The refusal of an export.</summary>
/// <param name="Reason">Why, 1 to 500 characters.</param>
public sealed record ExportRejection(string Reason);

/// <summary>The exports that wait for the caller.</summary>
/// <param name="Items">The exports, the oldest first.</param>
public sealed record ExportApprovalListDto(IReadOnlyList<ExportDto> Items);

/// <summary>Item of the <c>videoExports</c> topic (spec VID §10): where an export of the subscriber is, or one that they may approve. The rest is at <c>GET /api/v1/video/exports/{id}</c>.</summary>
/// <param name="Id">The export.</param>
/// <param name="State"><c>waiting</c>, <c>starting</c>, <c>running</c>, <c>ready</c>, <c>failed</c>, <c>cancelled</c> or <c>awaitingApproval</c>.</param>
/// <param name="Progress">How much is done, 0 to 100.</param>
/// <param name="FileId">The file, once it is ready.</param>
/// <param name="Error">Why there is no file.</param>
[MessagePackObject]
public sealed record ExportLiveItem(
    [property: Key(0)] Guid Id,
    [property: Key(1)] string State,
    [property: Key(2)] int Progress,
    [property: Key(3)] Guid? FileId,
    [property: Key(4)] string? Error);
