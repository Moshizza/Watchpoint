using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Sdk.Net;
using Xunit;

namespace Watchpoint.Integration.Sdk.Tests;

/// <summary>Where a request goes that somebody else chose (INT §10).</summary>
public sealed class OutboundAddressesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory(DisplayName = "INT_U_063: the machine itself, its links and what is not one machine are refused in every form of writing")]
    [InlineData("127.0.0.1")]
    [InlineData("127.9.9.9")]
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]
    [InlineData("169.254.169.254")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fe80::1%1")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::127.0.0.1")]
    [InlineData("64:ff9b::127.0.0.1")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("2001:0:1:2::3")]
    [InlineData("fd00:ec2::254")]
    public void INT_U_063_refused(string address) => OutboundAddresses.IsAllowed(IPAddress.Parse(address)).ShouldBeFalse();

    [Theory(DisplayName = "INT_U_063: the network of the site and the internet are allowed")]
    [InlineData("10.0.0.5")]
    [InlineData("192.168.1.20")]
    [InlineData("172.16.0.9")]
    [InlineData("93.184.216.34")]
    [InlineData("fd12:3456::1")]
    [InlineData("2606:2800:220:1::1")]
    [InlineData("::ffff:10.0.0.5")]
    public void INT_U_063_allowed(string address) => OutboundAddresses.IsAllowed(IPAddress.Parse(address)).ShouldBeTrue();

    [Theory(DisplayName = "INT_U_063: what is refused besides is refused in every form too")]
    [InlineData("10.0.0.5")]
    [InlineData("::ffff:10.0.0.5")]
    [InlineData("64:ff9b::10.0.0.5")]
    [InlineData("2002:a00:5::1")]
    public void INT_U_063_besides(string address) => OutboundAddresses.IsAllowed(IPAddress.Parse(address), IPAddress.Parse("10.0.0.5").Equals).ShouldBeFalse();

    [Fact(DisplayName = "INT_U_064: a guarded client does not connect to a refused address, by name or number, and the server hears nothing")]
    public async Task INT_U_064_refused()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        foreach (var host in new[] { "127.0.0.1", "localhost", "[::ffff:127.0.0.1]", "2130706433" })
        {
            using var client = Guarded(new Uri($"http://{host}:{port}/"), _ => false);
            var thrown = await Should.ThrowAsync<HttpRequestException>(() => client.GetAsync(new Uri("/", UriKind.Relative), Ct));
            thrown.InnerException.ShouldBeOfType<AddressRefusedException>(host);
        }

        listener.Pending().ShouldBeFalse();
    }

    [Fact(DisplayName = "INT_U_064: it connects to an allowed address, and no longer when that one is refused besides")]
    public async Task INT_U_064_allowed()
    {
        var own = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).First(a => a.AddressFamily == AddressFamily.InterNetwork && OutboundAddresses.IsAllowed(a));
        using var listener = new TcpListener(own, 0);
        listener.Start();
        var address = new Uri($"http://{own}:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var serving = ServeOnceAsync(listener);

        using var client = Guarded(address, _ => false);
        (await client.GetStringAsync(address, Ct)).ShouldBe("hello");
        await serving;

        using var refusing = Guarded(address, e => e.Address.Equals(own) && e.Port == address.Port);
        (await Should.ThrowAsync<HttpRequestException>(() => refusing.GetAsync(address, Ct))).InnerException.ShouldBeOfType<AddressRefusedException>();
    }

    private static HttpClient Guarded(Uri address, Func<IPEndPoint, bool> refused) =>
        SecureHttp.CreateGuardedClient(new HttpClientOptions(address, TimeSpan.FromSeconds(10), AllowHttp: true) { FollowRedirects = false }, refused);

    private static async Task ServeOnceAsync(TcpListener listener)
    {
        using var connection = await listener.AcceptTcpClientAsync(Ct);
        await using var stream = connection.GetStream();
        _ = await stream.ReadAsync(new byte[4096], Ct);
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello"), Ct);
    }
}
