using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Documents;
using Watchpoint.Model.Documents.Library;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Integrations.Internal.Packages;

/// <summary>
/// The same packages on every node of a site (spec IRT §4.6). The store holds the content and what was decided about a version; each node keeps a
/// file of it in its own folder and verifies that file as any other: nothing is loaded because the store says so.
/// </summary>
internal sealed partial class PackageCatalog
{
    /// <summary>How long the content of a removed version is kept.</summary>
    public static readonly TimeSpan RemovedRetention = TimeSpan.FromDays(30);

    private const string RemovedFolder = ".removed";
    private const string ReplacedFolder = ".replaced";

    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Id, string Version), SharedPackage> _shared = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _restored = new(StringComparer.Ordinal);
    /// <summary>The longest wait between two tries to fetch a version.</summary>
    private static readonly TimeSpan _longestWait = TimeSpan.FromMinutes(5);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Fingerprint Of, string Hash)> _hashes = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Id, string Version), (TimeSpan Wait, DateTimeOffset Next)> _failed = [];
    private bool _storeUnreadable;
    private long _revision;
    private long _listed = -1;
    private bool _fetched;

    /// <summary>The packages whose file was put back within the last day, for health.</summary>
    public IReadOnlyList<string> RecentlyRestored =>
        [.. _restored.Where(p => _time.GetUtcNow() - p.Value < TimeSpan.FromDays(1)).Select(p => p.Key).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Brings this node in line with the store: fetches what it lacks or lost, follows enabling, disabling and removal, and stores what was put into
    /// its folder. One run at a time, so a version is never fetched twice at once. When the store cannot be read, the node keeps what it has.
    /// </summary>
    public async Task SyncAsync(CancellationToken ct)
    {
        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IReadOnlyList<SharedPackage> rows;
            try
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await EnsureRowsAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }

                rows = await _store.ListSharedAsync(ct).ConfigureAwait(false);
                _storeUnreadable = false;
                Interlocked.Exchange(ref _listed, _time.GetTimestamp());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!_storeUnreadable)
                {
                    IntegrationLog.PackageSyncFailed(_logger, ex);
                }

                _storeUnreadable = true;
                return;
            }

            foreach (var row in rows)
            {
                _shared[(row.Id, row.Version)] = row;
            }

            foreach (var row in rows)
            {
                var key = (row.Id, row.Version);
                if (_failed.TryGetValue(key, out var failed) && _time.GetUtcNow() < failed.Next)
                {
                    continue;
                }

                try
                {
                    await ApplyAsync(row, ct).ConfigureAwait(false);
                    _failed.Remove(key);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One version that cannot be fetched holds up no other. Tried again later and later, logged once per outage.
                    var wait = TimeSpan.FromSeconds(2);
                    if (failed.Wait == default)
                    {
                        IntegrationLog.PackageFetchFailed(_logger, ex, row.Id, row.Version);
                    }
                    else
                    {
                        wait = failed.Wait * 2 < _longestWait ? failed.Wait * 2 : _longestWait;
                    }

                    _failed[key] = (wait, _time.GetUtcNow() + wait);
                }
            }

            // A package may have arrived before the one whose types it needs: look at the refused ones again.
            if (_fetched)
            {
                _fetched = false;
                await RetryInvalidAsync(ct).ConfigureAwait(false);
            }

            // What was put into the folder by hand, or could not be stored at once.
            foreach (var entry in Volatile.Read(ref _entries).Values.Where(e => IsUsable(e) && !e.FileMissing && !IsShared(e)).ToList())
            {
                await ShareAsync(entry, revive: false, ct).ConfigureAwait(false);
            }

            try
            {
                await PurgeAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                IntegrationLog.PackageSyncFailed(_logger, ex);
            }
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>Counts the changes of what is installed on this node.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>Gets whether the store could not be read for 60 s.</summary>
    public bool IsBehind => Interlocked.Read(ref _listed) is var at && at >= 0 && _time.GetElapsedTime(at) > TimeSpan.FromSeconds(60);

    /// <summary>
    /// Brings this node up to date, as a publish asks. The run goes on when the caller stops waiting: a large package is not fetched
    /// from the start again because a publish has a time limit.
    /// </summary>
    public async Task CatchUpAsync(CancellationToken ct)
    {
        await Task.Run(() => SyncAsync(CancellationToken.None), CancellationToken.None).WaitAsync(ct).ConfigureAwait(false);
        if (_storeUnreadable)
        {
            throw new IOException("The packages of the site cannot be read.");
        }
    }

    /// <inheritdoc/>
    public PackageAbsence? WhyNotActive(PackageId id, SemVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        var key = (id.Value, version.ToString());
        var entries = Volatile.Read(ref _entries);
        if (entries.TryGetValue(PackageKey(id, version), out var entry) && entry.Info.State is PackageState.Active or PackageState.Disabled)
        {
            return entry.Info.State == PackageState.Active ? null : new PackageAbsence(PackageAbsence.Disabled);
        }

        // A package that failed before its manifest was read is known by the name of the fetched file.
        var file = $"{id.Value}-{version}{PackageExtension}";
        var refused = entries.Values.FirstOrDefault(e => e.Info.State == PackageState.Invalid
            && ((e.Info.Id == id && e.Info.Version == version) || Path.GetFileName(e.SourcePath) == file));
        if (refused?.Info.Problems.FirstOrDefault(p => p.Severity == ProblemSeverity.Error) is { } problem)
        {
            return problem.Code.Value == IntegrationErrors.PackagePlatformUnsupported
                ? new PackageAbsence(PackageAbsence.Platform)
                : new PackageAbsence(PackageAbsence.Refused, problem.Code.Value);
        }

        return _shared.TryGetValue(key, out var row) && row is { RemovedAt: null, ContentSha256: not null }
            ? new PackageAbsence(PackageAbsence.Fetching)
            : new PackageAbsence(PackageAbsence.Missing);
    }

    /// <summary>Removes a version from the whole site (spec IRT §4.6). Deleting a file never does.</summary>
    public async Task<Result> RemoveAsync(PackageId id, SemVersion version, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = (id.Value, version.ToString());
            var entries = _entries.Values.Where(e => e.Info.Id == id && e.Info.Version == version).ToList();
            var known = _shared.TryGetValue(key, out var row) && row is { RemovedAt: null, ContentSha256: not null };
            if (entries.Count == 0 && !known)
            {
                return IntegrationErrors.NotFound(id, version.ToString());
            }

            if (entries.Any(e => e.Info.Source == PackageInfo.BuiltinSource))
            {
                return IntegrationErrors.Builtin(id, version);
            }

            var users = await _connections.ListUsersAsync(id, version, ct).ConfigureAwait(false);
            if (users.Count > 0)
            {
                return IntegrationErrors.InUse(id, version, users.Count);
            }

            try
            {
                // Only a row that exists can say "removed" to the other nodes.
                if (!_shared.ContainsKey(key))
                {
                    await _store.SetEnabledAsync(key.Item1, key.Item2, true, ct).ConfigureAwait(false);
                }

                await _store.RemoveAsync(key.Item1, key.Item2, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                IntegrationLog.PackageStoreFailed(_logger, ex, id, version);
                return IntegrationErrors.NotStored(id, version);
            }

            // A connection may have been made meanwhile, here or on another node: then the removal is taken back.
            var late = await _connections.ListUsersAsync(id, version, ct).ConfigureAwait(false);
            if (late.Count > 0)
            {
                await _store.RestoreAsync(key.Item1, key.Item2, ct).ConfigureAwait(false);
                return IntegrationErrors.InUse(id, version, late.Count);
            }

            _shared[key] = new SharedPackage(key.Item1, key.Item2, row?.ManifestSha256, row?.ContentSha256, row?.Enabled ?? true, _time.GetUtcNow());
            IntegrationLog.PackageRemovedByUser(_logger, id, version, actor);
            await UnloadAsync(entries, ct).ConfigureAwait(false);
            return Result.Success();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsUsable(Entry entry) => entry.Info.State is PackageState.Active or PackageState.Disabled;

    private bool IsShared(Entry entry) =>
        entry.Info.Source == PackageInfo.BuiltinSource
        || (_shared.TryGetValue((entry.Info.Id.Value, entry.Info.Version.ToString()), out var row) && row is { RemovedAt: null, ContentSha256: not null });

    private async Task ApplyAsync(SharedPackage row, CancellationToken ct)
    {
        var entry = Volatile.Read(ref _entries).Values.FirstOrDefault(e => IsUsable(e) && e.Info.Id.Value == row.Id && e.Info.Version.ToString() == row.Version);
        // Connections are refused a removal, so one that uses a removed version was made before its node learned of it: the version stays.
        if (row is { RemovedAt: not null, ContentSha256: not null }
            && (await _connections.ListUsersAsync(PackageId.FromTrusted(row.Id), SemVersion.Parse(row.Version).Value, ct).ConfigureAwait(false)).Count > 0)
        {
            await _store.RestoreAsync(row.Id, row.Version, ct).ConfigureAwait(false);
            row = row with { RemovedAt = null };
            _shared[(row.Id, row.Version)] = row;
        }

        if (row.RemovedAt is not null)
        {
            var loaded = Volatile.Read(ref _entries).Values
                .Where(e => e.Info.Source == PackageInfo.UserSource && e.Info.Id.Value == row.Id && e.Info.Version.ToString() == row.Version).ToList();

            if (loaded.Count > 0)
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await UnloadAsync(loaded, ct).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }
            }

            return;
        }

        if (row.ContentSha256 is not null && (entry is null || entry.FileMissing))
        {
            await FetchAsync(row, ct).ConfigureAwait(false);
        }
        else if (entry is not null && (entry.Info.State == PackageState.Active) != row.Enabled)
        {
            await FollowEnabledAsync(entry.Info.Id, entry.Info.Version, row.Enabled, ct).ConfigureAwait(false);
        }
    }

    private async Task FollowEnabledAsync(PackageId id, SemVersion version, bool enabled, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_entries.TryGetValue(PackageKey(id, version), out var entry) || !IsUsable(entry) || (entry.Info.State == PackageState.Active) == enabled)
            {
                return;
            }

            if (!enabled)
            {
                await _connections.StopForPackageAsync(id, version, "packageDisabled", ct).ConfigureAwait(false);
            }

            var state = enabled ? PackageState.Active : PackageState.Disabled;
            await PublishAsync(entry with { Info = entry.Info with { State = state } }, entry.Info.State, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Writes the stored content into the user folder and verifies it like any file found there.</summary>
    private async Task FetchAsync(SharedPackage row, CancellationToken ct)
    {
        Directory.CreateDirectory(_options.PackagesPath);
        var target = Path.Combine(_options.PackagesPath, $"{row.Id}-{row.Version}{PackageExtension}");

        // There already, and what the scan made of it stands: this node refuses it for a reason of its own.
        if (await HasContentAsync(target, row.ContentSha256!, ct).ConfigureAwait(false))
        {
            return;
        }

        var temp = Path.Combine(_options.PackagesPath, $".{row.Id}-{row.Version}.{Guid.NewGuid():N}.tmp");
        try
        {
            // Outside the catalogue's lock: a large package holds up neither an upload nor a scan.
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await _store.CopyContentAsync(row.Id, row.Version, output, ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (File.Exists(target))
                {
                    if (await HasContentAsync(target, row.ContentSha256!, ct).ConfigureAwait(false))
                    {
                        return;
                    }

                    SetAside(target, ReplacedFolder);
                }

                var lost = _entries.Values.Any(e => e.FileMissing && e.Info.Id.Value == row.Id && e.Info.Version.ToString() == row.Version);
                if (!FinalName.TryGiveName(temp, target))
                {
                    throw new IOException($"{target} was put there meanwhile."); // the next try looks at it
                }

                FinalName.FlushFolder(_options.PackagesPath);
                _fetched = true;
                IntegrationLog.PackageFetched(_logger, row.Id, row.Version);
                if (lost)
                {
                    _restored[$"{row.Id} {row.Version}"] = _time.GetUtcNow();
                    IntegrationLog.PackageRestored(_logger, row.Id, row.Version, target);
                }
                await ProcessAsync(new PackageSource(target, PackageInfo.UserSource, IsFolder: false, Fingerprint.Of(target, isFolder: false)), ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private async Task RetryInvalidAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var entry in _entries.Values.Where(e => e.Info.State == PackageState.Invalid && e.Info.Source == PackageInfo.UserSource
                && File.Exists(e.SourcePath)).ToList())
            {
                await ProcessAsync(new PackageSource(entry.SourcePath, PackageInfo.UserSource, IsFolder: false, entry.Fingerprint), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stores the content of a verified user package, if nothing is stored yet.</summary>
    /// <returns>The row in force; <see langword="null"/> when the store could not be written, which the next sync tries again.</returns>
    private async Task<SharedPackage?> ShareAsync(Entry entry, bool revive, CancellationToken ct)
    {
        var (id, version) = (entry.Info.Id, entry.Info.Version);
        var temp = Path.Combine(_options.CachePath, StagingFolder, $"{Guid.NewGuid():N}{PackageExtension}");
        try
        {
            var file = entry.SourcePath;
            if (Directory.Exists(file))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
                System.IO.Compression.ZipFile.CreateFromDirectory(file, temp);
                file = temp;
            }

            var content = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            await using (content.ConfigureAwait(false))
            {
                var row = await _store.ShareAsync(id.Value, version.ToString(), entry.ManifestSha256!, content, entry.Info.State != PackageState.Disabled, revive, ct)
                    .ConfigureAwait(false);
                _shared[(row.Id, row.Version)] = row;
                if (row.StoredNow && !revive)
                {
                    // One node stores it, whichever finds it first: one entry for the site.
                    _audit?.Found(id, row.Version);
                }

                return row;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            IntegrationLog.PackageStoreFailed(_logger, ex, id, version);
            return null;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Takes a removed version out of this node: its entry, its cache and its file. The caller holds the gate.</summary>
    private async Task UnloadAsync(IReadOnlyList<Entry> entries, CancellationToken ct)
    {
        foreach (var entry in entries)
        {
            Volatile.Write(ref _entries, _entries.Remove(entry.Key));
            if (entry.CacheDir is not null)
            {
                DeleteCache(entry.CacheDir);
            }

            if (!entry.FileMissing)
            {
                SetAside(entry.SourcePath, RemovedFolder);
            }

            var removed = entry.Info with { State = PackageState.Removed };
            if (IsUsable(entry))
            {
                IntegrationLog.PackageRemoved(_logger, removed.Id, removed.Version);
                await SaveAsync(removed, true, ct).ConfigureAwait(false);
            }

            Raise(removed, entry.Info.State);
        }
    }

    /// <summary>Moves a file or folder under a name the scan ignores: nothing of a user is destroyed.</summary>
    private void SetAside(string path, string folder)
    {
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(_options.PackagesPath, folder)).FullName;
            var target = Path.Combine(directory, $"{Guid.NewGuid():N}-{Path.GetFileName(path)}");
            if (Directory.Exists(path))
            {
                Directory.Move(path, target);
            }
            else if (File.Exists(path))
            {
                File.Move(path, target);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            IntegrationLog.ScanFailed(_logger, ex);
        }
    }

    /// <summary>Whether the file has the content; its hash is computed again only when the file changed.</summary>
    private async Task<bool> HasContentAsync(string file, string sha256, CancellationToken ct)
    {
        if (!File.Exists(file))
        {
            return false;
        }

        var fingerprint = Fingerprint.Of(file, isFolder: false);
        if (!_hashes.TryGetValue(file, out var known) || known.Of != fingerprint)
        {
            // Shared with the step that gives a file its name, but not with a writer: a person may still be copying this one.
            var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            await using (stream.ConfigureAwait(false))
            {
                known = (fingerprint, Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)));
            }

            _hashes[file] = known;
        }

        return known.Hash == sha256;
    }

    private async Task PurgeAsync(CancellationToken ct)
    {
        var limit = _time.GetUtcNow() - RemovedRetention;
        foreach (var row in _shared.Values.Where(r => r.ContentSha256 is not null && r.RemovedAt < limit).ToList())
        {
            var users = await _connections.ListUsersAsync(PackageId.FromTrusted(row.Id), SemVersion.Parse(row.Version).Value, ct).ConfigureAwait(false);
            if (users.Count == 0)
            {
                await _store.PurgeAsync(row.Id, row.Version, limit, ct).ConfigureAwait(false);
            }
        }
    }
}
