using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>A chip that refuses a command.</summary>
internal sealed class ChipException(uint command, uint code) : Exception($"The security chip refused the command {command:X} with {code:X}.");

/// <summary>
/// The TPM 2.0 chip through the device of the kernel (ADR-005). Three commands are enough: make the key, sign, forget the key. The chip makes the same key
/// every time from the same template until it is cleared, so that nothing is stored.
/// </summary>
/// <param name="device">The device of the kernel that shares the chip between programs.</param>
/// <param name="open">Opens it; tests have a chip in software.</param>
internal sealed class LinuxChip(string device = "/dev/tpmrm0", Func<Stream>? open = null) : IChip
{
    // TPM 2.0 Library, part 2: the names of the specification.
    private const ushort StSessions = 0x8002;
    private const ushort StNoSessions = 0x8001;
    private const ushort StHashCheck = 0x8024;
    private const uint CreatePrimary = 0x131;
    private const uint SignHash = 0x15D;
    private const uint FlushContext = 0x165;
    private const uint RhOwner = 0x40000001;
    private const uint RhNull = 0x40000007;
    private const uint RsPassword = 0x40000009;
    private const ushort AlgSha256 = 0x0B;
    private const ushort AlgNull = 0x10;
    private const ushort AlgEcdsa = 0x18;
    private const ushort AlgEcc = 0x23;
    private const ushort EccNistP256 = 0x03;
    private const int Coordinate = 32;
    private const int Header = 10;

    // fixedTPM, fixedParent, sensitiveDataOrigin, userWithAuth, noDA, sign: it stays in this chip, was made by it, and only signs.
    private const uint Attributes = 1 << 1 | 1 << 4 | 1 << 5 | 1 << 6 | 1 << 10 | 1 << 18;

    public ChipReading Read()
    {
        if (open is null && !File.Exists(device))
        {
            return ChipReading.Missing;
        }

        // Shared: another Watchpoint process, or another program, may have it open.
        using var chip = open?.Invoke() ?? new FileStream(device, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0);
        var (handle, point) = Make(chip);
        try
        {
            using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = point });
            return ChipProof.Of(key, hash => Sign(chip, handle, hash));
        }
        finally
        {
            Send(chip, StNoSessions, FlushContext, new Writer().U32(handle));
        }
    }

    private static (uint Handle, ECPoint Point) Make(Stream chip)
    {
        var template = new Writer().U16(AlgEcc).U16(AlgSha256).U32(Attributes).Sized([])
            .U16(AlgNull).U16(AlgEcdsa).U16(AlgSha256).U16(EccNistP256).U16(AlgNull)
            .Sized(SHA256.HashData("watchpoint-licence/1"u8)).Sized([]);
        var answer = Send(chip, StSessions, CreatePrimary, WithoutPassword(RhOwner)
            .Sized(new Writer().Sized([]).Sized([]).ToArray()).Sized(template.ToArray()).Sized([]).U32(0));
        var handle = answer.U32();
        answer.Skip(sizeof(uint));
        var made = new Reader(answer.Sized());
        made.Skip(2 + 2 + 4);
        made.Sized();
        made.Skip(5 * sizeof(ushort));
        return (handle, new ECPoint { X = Number(made.Sized()), Y = Number(made.Sized()) });
    }

    private static byte[] Sign(Stream chip, uint handle, byte[] hash)
    {
        var answer = Send(chip, StSessions, SignHash, WithoutPassword(handle).Sized(hash).U16(AlgNull).U16(StHashCheck).U32(RhNull).Sized([]));
        answer.Skip(sizeof(uint) + (2 * sizeof(ushort)));
        return [.. Number(answer.Sized()), .. Number(answer.Sized())];
    }

    private static Writer WithoutPassword(uint handle) => new Writer().U32(handle).U32(9).U32(RsPassword).Sized([]).U8(0).Sized([]);

    private static Reader Send(Stream chip, ushort tag, uint command, Writer body)
    {
        var bytes = body.ToArray();
        // In one piece: the device takes each write for a whole command.
        chip.Write(new Writer().U16(tag).U32((uint)(bytes.Length + Header)).U32(command).Raw(bytes).ToArray());
        var buffer = new byte[4096];
        var read = 0;
        while (read < Header || read < BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(2)))
        {
            var now = chip.Read(buffer, read, buffer.Length - read);
            read += now > 0 ? now : throw new EndOfStreamException("The security chip did not finish its answer.");
        }

        var answer = new Reader(buffer[..read]);
        answer.Skip(6);
        return answer.U32() is var code and not 0 ? throw new ChipException(command, code) : answer;
    }

    private static byte[] Number(byte[] value) => [.. new byte[Coordinate - value.Length], .. value];

    private sealed class Writer
    {
        private readonly List<byte> _bytes = [];

        public Writer U8(byte value) => Raw([value]);

        public Writer U16(ushort value) => Raw([(byte)(value >> 8), (byte)value]);

        public Writer U32(uint value) => U16((ushort)(value >> 16)).U16((ushort)value);

        public Writer Sized(byte[] value) => U16((ushort)value.Length).Raw(value);

        public Writer Raw(byte[] value)
        {
            _bytes.AddRange(value);
            return this;
        }

        public byte[] ToArray() => [.. _bytes];
    }

    private sealed class Reader(byte[] bytes)
    {
        private int _at;

        public void Skip(int count) => _at += count;

        public uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Take(sizeof(uint)));

        public byte[] Sized() => Take(BinaryPrimitives.ReadUInt16BigEndian(Take(sizeof(ushort))));

        private byte[] Take(int count) => bytes[_at..(_at += count)];
    }
}
