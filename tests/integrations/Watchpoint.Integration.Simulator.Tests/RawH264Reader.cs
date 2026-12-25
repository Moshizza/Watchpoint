using Watchpoint.Integration.Simulator.Engine.Video;

namespace Watchpoint.Integration.Simulator.Tests;

/// <summary>Reads back what <see cref="RawH264Encoder"/> writes, by the rules of H.264 (7.3), and nothing else.</summary>
internal sealed class RawH264Reader
{
    private byte[] _blocks = [];

    /// <summary>Gets the size the last sequence parameters gave, in macroblocks.</summary>
    public (int Wide, int High) Size { get; private set; }

    /// <summary>Gets how many macroblocks the last picture sent.</summary>
    public int Sent { get; private set; }

    /// <summary>Reads an access unit into the picture.</summary>
    /// <returns>The types of its units.</returns>
    public List<int> Read(ReadOnlySpan<byte> stream)
    {
        List<int> types = [];
        var starts = new List<int>();
        for (var i = 0; i + 3 < stream.Length; i++)
        {
            if (stream[i..].StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 1]))
            {
                starts.Add(i + 4);
            }
        }

        for (var i = 0; i < starts.Count; i++)
        {
            var unit = stream[starts[i]..(i + 1 < starts.Count ? starts[i + 1] - 4 : stream.Length)];
            types.Add(unit[0] & 31);
            var bits = new Bits(Unescape(unit[1..]));
            switch (unit[0] & 31)
            {
                case 7:
                    ReadSequence(bits);
                    break;
                case 1 or 5:
                    ReadSlice(bits, (unit[0] & 31) == 5);
                    break;
            }
        }

        return types;
    }

    /// <summary>The samples of a macroblock as they are shown now.</summary>
    public ReadOnlySpan<byte> Block(int block) => _blocks.AsSpan(block * 384, 384);

    private static byte[] Unescape(ReadOnlySpan<byte> unit)
    {
        List<byte> bytes = [];
        for (var i = 0; i < unit.Length; i++)
        {
            if (i >= 2 && unit[i] == 3 && unit[i - 1] == 0 && unit[i - 2] == 0)
            {
                continue;
            }

            if (i >= 2 && unit[i] < 3 && unit[i - 1] == 0 && unit[i - 2] == 0)
            {
                throw new InvalidDataException("A start code inside a unit.");
            }

            bytes.Add(unit[i]);
        }

        return [.. bytes];
    }

    private void ReadSequence(Bits bits)
    {
        bits.Skip(24);
        bits.Unsigned();
        bits.Unsigned();
        bits.Unsigned();
        bits.Unsigned();
        bits.Skip(1);
        Size = ((int)bits.Unsigned() + 1, (int)bits.Unsigned() + 1);
        _blocks = new byte[Size.Wide * Size.High * 384];
    }

    private void ReadSlice(Bits bits, bool key)
    {
        bits.Unsigned();
        bits.Unsigned();
        bits.Unsigned();
        bits.Skip(8);
        if (key)
        {
            bits.Unsigned();
            bits.Skip(2);
        }
        else
        {
            bits.Skip(3);
        }

        bits.Unsigned();
        bits.Unsigned();
        Sent = 0;
        for (var block = 0; block < Size.Wide * Size.High; block++)
        {
            if (!key)
            {
                block += (int)bits.Unsigned();
                if (block == Size.Wide * Size.High)
                {
                    return;
                }
            }

            if (bits.Unsigned() != (key ? 25u : 30u))
            {
                throw new InvalidDataException("Not a macroblock of samples.");
            }

            bits.Bytes(384).CopyTo(_blocks.AsSpan(block * 384));
            Sent++;
        }
    }

    private sealed class Bits(byte[] bytes)
    {
        private int _at;

        public void Skip(int count) => _at += count;

        public uint Unsigned()
        {
            var zeros = 0;
            while (Next() == 0)
            {
                zeros++;
            }

            var value = 1u;
            for (var i = 0; i < zeros; i++)
            {
                value = (value << 1) | Next();
            }

            return value - 1;
        }

        public ReadOnlySpan<byte> Bytes(int count)
        {
            _at = (_at + 7) / 8 * 8;
            var from = _at / 8;
            _at += count * 8;
            return bytes.AsSpan(from, count);
        }

        private uint Next()
        {
            var bit = (uint)(bytes[_at / 8] >> (7 - (_at % 8))) & 1;
            _at++;
            return bit;
        }
    }
}
