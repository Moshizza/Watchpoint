using MessagePack;

namespace Watchpoint.Api.Contracts.Live;

/// <summary>Item of the <c>system</c> topic (spec API §8.5): node info, maintenance status, licence banner state, and what is wrong with the place of this node in its cluster.</summary>
[MessagePackObject]
public sealed record SystemStateDto(
    [property: Key(0)] Guid NodeId,
    [property: Key(1)] string NodeName,
    [property: Key(2)] string Version,
    [property: Key(3)] bool Maintenance,
    [property: Key(4)] string? LicenceBanner,
    [property: Key(5)] string? ClusterAlert = null,
    [property: Key(6)] DateTimeOffset? LicenceUntil = null);

/// <summary>Item of the <c>jobs</c> topic (spec API §8.5): the status of one job.</summary>
/// <param name="Id">The job id.</param>
/// <param name="Kind">What the job does.</param>
/// <param name="Status"><c>running</c>, <c>succeeded</c>, <c>failed</c> or <c>cancelled</c>.</param>
/// <param name="Progress">Progress 0–100.</param>
/// <param name="ProgressMessageKey">The progress message key, if any.</param>
/// <param name="ErrorCode">The error code when failed.</param>
/// <param name="FinishedAt">When the job ended, if it did.</param>
[MessagePackObject]
public sealed record JobStatusDto(
    [property: Key(0)] Guid Id,
    [property: Key(1)] string Kind,
    [property: Key(2)] string Status,
    [property: Key(3)] int Progress,
    [property: Key(4)] string? ProgressMessageKey,
    [property: Key(5)] string? ErrorCode,
    [property: Key(6)] DateTimeOffset? FinishedAt);
