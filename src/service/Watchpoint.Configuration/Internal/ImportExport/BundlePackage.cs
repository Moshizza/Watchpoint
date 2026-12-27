using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Internal.ImportExport;

/// <summary>
/// The ZIP of a bundle with files (spec CFG §10.1): <c>bundle.json</c>, then <c>files/&lt;id&gt;</c> for each file of its list. It comes from
/// anywhere: its directory is measured before it is read, it holds exactly what the list names, and no name in it is used as a path.
/// </summary>
internal sealed class BundlePackage : IAsyncDisposable
{
    /// <summary>The file category of an uploaded bundle.</summary>
    public const string Category = "config.import";

    /// <summary>The most a ZIP, and all that is in it, may take: below what needs the 64-bit form of a ZIP.</summary>
    public const long MaxBytes = 2L * 1024 * 1024 * 1024;

    public const int MaxFiles = 1000;

    public const long MaxJsonBytes = 32L * 1024 * 1024;

    private const string JsonName = "bundle.json";
    private const int EndSize = 22;
    private const int MaxDirectoryEntry = 512;

    private readonly ZipArchive _archive;

    private BundlePackage(ZipArchive archive, ConfigBundle bundle)
    {
        _archive = archive;
        Bundle = bundle;
    }

    public ConfigBundle Bundle { get; }

    /// <summary>Whether a bundle with files is within the limits.</summary>
    public static bool Fits(ConfigBundle bundle, long jsonBytes) =>
        bundle.Files.Count <= MaxFiles && jsonBytes <= MaxJsonBytes && bundle.Files.Sum(f => Math.Min(f.Size, MaxBytes)) + jsonBytes <= MaxBytes;

    public static Error TooLarge() =>
        Error.Unprocessable(ConfigurationErrors.BundleTooLarge, ("maxFiles", MaxFiles), ("maxMegabytes", MaxBytes / (1024 * 1024)));

    public static async Task WriteAsync(Stream target, ConfigBundle bundle, Func<BundleFile, CancellationToken, Task<Stream>> open, CancellationToken ct)
    {
        var output = new LateWrites(target);
        var archive = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct).ConfigureAwait(false);
        await using (archive.ConfigureAwait(false))
        {
            await AddAsync(archive, JsonName, new MemoryStream(ConfigBundleJson.Write(bundle)), CompressionLevel.Optimal, ct).ConfigureAwait(false);
            foreach (var file in bundle.Files.Where(f => !f.Missing))
            {
                // Pictures are compressed already.
                var level = file.ContentType == "image/svg+xml" ? CompressionLevel.Optimal : CompressionLevel.NoCompression;
                await AddAsync(archive, NameOf(file), await open(file, ct).ConfigureAwait(false), level, ct).ConfigureAwait(false);
            }
        }

        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads the directory and the document; the files are read when they are asked for.</summary>
    /// <param name="content">The ZIP, seekable; it stays the caller's.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The package; <c>config.import.invalid_bundle</c> or <c>config.bundle.too_large</c>.</returns>
    public static async Task<Result<BundlePackage>> OpenAsync(Stream content, CancellationToken ct)
    {
        if (content.Length > MaxBytes)
        {
            return TooLarge();
        }

        if (await RefuseDirectoryAsync(content, ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        ZipArchive? archive = null;
        try
        {
            content.Position = 0;
            archive = await ZipArchive.CreateAsync(content, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, ct).ConfigureAwait(false);
            var read = await ReadAsync(archive, ct).ConfigureAwait(false);
            if (read.TryGetValue(out var bundle, out var invalid))
            {
                var package = new BundlePackage(archive, bundle);
                archive = null;
                return package;
            }

            return invalid;
        }
        catch (InvalidDataException)
        {
            return Invalid("zip");
        }
        finally
        {
            if (archive is not null)
            {
                await archive.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The content of a file of the list that is not missing. What comes out is counted: more than the list says, and damaged data, is an
    /// <see cref="InvalidDataException"/>.
    /// </summary>
    public async Task<Stream> OpenAsync(BundleFile file, CancellationToken ct) =>
        new CountedStream(await _archive.GetEntry(NameOf(file))!.OpenAsync(ct).ConfigureAwait(false), file.Size);

    /// <summary>The size the ZIP gives for a file of the list; <see langword="null"/> when it is not in it.</summary>
    public long? SizeOf(BundleFile file) => _archive.GetEntry(NameOf(file))?.Length;

    public ValueTask DisposeAsync() => _archive.DisposeAsync();

    private static async Task<Result<ConfigBundle>> ReadAsync(ZipArchive archive, CancellationToken ct)
    {
        if (archive.GetEntry(JsonName) is not { } json)
        {
            return Invalid("zip");
        }

        if (json.Length > MaxJsonBytes)
        {
            return TooLarge();
        }

        var bytes = new byte[json.Length];
        var stream = new CountedStream(await json.OpenAsync(ct).ConfigureAwait(false), json.Length);
        await using (stream.ConfigureAwait(false))
        {
            if (await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false) != bytes.Length
                || await stream.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
            {
                return Invalid("zip");
            }
        }

        if (!ConfigBundleJson.Parse(bytes).TryGetValue(out var bundle, out var invalid))
        {
            return invalid;
        }

        if (!Fits(bundle, json.Length))
        {
            return TooLarge();
        }

        // Nothing but the files of the list, and nothing twice. One that is not there or of another size is told with the document that uses it.
        HashSet<string> names = [JsonName, .. bundle.Files.Where(f => !f.Missing).Select(NameOf)];
        return archive.Entries.All(e => names.Remove(e.FullName)) ? bundle : Invalid("entries");
    }

    /// <summary>
    /// The end record says how many entries there are and how long the directory is. Checked first, because the reader keeps an object
    /// for every entry: the directory must end where the record begins, which must be the end of the file.
    /// </summary>
    private static async Task<Error?> RefuseDirectoryAsync(Stream content, CancellationToken ct)
    {
        if (content.Length < EndSize)
        {
            return Invalid("zip");
        }

        var end = new byte[EndSize];
        content.Position = content.Length - EndSize;
        await content.ReadExactlyAsync(end, ct).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32LittleEndian(end) != 0x06054B50)
        {
            return Invalid("zip");
        }

        int here = BinaryPrimitives.ReadUInt16LittleEndian(end.AsSpan(8)), all = BinaryPrimitives.ReadUInt16LittleEndian(end.AsSpan(10));
        long size = BinaryPrimitives.ReadUInt32LittleEndian(end.AsSpan(12)), offset = BinaryPrimitives.ReadUInt32LittleEndian(end.AsSpan(16));
        return all > MaxFiles + 1 ? TooLarge()
            : here != all || size > (long)all * MaxDirectoryEntry || offset + size != content.Length - EndSize ? Invalid("zip") : null;
    }

    private static async Task AddAsync(ZipArchive archive, string name, Stream content, CompressionLevel level, CancellationToken ct)
    {
        await using (content.ConfigureAwait(false))
        {
            var entry = await archive.CreateEntry(name, level).OpenAsync(ct).ConfigureAwait(false);
            await using (entry.ConfigureAwait(false))
            {
                await content.CopyToAsync(entry, ct).ConfigureAwait(false);
            }
        }
    }

    private static string NameOf(BundleFile file) => string.Create(CultureInfo.InvariantCulture, $"files/{file.Id:D}");

    private static Error Invalid(string reason) => Error.Create(ErrorKind.Validation, ConfigurationErrors.ImportInvalidBundle, ("reason", reason));

    /// <summary>
    /// The ZIP writer ends an entry with a few synchronous writes, which a response does not take: they are kept until the next asynchronous one.
    /// </summary>
    private sealed class LateWrites(Stream target) : Stream
    {
        private readonly MemoryStream _kept = new();
        private long _written;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => _written; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _kept.Write(buffer);
            _written += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await FlushAsync(cancellationToken).ConfigureAwait(false);
            await target.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            _written += buffer.Length;
        }

        public override void Flush()
        {
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            if (_kept.Length > 0)
            {
                await target.WriteAsync(_kept.GetBuffer().AsMemory(0, (int)_kept.Length), cancellationToken).ConfigureAwait(false);
                _kept.SetLength(0);
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
