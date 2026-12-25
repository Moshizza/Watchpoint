using System.Buffers;

namespace Watchpoint.Integration.Simulator.Engine.Video;

/// <summary>
/// Writes pictures as H.264 (constrained baseline, Annex B) without compressing anything: a macroblock is either sent as its samples (I_PCM) or
/// skipped because it did not change. Every decoder plays it, and it needs no library. For the small, mostly still pictures of the simulator only.
/// </summary>
/// <param name="blocksWide">The width in macroblocks.</param>
/// <param name="blocksHigh">The height in macroblocks.</param>
public sealed class RawH264Encoder(int blocksWide, int blocksHigh)
{
    private const int Samples = 384;
    private readonly byte[] _sent = new byte[blocksWide * blocksHigh * Samples];
    private int _frameNumber;
    private int _keyPictures;
    private bool _started;

    /// <summary>Encodes the next picture.</summary>
    /// <param name="frame">The picture.</param>
    /// <param name="key">Whether a viewer can start with it; the first one always is.</param>
    /// <returns>The access unit.</returns>
    public byte[] Encode(VideoFrame frame, bool key)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.BlocksWide != blocksWide || frame.BlocksHigh != blocksHigh)
        {
            throw new ArgumentException("The picture has another size.", nameof(frame));
        }

        key |= !_started;
        _started = true;
        using var output = new MemoryStream();
        WriteUnit(output, 0x09, [0xF0]);
        if (key)
        {
            _frameNumber = 0;
            WriteUnit(output, 0x67, SequenceParameters());
            WriteUnit(output, 0x68, PictureParameters());
        }

        WriteUnit(output, key ? (byte)0x65 : (byte)0x41, Slice(frame, key));
        _frameNumber = (_frameNumber + 1) & 0xFF;
        return output.ToArray();
    }

    private byte[] SequenceParameters()
    {
        var bits = new BitWriter();
        bits.Write(66, 8);        // baseline
        bits.Write(0xC0, 8);      // constrained
        bits.Write(30, 8);        // level 3.0
        bits.WriteUnsigned(0);
        bits.WriteUnsigned(4);    // 8 bits for the frame number
        bits.WriteUnsigned(2);    // shown in the order they are sent
        bits.WriteUnsigned(1);    // one reference picture
        bits.Write(0, 1);
        bits.WriteUnsigned((uint)blocksWide - 1);
        bits.WriteUnsigned((uint)blocksHigh - 1);
        bits.Write(0b1100, 4);    // whole frames, 8×8 inference, no cropping, no usability information
        return bits.Finish();
    }

    private static byte[] PictureParameters()
    {
        var bits = new BitWriter();
        bits.WriteUnsigned(0);
        bits.WriteUnsigned(0);
        bits.Write(0, 2);         // CAVLC
        bits.WriteUnsigned(0);
        bits.WriteUnsigned(0);
        bits.WriteUnsigned(0);
        bits.Write(0, 3);
        bits.WriteUnsigned(0);
        bits.WriteUnsigned(0);
        bits.WriteUnsigned(0);
        bits.Write(0b100, 3);     // the slices say that nothing is smoothed
        return bits.Finish();
    }

    private byte[] Slice(VideoFrame frame, bool key)
    {
        var bits = new BitWriter();
        bits.WriteUnsigned(0);
        bits.WriteUnsigned(key ? 7u : 5u);
        bits.WriteUnsigned(0);
        bits.Write((uint)_frameNumber, 8);
        if (key)
        {
            bits.WriteUnsigned((uint)(_keyPictures++ & 1));
            bits.Write(0, 2);
        }
        else
        {
            bits.Write(0, 3);     // one reference, in its usual place, kept as usual
        }

        bits.WriteUnsigned(0);
        bits.WriteUnsigned(1);    // no deblocking

        Span<byte> samples = stackalloc byte[Samples];
        var skipped = 0u;
        for (var block = 0; block < blocksWide * blocksHigh; block++)
        {
            frame.ReadBlock(block, samples);
            var sent = _sent.AsSpan(block * Samples, Samples);
            if (!key && samples.SequenceEqual(sent))
            {
                skipped++;
                continue;
            }

            if (!key)
            {
                bits.WriteUnsigned(skipped);
                skipped = 0;
            }

            bits.WriteUnsigned(key ? 25u : 30u);
            bits.WriteBytes(samples);
            samples.CopyTo(sent);
        }

        if (skipped > 0)
        {
            bits.WriteUnsigned(skipped);
        }

        return bits.Finish();
    }

    /// <summary>Writes a unit, with a 3 after two zeros wherever the content could look like the start of the next one.</summary>
    private static void WriteUnit(MemoryStream output, byte header, ReadOnlySpan<byte> payload)
    {
        output.Write([0, 0, 0, 1, header]);
        var zeros = 0;
        foreach (var value in payload)
        {
            if (zeros == 2 && value <= 3)
            {
                output.WriteByte(3);
                zeros = 0;
            }

            output.WriteByte(value);
            zeros = value == 0 ? zeros + 1 : 0;
        }
    }

    private sealed class BitWriter
    {
        private readonly ArrayBufferWriter<byte> _bytes = new();
        private int _current;
        private int _used;

        public void Write(uint value, int count)
        {
            for (var i = count - 1; i >= 0; i--)
            {
                _current = (_current << 1) | (int)((value >> i) & 1);
                if (++_used == 8)
                {
                    _bytes.Write([(byte)_current]);
                    (_current, _used) = (0, 0);
                }
            }
        }

        /// <summary>Exp-Golomb: as many zeros as the number has bits after its first.</summary>
        public void WriteUnsigned(uint value)
        {
            var length = 32 - System.Numerics.BitOperations.LeadingZeroCount(value + 1);
            Write(0, length - 1);
            Write(value + 1, length);
        }

        public void WriteBytes(ReadOnlySpan<byte> values)
        {
            Align();
            _bytes.Write(values);
        }

        public byte[] Finish()
        {
            Write(1, 1);
            Align();
            return _bytes.WrittenSpan.ToArray();
        }

        private void Align()
        {
            if (_used > 0)
            {
                Write(0, 8 - _used);
            }
        }
    }
}
