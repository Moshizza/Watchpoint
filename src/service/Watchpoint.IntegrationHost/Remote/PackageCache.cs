using System.IO.Compression;
using System.Security.Cryptography;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading.Packages;

namespace Watchpoint.IntegrationHost.Remote;

/// <summary>
/// The keys a remote host trusts for packages (IHO §9): the release keys embedded in its build, plus the site keys the node sends
/// in <c>Welcome</c>. Site keys only add: an embedded key id is never replaced. Development keys are trusted only when the site
/// allows development packages.
/// </summary>
internal sealed class HostPackageKeys(TimeProvider time, IReadOnlyList<PackageKey>? releaseKeys = null)
{
    private readonly IReadOnlyList<PackageKey> _release = releaseKeys ?? EmbeddedPackageKeys.Release;
    private volatile IReadOnlyList<PackageKey> _site = [];
    private volatile bool _allowDevelopment;

    /// <summary>Sets the site's keys and whether development-signed packages are allowed (from <c>Welcome</c>).</summary>
    public void SetSite(IReadOnlyList<PackageKey> keys, bool allowDevelopment)
    {
        _site = keys;
        _allowDevelopment = allowDevelopment;
    }

    /// <summary>A trusted key by id, or <see langword="null"/>.</summary>
    public PackageKey? Find(string keyId)
    {
        var now = time.GetUtcNow();
        if (_release.FirstOrDefault(k => string.Equals(k.KeyId, keyId, StringComparison.Ordinal)) is { } release)
        {
            return release.IsValidAt(now) ? release : null;
        }

        var site = _site.FirstOrDefault(k => string.Equals(k.KeyId, keyId, StringComparison.Ordinal));
        return site is not null && site.IsValidAt(now) && (!site.Development || _allowDevelopment) ? site : null;
    }
}

/// <summary>
/// Packages on a remote host (IHO §9): fetched from the node by hash, verified again here (manifest hash, signature by a key this
/// host trusts, every file hash, safe archive), kept under <c>&lt;data&gt;/packages/&lt;id&gt;/&lt;version&gt;-&lt;sha&gt;</c>. The last 3
/// versions of each package are kept (one in use is never removed).
/// </summary>
internal sealed class PackageCache(string root, HostPackageKeys keys, TimeProvider time, int keepVersions = 3)
{
    /// <summary>Largest package accepted (unpacked).</summary>
    public const long MaxPackageBytes = 512L * 1024 * 1024;

    private const int MaxEntries = 20_000;
    private readonly Lock _lock = new();

    /// <summary>Gets the cache folder.</summary>
    public string Root { get; } = root;

    /// <summary>The verified folder of a package version, when it is cached.</summary>
    public string? Find(string id, string version, string sha256)
    {
        var folder = Folder(id, version, sha256);
        return folder is not null && File.Exists(Path.Join(folder, PackageTrust.ManifestFile)) ? folder : null;
    }

    /// <summary>
    /// Unpacks and verifies a fetched package archive, then caches it; older versions beyond the last <c>keepVersions</c> are removed.
    /// </summary>
    /// <param name="id">The package id asked for.</param>
    /// <param name="version">The version asked for.</param>
    /// <param name="sha256">The SHA-256 of its manifest asked for.</param>
    /// <param name="archive">The archive received.</param>
    /// <param name="inUse">Package folders in use (never removed).</param>
    /// <returns>The folder, or an error code (<c>iho.package.transfer_failed</c>, <c>iho.package.signature_invalid</c>) and why.</returns>
    public (string? Folder, string? Error, string? Reason) Install(string id, string version, string sha256, string archive, IReadOnlySet<string> inUse)
    {
        ArgumentNullException.ThrowIfNull(inUse);
        var target = Folder(id, version, sha256);
        if (target is null)
        {
            return (null, TransferFailed, "invalid package id, version or hash");
        }

        Directory.CreateDirectory(Root);
        var staging = Path.Join(Root, ".staging-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
        try
        {
            if (Unpack(archive, staging) is { } unsafeReason)
            {
                return (null, TransferFailed, unsafeReason);
            }

            if (Verify(staging, id, version, sha256) is { } invalid)
            {
                return (null, SignatureInvalid, invalid);
            }

            lock (_lock)
            {
                if (!Directory.Exists(target))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    Directory.Move(staging, target);
                }

                // When it was cached (beside the folder: the package folder holds only the package's files).
                File.WriteAllText(target + InstalledSuffix, time.GetUtcNow().UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture));

                Evict(id, inUse.Append(target).ToHashSet(StringComparer.Ordinal));
            }

            return (target, null, null);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    /// <summary>The cached versions of a package, newest first (by when they were cached).</summary>
    public IReadOnlyList<string> Versions(string id)
    {
        var folder = Path.Join(Root, id);
        return Directory.Exists(folder)
            ? [.. new DirectoryInfo(folder).EnumerateDirectories().Select(d => (d.FullName, At: InstalledAt(d.FullName)))
                .OrderByDescending(d => d.At).ThenByDescending(d => d.FullName, StringComparer.Ordinal).Select(d => d.FullName)]
            : [];
    }

    private const string InstalledSuffix = ".installed";

    private static long InstalledAt(string folder) =>
        File.Exists(folder + InstalledSuffix) && long.TryParse(File.ReadAllText(folder + InstalledSuffix), System.Globalization.CultureInfo.InvariantCulture, out var ticks) ? ticks : 0;

    private const string TransferFailed = "iho.package.transfer_failed";
    private const string SignatureInvalid = "iho.package.signature_invalid";

    private string? Folder(string id, string version, string sha256)
    {
        // The names become folder names: only plain ones.
        if (!IsPlain(id) || !IsPlain(version) || sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
        {
            return null;
        }

        return Path.Join(Root, id, $"{version}-{sha256[..12].ToLowerInvariant()}");
    }

    private static bool IsPlain(string text) =>
        text.Length is > 0 and <= 100 && text[0] != '.' && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

    private static string? Unpack(string archive, string staging)
    {
        Directory.CreateDirectory(staging);
        var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            if (zip.Entries.Count > MaxEntries)
            {
                return "too many entries";
            }

            long total = 0;
            foreach (var entry in zip.Entries)
            {
                var path = Path.GetFullPath(Path.Join(staging, entry.FullName));
                if (!path.StartsWith(root, StringComparison.Ordinal) || Path.IsPathRooted(entry.FullName) || entry.FullName.Contains("..", StringComparison.Ordinal))
                {
                    return "unsafe path " + entry.FullName;
                }

                if (entry.FullName.EndsWith('/'))
                {
                    Directory.CreateDirectory(path);
                    continue;
                }

                total += entry.Length;
                if (total > MaxPackageBytes)
                {
                    return "too large";
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var source = entry.Open();
                using var destination = File.Create(path);
                CopyAtMost(source, destination, entry.Length);
            }

            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return "unreadable archive: " + ex.Message;
        }
    }

    private static void CopyAtMost(Stream source, Stream destination, long declared)
    {
        // The declared length bounds what is written, whatever the compressed stream holds.
        var buffer = new byte[81920];
        long written = 0;
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            written += read;
            if (written > declared)
            {
                throw new InvalidDataException("entry longer than declared");
            }

            destination.Write(buffer, 0, read);
        }
    }

    private string? Verify(string folder, string id, string version, string sha256)
    {
        var manifestPath = Path.Join(folder, PackageTrust.ManifestFile);
        if (!File.Exists(manifestPath))
        {
            return "no manifest";
        }

        var manifest = File.ReadAllBytes(manifestPath);
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(manifest)), sha256, StringComparison.OrdinalIgnoreCase))
        {
            return "manifest hash is not the one asked for";
        }

        if (!PackageTrust.TryReadManifest(manifest, out var manifestId, out var manifestVersion, out var files))
        {
            return "unreadable manifest";
        }

        if (!string.Equals(manifestId, id, StringComparison.Ordinal) || !string.Equals(manifestVersion, version, StringComparison.Ordinal))
        {
            return "manifest is another package";
        }

        var failure = PackageTrust.VerifySignature(folder, manifest, keys.Find, out _, out var keyId);
        if (failure != SignatureFailure.None)
        {
            return $"signature: {failure} (key {keyId ?? "-"})";
        }

        var problems = PackageTrust.CheckFiles(folder, files);
        return problems.Count == 0 ? null : string.Join(", ", problems.Take(5).Select(p => $"{p.File}: {p.Problem}"));
    }

    private void Evict(string id, HashSet<string> inUse)
    {
        foreach (var old in Versions(id).Skip(keepVersions))
        {
            if (!inUse.Contains(old))
            {
                Directory.Delete(old, recursive: true);
                File.Delete(old + InstalledSuffix);
            }
        }
    }
}

/// <summary>
/// Receives a package from <c>FetchPackage</c> (IHO §5.1): chunks of at most 1 MiB, in order and contiguous, the last one giving the
/// total size; anything else fails the transfer.
/// </summary>
internal static class PackageReceiver
{
    /// <summary>The largest chunk accepted.</summary>
    public const int MaxChunkBytes = 1024 * 1024;

    /// <summary>Writes the chunks to <paramref name="file"/>; returns <see langword="null"/> or why the transfer failed.</summary>
    public static async Task<string?> ReceiveAsync(IAsyncEnumerable<PackageChunk> chunks, string file, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ulong offset = 0;
        ulong? total = null;
        await using var output = File.Create(file);
        await foreach (var chunk in chunks.WithCancellation(ct).ConfigureAwait(false))
        {
            if (total is not null)
            {
                return "chunk after the last one";
            }

            if (chunk.Offset != offset || chunk.Data.Length > MaxChunkBytes || offset + (ulong)chunk.Data.Length > PackageCache.MaxPackageBytes)
            {
                return $"chunk at {chunk.Offset} is not the expected one at {offset}";
            }

            await output.WriteAsync(chunk.Data.Memory, ct).ConfigureAwait(false);
            offset += (ulong)chunk.Data.Length;
            if (chunk.TotalSize > 0)
            {
                total = chunk.TotalSize;
            }
        }

        return total is null ? "no last chunk" : total != offset ? $"received {offset} bytes, {total} announced" : null;
    }
}
