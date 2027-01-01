using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Watchpoint.Integration.Cameras.Onvif;

namespace Watchpoint.Integration.Cameras.Discovery;

/// <summary>A camera that answered a search.</summary>
/// <param name="Address">Its device service, on the address that the answer came from.</param>
/// <param name="Name">Its name.</param>
/// <param name="Hardware">Its model.</param>
/// <param name="Location">Where it says it is.</param>
internal sealed record FoundCamera(Uri Address, string? Name, string? Hardware, string? Location);

/// <summary>
/// Searches the networks of this machine for ONVIF cameras (WS-Discovery over IPv4). Everybody in the network can answer: an answer is good for the
/// address it came from only, and counts only when it names the question.
/// </summary>
internal static class WsDiscoveryProbe
{
    /// <summary>How long answers are waited for.</summary>
    public static readonly TimeSpan Listen = TimeSpan.FromSeconds(3);

    /// <summary>When the question is sent a second time: a datagram can be lost.</summary>
    public static readonly TimeSpan SecondAfter = TimeSpan.FromMilliseconds(500);

    /// <summary>How many cameras are taken.</summary>
    public const int MaxFound = 500;

    private const int MaxAnswers = 4 * MaxFound;
    private const int MaxInterfaces = 16;
    private const int MaxDatagram = 64 * 1024;
    private const string Scope = "onvif://www.onvif.org/";

    /// <summary>Gets where cameras listen.</summary>
    public static IPEndPoint Group { get; } = new(IPAddress.Parse("239.255.255.250"), 3702);

    /// <summary>The addresses of this machine from which a search can be made.</summary>
    public static IReadOnlyList<IPAddress> Interfaces() =>
    [
        .. NetworkInterface.GetAllNetworkInterfaces()
            .Where(i => i.OperationalStatus == OperationalStatus.Up && i.NetworkInterfaceType != NetworkInterfaceType.Loopback && i.SupportsMulticast)
            .SelectMany(i => i.GetIPProperties().UnicastAddresses).Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork).Distinct().Take(MaxInterfaces),
    ];

    /// <summary>Searches from some addresses at the same time. One that cannot send finds nothing.</summary>
    public static async Task<IReadOnlyList<FoundCamera>> FindAsync(IReadOnlyList<IPAddress> from, IPEndPoint to, TimeProvider time, CancellationToken ct)
    {
        var found = await Task.WhenAll(from.Select(a => FindAsync(a, to, time, ct))).ConfigureAwait(false);
        return [.. found.SelectMany(f => f).DistinctBy(f => f.Address).Take(MaxFound).OrderBy(f => f.Address.Host, StringComparer.Ordinal)];
    }

    private static async Task<List<FoundCamera>> FindAsync(IPAddress from, IPEndPoint to, TimeProvider time, CancellationToken ct)
    {
        var found = new List<FoundCamera>();
        using var limit = new CancellationTokenSource(Listen, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(from, 0));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, from.GetAddressBytes());

            // The same question twice, so that a camera answers it once.
            var id = "urn:uuid:" + Guid.NewGuid().ToString("D");
            var question = Encoding.UTF8.GetBytes(Question(id));
            await socket.SendToAsync(question, to, both.Token).ConfigureAwait(false);
            var second = SecondAsync();
            var buffer = new byte[MaxDatagram];
            for (var answers = 0; answers < MaxAnswers && found.Count < MaxFound && !(limit.IsCancellationRequested && socket.Available == 0); answers++)
            {
                try
                {
                    // What has arrived in time is read, also when the time is over by then.
                    var answer = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), limit.IsCancellationRequested ? ct : both.Token).ConfigureAwait(false);
                    found.AddRange(Read(buffer.AsMemory(0, answer.ReceivedBytes), ((IPEndPoint)answer.RemoteEndPoint).Address, id));
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // The time is over.
                }
            }

            await second.ConfigureAwait(false);

            async Task SecondAsync()
            {
                try
                {
                    await Task.Delay(SecondAfter, time, both.Token).ConfigureAwait(false);
                    await socket.SendToAsync(question, to, both.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException)
                {
                    // The first one was sent.
                }
            }
        }
        catch (SocketException)
        {
            // This network is not there any more, or does not take such questions. What was found until then is good.
        }

        ct.ThrowIfCancellationRequested();
        return found;
    }

    private static string Question(string id) =>
        $"""<?xml version="1.0" encoding="utf-8"?><e:Envelope xmlns:e="http://www.w3.org/2003/05/soap-envelope" xmlns:a="http://schemas.xmlsoap.org/ws/2004/08/addressing" xmlns:d="http://schemas.xmlsoap.org/ws/2005/04/discovery" xmlns:dn="http://www.onvif.org/ver10/network/wsdl"><e:Header><a:MessageID>{id}</a:MessageID><a:To>urn:schemas-xmlsoap-org:ws:2005:04:discovery</a:To><a:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</a:Action></e:Header><e:Body><d:Probe><d:Types>dn:NetworkVideoTransmitter</d:Types></d:Probe></e:Body></e:Envelope>""";

    /// <summary>Reads an answer; nothing when it is none to this question.</summary>
    internal static IReadOnlyList<FoundCamera> Read(ReadOnlyMemory<byte> datagram, IPAddress sender, string question)
    {
        XElement answer;
        try
        {
            answer = SafeXml.Parse(datagram);
        }
        catch (CameraException)
        {
            return [];
        }

        return answer.Child("Header").Child("RelatesTo").Text() != question ? []
            : [.. answer.First("ProbeMatches").Children("ProbeMatch").Take(16).Select(m => Camera(m, sender)).OfType<FoundCamera>()];
    }

    private static FoundCamera? Camera(XElement match, IPAddress sender)
    {
        // A camera names all its addresses: the one it answered from first, and of these the encrypted one.
        var host = sender.ToString();
        var address = Words(match.Child("XAddrs"), 2048, 16).Select(a => Uri.TryCreate(a, UriKind.Absolute, out var uri) ? uri : null).OfType<Uri>()
            .Where(u => u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps).OrderBy(u => u.Host == host ? 0 : 1).ThenBy(u => u.Scheme == Uri.UriSchemeHttps ? 0 : 1).FirstOrDefault();
        if (address is null)
        {
            return null;
        }

        var scopes = Words(match.Child("Scopes"), 8192, 64).Where(s => s.StartsWith(Scope, StringComparison.OrdinalIgnoreCase)).Select(s => s[Scope.Length..]).ToList();
        string? Of(string kind) => scopes.Where(s => s.StartsWith(kind + "/", StringComparison.OrdinalIgnoreCase)).Select(s => KnownCameras.Text(Uri.UnescapeDataString(s[(kind.Length + 1)..])))
            .FirstOrDefault(s => s is not null);
        return new FoundCamera(new UriBuilder(address.Scheme, host, address.Port, address.AbsolutePath).Uri, Of("name"), Of("hardware"), Of("location"));
    }

    private static IEnumerable<string> Words(XElement? element, int length, int most) =>
        (element.Text(length) ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(most);
}
