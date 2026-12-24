using System.Buffers.Binary;
using System.Globalization;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Internal.Validation;

/// <summary>PNG and JPEG: the dimensions from the header only, nothing is decoded (spec FIL §6.3).</summary>
internal sealed class ImageValidator : IFileValidator
{
    private const int MaxSide = 30_000;
    private const long MaxPixels = 400_000_000;

    public IReadOnlySet<string> ContentTypes { get; } = new HashSet<string>(StringComparer.Ordinal) { "image/png", "image/jpeg" };

    public ValueTask<Result<ValidatedFile>> ValidateAsync(Stream content, NewFile file, CancellationToken ct)
    {
        Result<ValidatedFile> result;
        if (Read(content) is not var (width, height))
        {
            result = ContentRefused.By("structure");
        }
        else if (Check(width, height) is { } refused)
        {
            result = ContentRefused.By(refused);
        }
        else
        {
            result = new ValidatedFile(null, new Dictionary<string, string>
            {
                ["width"] = width.ToString(CultureInfo.InvariantCulture),
                ["height"] = height.ToString(CultureInfo.InvariantCulture),
            });
        }

        return ValueTask.FromResult(result);
    }

    /// <summary>Which limit the dimensions break, if any.</summary>
    public static string? Check(long width, long height) => width is < 1 or > MaxSide || height is < 1 or > MaxSide
        ? "dimensions"
        : width * height > MaxPixels ? "pixels" : null;

    /// <summary>The dimensions of a PNG or JPEG, or <see langword="null"/> when there is no header.</summary>
    public static (long Width, long Height)? Read(Stream content)
    {
        Span<byte> head = stackalloc byte[24];
        if (content.ReadAtLeast(head[..2], 2, throwOnEndOfStream: false) < 2)
        {
            return null;
        }

        if (head[0] == 0xFF && head[1] == 0xD8)
        {
            return ReadJpeg(content);
        }

        // PNG: the signature, then IHDR must be the first chunk.
        if (content.ReadAtLeast(head[2..], 22, throwOnEndOfStream: false) < 22 || !head[12..16].SequenceEqual("IHDR"u8))
        {
            return null;
        }

        return (BinaryPrimitives.ReadUInt32BigEndian(head[16..]), BinaryPrimitives.ReadUInt32BigEndian(head[20..]));
    }

    // Segment by segment up to the frame header (SOF); the image data comes after it.
    private static (long Width, long Height)? ReadJpeg(Stream content)
    {
        Span<byte> frame = stackalloc byte[5];
        while (true)
        {
            var marker = content.ReadByte();
            if (marker != 0xFF)
            {
                return null;
            }

            while (marker == 0xFF)
            {
                marker = content.ReadByte();
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD8))
            {
                continue;
            }

            if (marker is < 0 or 0xD9 or 0xDA)
            {
                return null;
            }

            var high = content.ReadByte();
            var low = content.ReadByte();
            var length = (high << 8) | low;
            if (low < 0 || length < 2)
            {
                return null;
            }

            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                return content.ReadAtLeast(frame, 5, throwOnEndOfStream: false) < 5
                    ? null
                    : (BinaryPrimitives.ReadUInt16BigEndian(frame[3..]), BinaryPrimitives.ReadUInt16BigEndian(frame[1..]));
            }

            content.Seek(length - 2, SeekOrigin.Current);
        }
    }
}
