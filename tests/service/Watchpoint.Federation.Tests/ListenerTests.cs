using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Pairing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Time;

namespace Watchpoint.Federation.Tests;

/// <summary>The port for other sites, as the internet sees it.</summary>
public sealed class ListenerTests : IAsyncLifetime
{
    private readonly TestSite _site = new("head-office", TimeProvider.System, options: new FederationOptions { Urls = ["https://127.0.0.1:0"] });

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _site.InviteAsync(FederationRole.Central, Ct);

    public ValueTask DisposeAsync() => _site.DisposeAsync();

    [Fact]
    public async Task FED_U_082_TLS_1_2_is_enough_with_forward_secrecy_and_authenticated_encryption_and_nothing_less_is()
    {
        (await AnswersAsync(SslProtocols.Tls13, null)).ShouldBeTrue();
        foreach (var suite in new[] { TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384 })
        {
            // Windows agrees on the suite by itself; the listener looks at what came out.
            (await AnswersAsync(Tls12, OperatingSystem.IsWindows() ? null : suite)).ShouldBeTrue(suite.ToString());
            FederationTls.IsStrong(Tls12, suite).ShouldBeTrue();
        }

        if (!OperatingSystem.IsWindows())
        {
            (await AnswersAsync(Tls12, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA256)).ShouldBeFalse();
        }

        // What Windows may agree on by itself is looked at afterwards.
        foreach (var weak in new[] { TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA384, TlsCipherSuite.TLS_RSA_WITH_AES_256_GCM_SHA384, TlsCipherSuite.TLS_RSA_WITH_AES_128_CBC_SHA })
        {
            FederationTls.IsStrong(Tls12, weak).ShouldBeFalse();
        }

#pragma warning disable SYSLIB0039, CA5397 // That is what is refused.
        FederationTls.IsStrong(SslProtocols.Tls11, TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384).ShouldBeFalse();
#pragma warning restore SYSLIB0039, CA5397
        FederationTls.IsStrong(Tls12, null).ShouldBeFalse();
    }

    [Fact]
    public async Task FED_U_085_One_address_cannot_take_all_connections_and_the_memory_for_addresses_has_an_end()
    {
        List<TcpClient> open = [];
        try
        {
            for (var i = 0; i < FederationListener.MaxConnectionsOfAddress; i++)
            {
                open.Add(await ConnectAsync());
            }

            await Eventually.UntilAsync(() => _site.Listener.OpenConnections == FederationListener.MaxConnectionsOfAddress, ct: Ct);
            (await AnswersAsync(SslProtocols.Tls13, null)).ShouldBeFalse();
            open[0].Dispose();
            await Eventually.UntilAsync(() => AnswersAsync(SslProtocols.Tls13, null), ct: Ct);
        }
        finally
        {
            open.ForEach(c => c.Dispose());
        }

        await Eventually.UntilAsync(() => _site.Listener.OpenConnections == 0, ct: Ct);

        var clock = new TestClock();
        var windows = new AddressWindows(10, clock);
        for (var i = 0; i < AddressWindows.MaxAddresses + 2_000; i++)
        {
            windows.Admit(AddressWindows.NameOf(new IPAddress(0x0A000000 + i)), out _);
        }

        windows.Count.ShouldBeLessThanOrEqualTo(AddressWindows.MaxAddresses + 1);
        windows.Admit("somebody new", out var wait).ShouldBeFalse("who is new shares one count while it is full");
        clock.Advance(wait);
        windows.Admit("somebody new", out _).ShouldBeTrue();
        windows.Count.ShouldBeLessThan(10);
    }

#pragma warning disable CA5398 // The point of the test.
    private const SslProtocols Tls12 = SslProtocols.Tls12;
#pragma warning restore CA5398

    private async Task<TcpClient> ConnectAsync()
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, new Uri(_site.Listener.Addresses[0]).Port, Ct);
        return client;
    }

    /// <summary>Whether a client with this TLS gets an answer.</summary>
    private async Task<bool> AnswersAsync(SslProtocols protocol, TlsCipherSuite? suite)
    {
        var ca = _site.Certificates.GetCaCertificate().RawData;
        try
        {
            using var client = await ConnectAsync();
            await using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "x",
                EnabledSslProtocols = protocol,
#pragma warning disable CA1416 // No test names a suite on Windows.
                CipherSuitesPolicy = suite is { } only ? new CipherSuitesPolicy([only]) : null,
#pragma warning restore CA1416
                RemoteCertificateValidationCallback = (_, server, _, _) => LinkTrust.IsListener((X509Certificate2)server!, ca, DateTimeOffset.UtcNow),
            }, Ct);
            await tls.WriteAsync("GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n"u8.ToArray(), Ct);
            return await tls.ReadAsync(new byte[16], Ct) > 0;
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException)
        {
            return false;
        }
    }
}
