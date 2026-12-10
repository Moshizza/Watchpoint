using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.IntegrationHost.Remote;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading.Packages;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Testing;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>Packages on a remote host (IHO §9): fetched by hash in chunks, verified again locally, cached.</summary>
[Trait("layer", "U")]
[Trait("spec", "IHO")]
public sealed class PackageCacheTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wp-pkgcache-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)));
    private readonly FakeTimeProvider _time = TestTime.CreateProvider();
    private readonly TestKey _release = new("release-1");
    private readonly TestKey _development = new("dev-1");

    public PackageCacheTests() => Directory.CreateDirectory(_folder);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _release.Dispose();
        _development.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task IHO_U_037_Package_fetched_by_hash_in_contiguous_chunks_and_verified_locally()
    {
        var keys = Keys();
        var cache = new PackageCache(Path.Combine(_folder, "packages"), keys, _time);
        var package = new TestPackage("vendor.acme", "1.0.0").WithFile("lib/data.bin", RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 17));
        var archive = package.ToWpkg(_release);
        var sha = ManifestSha(package, _release);
        cache.Find("vendor.acme", "1.0.0", sha).ShouldBeNull();

        // Received in 1 MiB chunks, in order, the last one giving the total size.
        var file = Path.Combine(_folder, "received.zip");
        (await PackageReceiver.ReceiveAsync(Chunks(archive), file, Ct)).ShouldBeNull();
        File.ReadAllBytes(file).ShouldBe(archive);
        var (folder, error, reason) = cache.Install("vendor.acme", "1.0.0", sha, file, new HashSet<string>());
        (error, reason).ShouldBe((null, null));
        cache.Find("vendor.acme", "1.0.0", sha).ShouldBe(folder);
        File.ReadAllBytes(Path.Combine(folder!, "lib", "data.bin")).Length.ShouldBe(3 * 1024 * 1024 + 17);

        // Chunk integrity: a gap, a reordering, a missing end, an oversized chunk fail the transfer.
        (await PackageReceiver.ReceiveAsync(Chunks(archive).Where((_, i) => i != 1), file, Ct)).ShouldNotBeNull();
        (await PackageReceiver.ReceiveAsync(Chunks(archive).Reverse(), file, Ct)).ShouldNotBeNull();
        (await PackageReceiver.ReceiveAsync(Chunks(archive).Select(c => new PackageChunk { Offset = c.Offset, Data = c.Data }), file, Ct)).ShouldBe("no last chunk");
        (await PackageReceiver.ReceiveAsync(Chunks(archive, 2 * 1024 * 1024), file, Ct)).ShouldNotBeNull();

        // Verified locally: the hash asked for, the signature, every file.
        Install(cache, package.ToWpkg(_release), "vendor.acme", "1.0.0", new string('0', 64)).Error.ShouldBe("iho.package.signature_invalid");
        Install(cache, new TestPackage("vendor.other", "1.0.0").ToWpkg(_release), "vendor.acme", "1.0.0", ManifestSha(new TestPackage("vendor.other", "1.0.0"), _release))
            .Error.ShouldBe("iho.package.signature_invalid");
        var tampered = new TestPackage("vendor.acme", "1.0.1").WithFile("lib/a.txt", "original")
            .AfterSigning(files => files["lib/a.txt"] = Encoding.UTF8.GetBytes("tampered"));
        Install(cache, tampered.ToWpkg(_release), "vendor.acme", "1.0.1", ManifestSha(tampered, _release)).Reason!.ShouldContain("lib/a.txt: mismatch");
        var unsigned = new TestPackage("vendor.acme", "1.0.2");
        Install(cache, unsigned.ToWpkg(null), "vendor.acme", "1.0.2", ManifestSha(unsigned, null)).Reason!.ShouldContain("NoSignature");
        using var stranger = new TestKey("stranger");
        Install(cache, unsigned.ToWpkg(stranger), "vendor.acme", "1.0.2", ManifestSha(unsigned, stranger)).Reason!.ShouldContain("UntrustedKey");

        // Unsafe archives.
        Install(cache, Zip(("../escape.txt", "x"), ("manifest.json", "{}")), "vendor.acme", "1.0.3", new string('a', 64)).Error.ShouldBe("iho.package.transfer_failed");
        Install(cache, Encoding.UTF8.GetBytes("not a zip"), "vendor.acme", "1.0.3", new string('a', 64)).Error.ShouldBe("iho.package.transfer_failed");
        cache.Install("../vendor", "1.0.0", sha, file, new HashSet<string>()).Error.ShouldBe("iho.package.transfer_failed");
        Directory.EnumerateDirectories(cache.Root).Select(Path.GetFileName).ShouldBe(["vendor.acme"], "no staging folder is left behind");
    }

    [Fact]
    public void IHO_U_038_Package_cache_keeps_the_last_3_versions()
    {
        var cache = new PackageCache(Path.Combine(_folder, "packages"), Keys(), _time);
        var folders = new List<string>();
        for (var minor = 0; minor < 3; minor++)
        {
            var package = new TestPackage("vendor.acme", $"1.{minor}.0");
            folders.Add(Install(cache, package.ToWpkg(_release), "vendor.acme", $"1.{minor}.0", ManifestSha(package, _release)).Folder!);
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        cache.Versions("vendor.acme").Count.ShouldBe(3);

        // A 4th version removes the oldest...
        var fourth = new TestPackage("vendor.acme", "1.3.0");
        Install(cache, fourth.ToWpkg(_release), "vendor.acme", "1.3.0", ManifestSha(fourth, _release));
        cache.Versions("vendor.acme").Count.ShouldBe(3);
        Directory.Exists(folders[0]).ShouldBeFalse();

        // ...unless it is in use.
        _time.Advance(TimeSpan.FromMinutes(1));
        var fifth = new TestPackage("vendor.acme", "1.4.0");
        Install(cache, fifth.ToWpkg(_release), "vendor.acme", "1.4.0", ManifestSha(fifth, _release), inUse: folders[1]);
        Directory.Exists(folders[1]).ShouldBeTrue();
        cache.Versions("vendor.acme").Count.ShouldBe(4);

        // Other packages are counted on their own.
        var other = new TestPackage("vendor.other", "1.0.0");
        Install(cache, other.ToWpkg(_release), "vendor.other", "1.0.0", ManifestSha(other, _release)).Error.ShouldBeNull();
        cache.Versions("vendor.other").Count.ShouldBe(1);
    }

    [Fact]
    public void IHO_U_048_Development_signed_packages_refused_unless_the_site_allows_them()
    {
        var keys = Keys();
        var cache = new PackageCache(Path.Combine(_folder, "packages"), keys, _time);
        var package = new TestPackage("vendor.acme", "2.0.0");
        var archive = package.ToWpkg(_development);
        var sha = ManifestSha(package, _development);

        Install(cache, archive, "vendor.acme", "2.0.0", sha).Reason!.ShouldContain("UntrustedKey");
        keys.SetSite([new PackageKey(_development.KeyId, _development.PublicKey, Development: true)], allowDevelopment: true);
        Install(cache, archive, "vendor.acme", "2.0.0", sha).Error.ShouldBeNull();

        // A site key cannot replace an embedded release key with the same id.
        var forged = new TestKey(_release.KeyId);
        var other = new TestPackage("vendor.acme", "2.0.1");
        keys.SetSite([new PackageKey(forged.KeyId, forged.PublicKey, Development: false)], allowDevelopment: true);
        Install(cache, other.ToWpkg(forged), "vendor.acme", "2.0.1", ManifestSha(other, forged)).Reason!.ShouldContain("Mismatch");
        forged.Dispose();
    }

    private HostPackageKeys Keys()
    {
        var keys = new HostPackageKeys(_time, [new PackageKey(_release.KeyId, _release.PublicKey, Development: false)]);
        keys.SetSite([new PackageKey(_development.KeyId, _development.PublicKey, Development: true)], allowDevelopment: false);
        return keys;
    }

    private (string? Folder, string? Error, string? Reason) Install(PackageCache cache, byte[] archive, string id, string version, string sha, string? inUse = null)
    {
        var file = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".zip");
        File.WriteAllBytes(file, archive);
        return cache.Install(id, version, sha, file, inUse is null ? new HashSet<string>() : new HashSet<string> { inUse });
    }

    private static string ManifestSha(TestPackage package, TestKey? key) => Convert.ToHexStringLower(SHA256.HashData(package.Build(key)["manifest.json"]));

    private static IEnumerable<PackageChunk> ChunkList(byte[] archive, int size)
    {
        for (var offset = 0; offset < archive.Length; offset += size)
        {
            var length = Math.Min(size, archive.Length - offset);
            yield return new PackageChunk
            {
                Offset = (ulong)offset,
                Data = ByteString.CopyFrom(archive, offset, length),
                TotalSize = offset + length == archive.Length ? (ulong)archive.Length : 0,
            };
        }
    }

    private static IAsyncEnumerable<PackageChunk> Chunks(byte[] archive, int size = PackageReceiver.MaxChunkBytes) => ChunkList(archive, size).ToAsyncEnumerable();

    private static byte[] Zip(params (string Path, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        return stream.ToArray();
    }
}
