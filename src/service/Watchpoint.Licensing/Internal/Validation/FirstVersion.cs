using Watchpoint.Configuration.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>When the configuration of this site was first published: a trial does not begin later (spec LIC §9).</summary>
/// <param name="versions">The versions of the configuration; none in a program without them.</param>
internal sealed class FirstVersion(Func<IVersionService?> versions)
{
    /// <summary>Reads it.</summary>
    /// <returns>The time, or <see langword="null"/> when nothing was published yet.</returns>
    public async Task<DateTimeOffset?> PublishedAtAsync(CancellationToken ct) =>
        versions() is { } service && (await service.GetAsync(1, ct).ConfigureAwait(false)).TryGetValue(out var first, out _) ? first.Version.PublishedAt : null;
}
