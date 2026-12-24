using System.Net;
using System.Net.Sockets;
using Shouldly;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.Testing.Tests;

[Trait("layer", "U")]
[Trait("spec", "TST")]
public sealed class TestPortsTests
{
    [Fact]
    public void TST_U_017_Ports_are_free_unique_and_below_those_of_outgoing_connections()
    {
        var ports = Enumerable.Range(0, 200).AsParallel().Select(_ => TestPorts.Free()).ToList();

        ports.Distinct().Count().ShouldBe(ports.Count);
        ports.ShouldAllBe(p => p >= TestPorts.First && p <= TestPorts.Last);
        TestPorts.Last.ShouldBeLessThan(32_768);
        using var listener = new TcpListener(IPAddress.Loopback, ports[0]);
        listener.Start();
    }

    [Fact]
    public void TST_U_018_A_port_in_use_is_passed_over()
    {
        // The ports are handed out in order: the next ones are taken here, one for TCP and one for UDP.
        var last = TestPorts.Free();
        using var tcp = new TcpListener(IPAddress.Loopback, last + 1);
        tcp.Start();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, last + 2));

        TestPorts.Free().ShouldNotBeOneOf(last + 1, last + 2);
    }
}
