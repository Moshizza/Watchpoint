namespace Watchpoint.Integration.Simulator.Engine.Video;

/// <summary>A picture in YCbCr 4:2:0. Its sides are whole macroblocks of 16 pixels.</summary>
public sealed class VideoFrame
{
    /// <summary>Initializes a new instance of the <see cref="VideoFrame"/> class.</summary>
    /// <param name="blocksWide">The width in macroblocks.</param>
    /// <param name="blocksHigh">The height in macroblocks.</param>
    public VideoFrame(int blocksWide, int blocksHigh)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blocksWide);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blocksHigh);
        BlocksWide = blocksWide;
        BlocksHigh = blocksHigh;
        Luma = new byte[Width * Height];
        Cb = new byte[Width * Height / 4];
        Cr = new byte[Width * Height / 4];
    }

    public int BlocksWide { get; }

    public int BlocksHigh { get; }

    public int Width => BlocksWide * 16;

    public int Height => BlocksHigh * 16;

    public byte[] Luma { get; }

    public byte[] Cb { get; }

    public byte[] Cr { get; }

    /// <summary>Copies the 384 samples of a macroblock: 256 of luma, 64 of each colour.</summary>
    /// <param name="block">The macroblock, row by row.</param>
    /// <param name="samples">Gets the samples.</param>
    public void ReadBlock(int block, Span<byte> samples)
    {
        var (row, column) = Math.DivRem(block, BlocksWide);
        for (var y = 0; y < 16; y++)
        {
            Luma.AsSpan((((row * 16) + y) * Width) + (column * 16), 16).CopyTo(samples[(y * 16)..]);
        }

        for (var y = 0; y < 8; y++)
        {
            var from = (((row * 8) + y) * Width / 2) + (column * 8);
            Cb.AsSpan(from, 8).CopyTo(samples[(256 + (y * 8))..]);
            Cr.AsSpan(from, 8).CopyTo(samples[(320 + (y * 8))..]);
        }
    }
}
