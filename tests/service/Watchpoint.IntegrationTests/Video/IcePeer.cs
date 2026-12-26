using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Watchpoint.IntegrationTests.Video;

/// <summary>
/// The first step of a WebRTC client only: it asks at the media port whether somebody is there (STUN binding request, RFC 8489 and
/// RFC 8445 §7). go2rtc sends nothing to an address that has not passed this step.
/// </summary>
internal sealed partial class IcePeer
{
    private const uint Magic = 0x2112A442;

    public string User { get; } = "wptestuser";

    public string Password { get; } = "wptestpassword0123456789";

    /// <summary>An address of this machine others reach: go2rtc has no media on the loopback one.</summary>
    public static IPAddress Address { get; } = NetworkInterface.GetAllNetworkInterfaces()
        .Where(i => i.OperationalStatus == OperationalStatus.Up && i.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(i => i.GetIPProperties().UnicastAddresses).Select(a => a.Address).First(a => a.AddressFamily == AddressFamily.InterNetwork);

    public string Offer => string.Join("\r\n",
    [
        "v=0", "o=- 1 2 IN IP4 127.0.0.1", "s=-", "t=0 0", "a=group:BUNDLE 0", "m=video 9 UDP/TLS/RTP/SAVPF 102", "c=IN IP4 0.0.0.0",
        "a=ice-ufrag:" + User, "a=ice-pwd:" + Password, "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("AB", 32)), "a=setup:actpass", "a=mid:0",
        "a=recvonly", "a=rtcp-mux", "a=rtpmap:102 H264/90000", "a=fmtp:102 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f", string.Empty,
    ]);

    /// <summary>The credentials of go2rtc for this client, from its answer.</summary>
    public static (string User, string Password) Credentials(string answer) => (UserLine().Match(answer).Groups[1].Value, PasswordLine().Match(answer).Groups[1].Value);

    /// <summary>Asks at the media port, a few times, as UDP can lose a packet. Whether go2rtc said yes.</summary>
    public async Task<bool> IsAnsweredAsync(int port, (string User, string Password) gateway, CancellationToken ct)
    {
        using var socket = new UdpClient(AddressFamily.InterNetwork);
        socket.Connect(Address, port);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var id = RandomNumberGenerator.GetBytes(12);
            await socket.SendAsync(Request(id, gateway), ct);
            using var late = CancellationTokenSource.CreateLinkedTokenSource(ct);
            late.CancelAfter(TimeSpan.FromMilliseconds(400));
            try
            {
                while (true)
                {
                    var answer = (await socket.ReceiveAsync(late.Token)).Buffer;

                    // 0x0101: success. go2rtc asks back at the same time (0x0001).
                    if (answer.Length >= 20 && BinaryPrimitives.ReadUInt16BigEndian(answer) == 0x0101 && answer.AsSpan(8, 12).SequenceEqual(id))
                    {
                        return true;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Nothing came; once more.
            }
        }

        return false;
    }

    private byte[] Request(byte[] id, (string User, string Password) gateway)
    {
        using var message = new MemoryStream();
        Write16(message, 0x0001);
        Write16(message, 0);
        Write32(message, Magic);
        message.Write(id);
        Attribute(message, 0x0006, Encoding.ASCII.GetBytes(gateway.User + ":" + User));
        Attribute(message, 0x0024, [0x6E, 0x00, 0x01, 0xFF]);
        Attribute(message, 0x802A, [1, 2, 3, 4, 5, 6, 7, 8]);
#pragma warning disable CA5350 // The protocol asks for it.
        Attribute(message, 0x0008, HMACSHA1.HashData(Encoding.ASCII.GetBytes(gateway.Password), WithLength(message, 24)));
#pragma warning restore CA5350
        var checksum = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(checksum, Crc32(WithLength(message, 8)) ^ 0x5354554E);
        Attribute(message, 0x8028, checksum);
        return WithLength(message, 0);
    }

    /// <summary>The message so far, with a length that includes the attribute that comes next.</summary>
    private static byte[] WithLength(MemoryStream message, int next)
    {
        var bytes = message.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)(bytes.Length - 20 + next));
        return bytes;
    }

    private static void Attribute(MemoryStream message, ushort type, byte[] value)
    {
        Write16(message, type);
        Write16(message, (ushort)value.Length);
        message.Write(value);
        message.Write(new byte[(4 - (value.Length % 4)) % 4]);
    }

    private static void Write16(MemoryStream message, ushort value) => message.Write([(byte)(value >> 8), (byte)value]);

    private static void Write32(MemoryStream message, uint value) => message.Write([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);

    private static uint Crc32(byte[] bytes)
    {
        var crc = uint.MaxValue;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return ~crc;
    }

    [GeneratedRegex(@"^a=ice-ufrag:([^\r\n]+)", RegexOptions.Multiline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex UserLine();

    [GeneratedRegex(@"^a=ice-pwd:([^\r\n]+)", RegexOptions.Multiline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PasswordLine();
}
