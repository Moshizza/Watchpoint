using System.Text.Json;
using Watchpoint.Health.Contracts;

namespace Watchpoint.Health.Internal.Bundle;

/// <summary>Keeps built bundles for <see cref="DiagnosticBundleBuilder.Retention"/> (spec HLT §8 step 4).</summary>
internal interface IDiagnosticBundleStore
{
    /// <summary>Opens a new bundle file for writing.</summary>
    /// <param name="id">The bundle id.</param>
    /// <returns>The stream to write the zip to.</returns>
    Stream Create(Guid id);

    /// <summary>Records a finished bundle; until then it is not listed.</summary>
    /// <param name="info">The bundle.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task CommitAsync(BundleInfo info, CancellationToken ct);

    /// <summary>Finds a finished bundle.</summary>
    /// <param name="id">The bundle id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The bundle, or null.</returns>
    Task<BundleInfo?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>Opens a finished bundle for download.</summary>
    /// <param name="id">The bundle id.</param>
    /// <returns>The zip stream, or null.</returns>
    Stream? Open(Guid id);

    /// <summary>Deletes the bundles expired at <paramref name="now"/>, and abandoned partial files.</summary>
    /// <param name="now">Now.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>How many bundles were deleted.</returns>
    Task<int> PurgeAsync(DateTimeOffset now, CancellationToken ct);
}

/// <summary>
/// Bundles in a directory of the node (<c>&lt;data&gt;/diagnostics</c>): <c>&lt;id&gt;.zip</c> and its <c>&lt;id&gt;.json</c>
/// description, until FIL's <c>diagnostics.bundle</c> category replaces it.
/// </summary>
internal sealed class DirectoryBundleStore(string directory) : IDiagnosticBundleStore
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    public Stream Create(Guid id)
    {
        Directory.CreateDirectory(directory);
        return new FileStream(Zip(id), FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
    }

    public async Task CommitAsync(BundleInfo info, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(info);
        var temp = Info(info.Id) + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(info, _json), ct).ConfigureAwait(false);
        File.Move(temp, Info(info.Id), overwrite: true);
    }

    public async Task<BundleInfo?> FindAsync(Guid id, CancellationToken ct) =>
        File.Exists(Info(id)) ? JsonSerializer.Deserialize<BundleInfo>(await File.ReadAllTextAsync(Info(id), ct).ConfigureAwait(false), _json) : null;

    public Stream? Open(Guid id) => File.Exists(Info(id)) && File.Exists(Zip(id))
        ? new FileStream(Zip(id), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true)
        : null;

    public async Task<int> PurgeAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        var deleted = 0;
        foreach (var zip in Directory.EnumerateFiles(directory, "*.zip"))
        {
            if (!Guid.TryParse(Path.GetFileNameWithoutExtension(zip), out var id))
            {
                continue;
            }

            var info = await FindAsync(id, ct).ConfigureAwait(false);

            // Expired, or never committed and older than a day (a build that crashed).
            if (info is { } i ? i.ExpiresAt <= now : File.GetLastWriteTimeUtc(zip) < now.UtcDateTime.AddDays(-1))
            {
                File.Delete(zip);
                File.Delete(Info(id));
                deleted++;
            }
        }

        return deleted;
    }

    private string Zip(Guid id) => Path.Combine(directory, $"{id:N}.zip");

    private string Info(Guid id) => Path.Combine(directory, $"{id:N}.json");
}
