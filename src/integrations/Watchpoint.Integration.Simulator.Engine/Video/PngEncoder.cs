using System.Buffers.Binary;
using System.IO.Compression;

namespace Watchpoint.Integration.Simulator.Engine.Video;

/// <summary>Writes a picture as a PNG file: 8 bits of red, green and blue, without a filter.</summary>
public static class PngEncoder
{
    /// <summary>Encodes a picture.</summary>
    /// <param name="frame">The picture.</param>
    /// <returns>The file.</returns>
    public static byte[] Encode(VideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        using var file = new MemoryStream();
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, frame.Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), frame.Height);
        (header[8], header[9]) = (8, 2);
        Chunk(file, "IHDR"u8, header);
        using (var packed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            {
                var row = new byte[1 + (frame.Width * 3)];
                for (var y = 0; y < frame.Height; y++)
                {
                    for (var x = 0; x < frame.Width; x++)
                    {
                        Rgb(frame, x, y, row.AsSpan(1 + (x * 3), 3));
                    }

                    zlib.Write(row);
                }
            }

            Chunk(file, "IDAT"u8, packed.GetBuffer().AsSpan(0, (int)packed.Length));
        }

        Chunk(file, "IEND"u8, []);
        return file.ToArray();
    }

    /// <summary>BT.601, limited range: what the stream says too.</summary>
    private static void Rgb(VideoFrame frame, int x, int y, Span<byte> rgb)
    {
        var colour = (y / 2 * (frame.Width / 2)) + (x / 2);
        var (luma, cb, cr) = (1.164 * (frame.Luma[(y * frame.Width) + x] - 16), frame.Cb[colour] - 128, frame.Cr[colour] - 128);
        rgb[0] = Clamp(luma + (1.596 * cr));
        rgb[1] = Clamp(luma - (0.392 * cb) - (0.813 * cr));
        rgb[2] = Clamp(luma + (2.017 * cb));

        static byte Clamp(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
    }

    private static void Chunk(MemoryStream file, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        file.Write(number);
        file.Write(type);
        file.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc(Crc(uint.MaxValue, type), data));
        file.Write(number);
    }

    /// <summary>The CRC-32 of PNG, bit by bit: the pictures are small.</summary>
    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xEDB88320;
            }
        }

        return crc;
    }
}
