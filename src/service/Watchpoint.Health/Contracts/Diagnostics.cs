namespace Watchpoint.Health.Contracts;

/// <summary>The parts a diagnostic bundle can include (spec HLT §8).</summary>
public static class BundleParts
{
    /// <summary>Logs of every node over the range.</summary>
    public const string Logs = "logs";

    /// <summary>The five-minute health history over the range.</summary>
    public const string Metrics = "metrics";

    /// <summary>The configuration export, without secrets.</summary>
    public const string Config = "config";

    /// <summary>The current health snapshot.</summary>
    public const string Health = "health";

    /// <summary>Product and component versions.</summary>
    public const string Versions = "versions";

    /// <summary>Connection diagnostics.</summary>
    public const string Connections = "connections";

    /// <summary>Cluster state.</summary>
    public const string Cluster = "cluster";

    /// <summary>Every part, in bundle order.</summary>
    public static IReadOnlyList<string> All { get; } = [Logs, Metrics, Config, Health, Versions, Connections, Cluster];
}

/// <summary>What to put in a bundle (<c>POST /api/v1/health/bundles</c>).</summary>
/// <param name="Include">The parts (see <see cref="BundleParts"/>).</param>
/// <param name="From">The start of the range (logs, metrics).</param>
/// <param name="To">The end of the range.</param>
/// <param name="RedactIps">Whether IP addresses are replaced by hashes too (kept by default: support needs them).</param>
public sealed record BundleRequest(IReadOnlyList<string> Include, DateTimeOffset From, DateTimeOffset To, bool RedactIps = false);

/// <summary>A file of the bundle.</summary>
/// <param name="Path">Its path in the zip, e.g. <c>logs/node-a.log</c>.</param>
/// <param name="Bytes">Its estimated size before compression.</param>
public sealed record BundleEntry(string Path, long Bytes);

/// <summary>The contents of a bundle, shown for confirmation before it is built (spec HLT §8 step 1).</summary>
/// <param name="Id">The bundle id, to confirm.</param>
/// <param name="Entries">The files.</param>
/// <param name="TotalBytes">Their total estimated size.</param>
/// <param name="ExpiresAt">When the preview lapses if not confirmed.</param>
public sealed record BundlePreview(Guid Id, IReadOnlyList<BundleEntry> Entries, long TotalBytes, DateTimeOffset ExpiresAt);

/// <summary>A built bundle.</summary>
/// <param name="Id">The bundle id.</param>
/// <param name="Bytes">The zip size.</param>
/// <param name="CreatedAt">When it was built.</param>
/// <param name="ExpiresAt">When it is deleted (7 days later).</param>
/// <param name="CreatedBy">Who built it.</param>
/// <param name="Entries">The files it holds, manifest excluded.</param>
public sealed record BundleInfo(Guid Id, long Bytes, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, Guid CreatedBy, IReadOnlyList<BundleEntry> Entries);

/// <summary>Produces the files of one bundle part.</summary>
public interface IDiagnosticPartSource
{
    /// <summary>Gets the part it produces (see <see cref="BundleParts"/>).</summary>
    string Part { get; }

    /// <summary>Lists the files it would write, with their estimated sizes.</summary>
    /// <param name="request">The request.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The files.</returns>
    Task<IReadOnlyList<BundleEntry>> ListAsync(BundleRequest request, CancellationToken ct);

    /// <summary>Writes one of the files it listed; the text goes through redaction on its way into the zip.</summary>
    /// <param name="request">The request.</param>
    /// <param name="path">The file path, as listed.</param>
    /// <param name="output">Where to write the text.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task WriteAsync(BundleRequest request, string path, TextWriter output, CancellationToken ct);
}

/// <summary>The site facts the bundle manifest carries.</summary>
/// <param name="SiteId">The site id (hashed in the manifest).</param>
/// <param name="Version">The product version.</param>
/// <param name="Nodes">The cluster nodes.</param>
public sealed record DiagnosticContext(Guid SiteId, string Version, IReadOnlyList<HealthNode> Nodes);
