using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Documents;

namespace Watchpoint.Integrations.Internal.Packages;

/// <summary>What the package catalogue needs from the connections (implemented by the connection manager, T1.16).</summary>
internal interface IPackageConnections
{
    /// <summary>Gets whether a connection is configured on the package version.</summary>
    bool IsInUse(PackageId id, SemVersion version);

    /// <summary>Stops the connections of the package version (state <c>Disabled</c> by package).</summary>
    Task StopForPackageAsync(PackageId id, SemVersion version, string reason, CancellationToken ct);

    /// <summary>Gets whether a running upgrade may go back to the package version.</summary>
    bool IsRollbackTarget(PackageId id, SemVersion version) => false;

    /// <summary>
    /// The connections that keep the version from being removed, read from the store so that those of other nodes count: configured on it, or an
    /// upgrade from or to it is under way.
    /// </summary>
    Task<IReadOnlyList<PackageUser>> ListUsersAsync(PackageId id, SemVersion version, CancellationToken ct) => Task.FromResult<IReadOnlyList<PackageUser>>([]);
}

/// <summary>A connection that uses a package version.</summary>
internal sealed record PackageUser(Guid ConnectionId, string Name);

/// <summary>No connections exist until the connection manager is registered (T1.16).</summary>
internal sealed class NoPackageConnections : IPackageConnections
{
    public bool IsInUse(PackageId id, SemVersion version) => false;

    public Task StopForPackageAsync(PackageId id, SemVersion version, string reason, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>A row of <c>wp_integrations.packages</c> (spec IRT §6).</summary>
internal sealed record PackageRow(string Id, string Version, string State, string Source, string? FilePath, string Problems,
    bool SignedByDev, bool Enabled, DateTimeOffset DiscoveredAt);

/// <summary>
/// What all nodes of a site agree on about a package version (<c>wp_integrations.package_contents</c>, spec IRT §4.6). The manifest and content
/// hashes are null for a builtin version, of which only <paramref name="Enabled"/> counts. A removed version keeps its row.
/// </summary>
internal sealed record SharedPackage(string Id, string Version, string? ManifestSha256, string? ContentSha256, bool Enabled, DateTimeOffset? RemovedAt)
{
    /// <summary>Gets a value indicating whether the call that gave this row stored the content: of all nodes one.</summary>
    public bool StoredNow { get; init; }
}

/// <summary>Persistence of the package states and, shared between nodes, of their content.</summary>
internal interface IPackageStore
{
    Task<IReadOnlyList<PackageRow>> ListAsync(CancellationToken ct);

    Task SaveAsync(PackageRow row, CancellationToken ct);

    Task<IReadOnlyList<SharedPackage>> ListSharedAsync(CancellationToken ct);

    /// <summary>
    /// Stores the content of a version unless one is stored already: the first one wins. A removed version is brought back only with
    /// <paramref name="revive"/>.
    /// </summary>
    /// <returns>The row in force afterwards.</returns>
    Task<SharedPackage> ShareAsync(string id, string version, string manifestSha256, Stream content, bool enabled, bool revive, CancellationToken ct);

    /// <summary>Writes the stored content; fails when it is gone or does not match its hash.</summary>
    Task CopyContentAsync(string id, string version, Stream destination, CancellationToken ct);

    Task SetEnabledAsync(string id, string version, bool enabled, CancellationToken ct);

    Task RemoveAsync(string id, string version, CancellationToken ct);

    /// <summary>Takes the removal of a version back.</summary>
    Task RestoreAsync(string id, string version, CancellationToken ct);

    /// <summary>Deletes the content of a version removed before <paramref name="removedBefore"/>; does nothing otherwise.</summary>
    Task PurgeAsync(string id, string version, DateTimeOffset removedBefore, CancellationToken ct);
}

/// <summary>Store used when the node has no database (tests, tools).</summary>
internal sealed class InMemoryPackageStore(TimeProvider? time = null) : IPackageStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<(string, string), (SharedPackage Row, byte[]? Content)> _shared = [];
    private readonly Lock _lock = new();
    private readonly Dictionary<(string, string), PackageRow> _rows = [];

    public Task<IReadOnlyList<PackageRow>> ListAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<PackageRow>>([.. _rows.Values]);
        }
    }

    public Task SaveAsync(PackageRow row, CancellationToken ct)
    {
        lock (_lock)
        {
            _rows[(row.Id, row.Version)] = row;
        }

        return Task.CompletedTask;
    }

    /// <summary>Makes the store unreachable, for tests.</summary>
    public bool Unreachable { get; set; }

    public Task<IReadOnlyList<SharedPackage>> ListSharedAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            ThrowIfUnreachable();
            return Task.FromResult<IReadOnlyList<SharedPackage>>([.. _shared.Values.Select(v => v.Row)]);
        }
    }

    public async Task<SharedPackage> ShareAsync(string id, string version, string manifestSha256, Stream content, bool enabled, bool revive,
        CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct).ConfigureAwait(false);
        var bytes = buffer.ToArray();
        lock (_lock)
        {
            ThrowIfUnreachable();
            var known = _shared.TryGetValue((id, version), out var current);
            if (known && (current.Row.RemovedAt is null ? current.Row.ManifestSha256 is not null : !revive))
            {
                return current.Row;
            }

            var row = new SharedPackage(id, version, manifestSha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
                known && current.Row.RemovedAt is null ? current.Row.Enabled : enabled, null);
            _shared[(id, version)] = (row, bytes);
            return row with { StoredNow = true };
        }
    }

    /// <summary>Makes reading content fail, for tests.</summary>
    public bool FailCopies { get; set; }

    /// <summary>How often content was asked for, for tests.</summary>
    public int Copies { get; private set; }

    public async Task CopyContentAsync(string id, string version, Stream destination, CancellationToken ct)
    {
        Copies++;
        if (FailCopies)
        {
            throw new IOException("The content cannot be read.");
        }

        byte[]? content;
        lock (_lock)
        {
            ThrowIfUnreachable();
            content = _shared.GetValueOrDefault((id, version)).Content;
        }

        await destination.WriteAsync(content ?? throw new InvalidDataException($"No content of {id} {version}."), ct).ConfigureAwait(false);
    }

    public Task SetEnabledAsync(string id, string version, bool enabled, CancellationToken ct)
    {
        lock (_lock)
        {
            ThrowIfUnreachable();
            _shared[(id, version)] = _shared.TryGetValue((id, version), out var current)
                ? (current.Row with { Enabled = enabled }, current.Content)
                : (new SharedPackage(id, version, null, null, enabled, null), null);
        }

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string id, string version, CancellationToken ct)
    {
        lock (_lock)
        {
            ThrowIfUnreachable();
            if (_shared.TryGetValue((id, version), out var current))
            {
                _shared[(id, version)] = (current.Row with { RemovedAt = _time.GetUtcNow() }, current.Content);
            }
        }

        return Task.CompletedTask;
    }

    public Task RestoreAsync(string id, string version, CancellationToken ct)
    {
        lock (_lock)
        {
            ThrowIfUnreachable();
            if (_shared.TryGetValue((id, version), out var current))
            {
                _shared[(id, version)] = (current.Row with { RemovedAt = null }, current.Content);
            }
        }

        return Task.CompletedTask;
    }

    public Task PurgeAsync(string id, string version, DateTimeOffset removedBefore, CancellationToken ct)
    {
        lock (_lock)
        {
            ThrowIfUnreachable();
            if (_shared.TryGetValue((id, version), out var current) && current.Row.RemovedAt < removedBefore)
            {
                _shared[(id, version)] = (current.Row with { ManifestSha256 = null, ContentSha256 = null }, null);
            }
        }

        return Task.CompletedTask;
    }

    private void ThrowIfUnreachable()
    {
        if (Unreachable)
        {
            throw new IOException("The store is unreachable.");
        }
    }
}
