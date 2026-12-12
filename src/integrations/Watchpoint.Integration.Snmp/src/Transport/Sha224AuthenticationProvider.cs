using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Security;

namespace Watchpoint.Integration.Snmp.Transport;

/// <summary>
/// usmHMAC128SHA224AuthProtocol (RFC 7860): HMAC-SHA-224 truncated to 16 octets, key localisation as RFC 3414 A.2 with SHA-224.
/// SharpSnmpLib and .NET have no SHA-224, so it is implemented here (FIPS 180-4: SHA-256 with other initial values, truncated).
/// </summary>
internal sealed class Sha224AuthenticationProvider : IAuthenticationProvider
{
    private const int MacLength = 16;
    private readonly byte[] _password;
    private readonly ConcurrentDictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    public Sha224AuthenticationProvider(OctetString phrase)
    {
        ArgumentNullException.ThrowIfNull(phrase);
        _password = phrase.GetRaw();
    }

    /// <inheritdoc/>
    public OctetString CleanDigest => new(new byte[MacLength]);

    /// <inheritdoc/>
    public int DigestLength => MacLength;

    /// <inheritdoc/>
    /// <remarks>
    /// Cached per passphrase and engine id: the privacy providers ask for their key again on every message they encrypt
    /// or decrypt, and each localisation hashes 1 MiB (hundreds of milliseconds for the first messages to an agent,
    /// enough on a loaded machine to exceed a request timeout).
    /// </remarks>
    public byte[] PasswordToKey(byte[] password, byte[] engineId)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(engineId);
        if (password.Length < 8)
        {
            throw new ArgumentException("The authentication passphrase must have at least 8 characters.", nameof(password));
        }

        var key = _keys.GetOrAdd(Convert.ToHexString(password) + ":" + Convert.ToHexString(engineId), _ => Localise(password, engineId));
        return (byte[])key.Clone();
    }

    /// <summary>RFC 3414 A.2.2 with SHA-224; optimised at once, as the 1 MiB loop would otherwise start as tier-0 code.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static byte[] Localise(byte[] password, byte[] engineId)
    {

        // RFC 3414 A.2.2: hash 1 MiB of the repeated password, then localise with the engine id.
        var hash = new Sha224();
        var block = new byte[64];
        var index = 0;
        for (var count = 0; count < 1_048_576; count += 64)
        {
            for (var i = 0; i < 64; i++)
            {
                block[i] = password[index++ % password.Length];
            }

            hash.Update(block);
        }

        var ku = hash.Final();
        var localise = new Sha224();
        localise.Update(ku);
        localise.Update(engineId);
        localise.Update(ku);
        return localise.Final();
    }

    /// <inheritdoc/>
    public OctetString ComputeHash(VersionCode version, ISegment header, SecurityParameters parameters, ISnmpData data, IPrivacyProvider privacy, byte[]? length)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var engineId = parameters.EngineId?.GetRaw() ?? [];
        var key = PasswordToKey(_password, engineId);
        var message = ByteTool.PackMessage(length, version, header, parameters, data).ToBytes();
        var mac = Hmac(key, message);
        return new OctetString(mac.AsSpan(0, MacLength).ToArray());
    }

    /// <summary>Computes HMAC-SHA-224 (RFC 2104 with a 64-octet block).</summary>
    public static byte[] Hmac(byte[] key, byte[] message)
    {
        var k = key.Length > 64 ? Sha224.Hash(key) : key;
        var inner = new byte[64];
        var outer = new byte[64];
        for (var i = 0; i < 64; i++)
        {
            var b = i < k.Length ? k[i] : (byte)0;
            inner[i] = (byte)(b ^ 0x36);
            outer[i] = (byte)(b ^ 0x5c);
        }

        var h = new Sha224();
        h.Update(inner);
        h.Update(message);
        var innerHash = h.Final();
        var o = new Sha224();
        o.Update(outer);
        o.Update(innerHash);
        return o.Final();
    }
}

/// <summary>SHA-224 (FIPS 180-4).</summary>
internal sealed class Sha224
{
    private static readonly uint[] _k =
    [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
    ];

    private readonly uint[] _h = [0xc1059ed8, 0x367cd507, 0x3070dd17, 0xf70e5939, 0xffc00b31, 0x68581511, 0x64f98fa7, 0xbefa4fa4];
    private readonly byte[] _buffer = new byte[64];
    private readonly uint[] _w = new uint[64];
    private int _buffered;
    private ulong _length;

    public static byte[] Hash(ReadOnlySpan<byte> data)
    {
        var sha = new Sha224();
        sha.Update(data);
        return sha.Final();
    }

    public void Update(ReadOnlySpan<byte> data)
    {
        _length += (ulong)data.Length;
        while (data.Length > 0)
        {
            var take = Math.Min(64 - _buffered, data.Length);
            data[..take].CopyTo(_buffer.AsSpan(_buffered));
            _buffered += take;
            data = data[take..];
            if (_buffered == 64)
            {
                Compress(_buffer);
                _buffered = 0;
            }
        }
    }

    public byte[] Final()
    {
        var bits = _length * 8;
        var padding = new byte[(_buffered < 56 ? 56 : 120) - _buffered + 8];
        padding[0] = 0x80;
        BinaryPrimitives.WriteUInt64BigEndian(padding.AsSpan(padding.Length - 8), bits);
        Update(padding);
        var result = new byte[28];
        for (var i = 0; i < 7; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(i * 4), _h[i]);
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Compress(ReadOnlySpan<byte> block)
    {
        for (var i = 0; i < 16; i++)
        {
            _w[i] = BinaryPrimitives.ReadUInt32BigEndian(block[(i * 4)..]);
        }

        for (var i = 16; i < 64; i++)
        {
            var s0 = uint.RotateRight(_w[i - 15], 7) ^ uint.RotateRight(_w[i - 15], 18) ^ (_w[i - 15] >> 3);
            var s1 = uint.RotateRight(_w[i - 2], 17) ^ uint.RotateRight(_w[i - 2], 19) ^ (_w[i - 2] >> 10);
            _w[i] = _w[i - 16] + s0 + _w[i - 7] + s1;
        }

        uint a = _h[0], b = _h[1], c = _h[2], d = _h[3], e = _h[4], f = _h[5], g = _h[6], h = _h[7];
        for (var i = 0; i < 64; i++)
        {
            var s1 = uint.RotateRight(e, 6) ^ uint.RotateRight(e, 11) ^ uint.RotateRight(e, 25);
            var ch = (e & f) ^ (~e & g);
            var t1 = h + s1 + ch + _k[i] + _w[i];
            var s0 = uint.RotateRight(a, 2) ^ uint.RotateRight(a, 13) ^ uint.RotateRight(a, 22);
            var maj = (a & b) ^ (a & c) ^ (b & c);
            var t2 = s0 + maj;
            h = g;
            g = f;
            f = e;
            e = d + t1;
            d = c;
            c = b;
            b = a;
            a = t1 + t2;
        }

        _h[0] += a;
        _h[1] += b;
        _h[2] += c;
        _h[3] += d;
        _h[4] += e;
        _h[5] += f;
        _h[6] += g;
        _h[7] += h;
    }
}
