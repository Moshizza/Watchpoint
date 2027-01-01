using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace Watchpoint.Integration.Cameras.Tests.Support;

/// <summary>Answers a search for cameras (WS-Discovery) with what the test says, for its own address or for the whole network.</summary>
internal sealed class DiscoveryTestResponder : IAsyncDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<string> _questions = new();
    private readonly Func<string, IEnumerable<byte[]>> _answers;
    private readonly Task _running;
    private int _answered;

    /// <param name="answers">The datagrams that answer a question, by its id.</param>
    /// <param name="group">The group to listen to, on <paramref name="on"/>; without it only this address is listened to.</param>
    /// <param name="on">The address of this machine.</param>
    public DiscoveryTestResponder(Func<string, IEnumerable<byte[]>> answers, IPEndPoint? group = null, IPAddress? on = null)
    {
        _answers = answers;
        if (group is null)
        {
            _socket.Bind(new IPEndPoint(on ?? IPAddress.Loopback, 0));
        }
        else
        {
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _socket.Bind(new IPEndPoint(IPAddress.Any, group.Port));
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(group.Address, on!));
        }

        _running = RunAsync();
    }

    public IPEndPoint EndPoint => (IPEndPoint)_socket.LocalEndPoint!;

    public IReadOnlyList<string> Questions => [.. _questions];

    /// <summary>Gets how many questions are answered: their answers have arrived.</summary>
    public int Answered => Volatile.Read(ref _answered);

    /// <summary>An answer with one camera.</summary>
    public static byte[] Match(string question, string addresses, string scopes = "") => Encoding.UTF8.GetBytes(
        $"""<?xml version="1.0"?><s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:a="http://schemas.xmlsoap.org/ws/2004/08/addressing" xmlns:d="http://schemas.xmlsoap.org/ws/2005/04/discovery"><s:Header><a:RelatesTo>{question}</a:RelatesTo></s:Header><s:Body><d:ProbeMatches><d:ProbeMatch><a:EndpointReference><a:Address>urn:uuid:1</a:Address></a:EndpointReference><d:Types>dn:NetworkVideoTransmitter</d:Types><d:Scopes>{scopes}</d:Scopes><d:XAddrs>{addresses}</d:XAddrs></d:ProbeMatch></d:ProbeMatches></s:Body></s:Envelope>""");

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _running;
        _socket.Dispose();
        _stop.Dispose();
    }

    private async Task RunAsync()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var received = await _socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                var question = Encoding.UTF8.GetString(buffer, 0, received.ReceivedBytes);
                _questions.Enqueue(question);
                var id = XDocument.Parse(question).Descendants().Single(e => e.Name.LocalName == "MessageID").Value;
                foreach (var answer in _answers(id))
                {
                    await _socket.SendToAsync(answer, received.RemoteEndPoint, _stop.Token);
                }

                Interlocked.Increment(ref _answered);
            }
        }
        catch (OperationCanceledException)
        {
            // The end of the test.
        }
    }
}
