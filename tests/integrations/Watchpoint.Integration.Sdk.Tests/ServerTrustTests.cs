using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Sdk.Net;
using Xunit;

namespace Watchpoint.Integration.Sdk.Tests;

/// <summary>Which servers <see cref="SecureHttp"/> accepts, asked of a real TLS listener (INT §10).</summary>
public sealed class ServerTrustTests : IDisposable
{
    private const string ForServers = "1.3.6.1.5.5.7.3.1";
    private const string ForClients = "1.3.6.1.5.5.7.3.2";

    /// <summary>One time for all certificates: none may end after the one it was issued under.</summary>
    private static readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    private readonly Issued _root = Issue("CN=Root", null, ca: true);
    private readonly Issued _other = Issue("CN=Other root", null, ca: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task INT_U_057_Own_CA_accepts_a_server_with_its_name_also_through_an_intermediate_and_with_several_roots()
    {
        using var direct = Issue("CN=server", _root);
        (await AskAsync(direct, [], ca: Pem(_root))).ShouldBeNull();
        (await AskAsync(direct, [], ca: Pem(_other) + "\n" + Pem(_root))).ShouldBeNull("the second root of the PEM");

        using var middle = Issue("CN=Intermediate", _root, ca: true);
        using var through = Issue("CN=server", middle);
        (await AskAsync(through, [middle.Certificate], ca: Pem(_root))).ShouldBeNull("the server sent the intermediate");
        (await AskAsync(through, [], ca: Pem(_root))).ShouldBeOfType<AuthenticationException>("nobody has the intermediate");
    }

    [Fact]
    public async Task INT_U_058_Own_CA_refuses_another_name_and_says_what_to_do()
    {
        using var server = Issue("CN=server", _root, name: "other.example");

        var refused = (await AskAsync(server, [], ca: Pem(_root))).ShouldBeOfType<ServerNameException>();
        refused.Host.ShouldBe("127.0.0.1");
        refused.Message.ShouldContain("pin its public key");
        (await AskAsync(server, [])).ShouldBeOfType<ServerNameException>("the same with the trust of the system");
        (await AskAsync(server, [], ca: Pem(_root), host: "localhost")).ShouldBeOfType<ServerNameException>()
            .Host.ShouldBe("localhost", "the host of this request, not of the base address");
    }

    [Fact]
    public async Task INT_U_059_Own_CA_refuses_another_CA_an_old_certificate_and_one_that_is_not_for_servers()
    {
        using var server = Issue("CN=server", _root);
        using var old = Issue("CN=server", _root, until: DateTimeOffset.UtcNow.AddHours(-1));
        using var client = Issue("CN=server", _root, usage: ForClients);

        (await AskAsync(server, [], ca: Pem(_other))).ShouldBeOfType<AuthenticationException>();
        (await AskAsync(old, [], ca: Pem(_root))).ShouldBeOfType<AuthenticationException>();
        (await AskAsync(client, [], ca: Pem(_root))).ShouldBeOfType<AuthenticationException>();
        (await AskAsync(server, [])).ShouldBeOfType<AuthenticationException>("the system does not know this CA");
        Should.Throw<ArgumentException>(() => SecureHttp.Instance.CreateClient(new HttpClientOptions(new Uri("https://a.example/"), TimeSpan.FromSeconds(5), CustomCaPem: "no PEM")));
    }

    [Fact]
    public async Task INT_U_060_A_pin_accepts_its_key_whatever_the_name_and_no_other_key()
    {
        using var server = Issue("CN=server", _other, name: "other.example");
        var pin = SHA256.HashData(server.Certificate.PublicKey.ExportSubjectPublicKeyInfo());

        (await AskAsync(server, [], pin: Convert.ToHexString(pin))).ShouldBeNull();
        (await AskAsync(server, [], pin: "sha256/" + Convert.ToBase64String(pin))).ShouldBeNull();
        (await AskAsync(server, [], pin: Convert.ToHexString(SHA256.HashData(_root.Certificate.PublicKey.ExportSubjectPublicKeyInfo())))).ShouldBeOfType<AuthenticationException>();
        Should.Throw<ArgumentException>(() => SecureHttp.Instance.CreateClient(new HttpClientOptions(new Uri("https://a.example/"), TimeSpan.FromSeconds(5), Convert.ToBase64String(pin[..20]))));
    }

    public void Dispose()
    {
        _root.Dispose();
        _other.Dispose();
    }

    private static string Pem(Issued issued) => issued.Certificate.ExportCertificatePem();

    /// <summary>One request to a TLS listener on 127.0.0.1: why it was refused, or null.</summary>
    private static async Task<Exception?> AskAsync(Issued server, X509Certificate2Collection sent, string? ca = null, string? pin = null, string host = "127.0.0.1")
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var answering = AnswerAsync(listener, SslStreamCertificateContext.Create(server.Certificate, sent, offline: true));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = SecureHttp.Instance.CreateClient(new HttpClientOptions(new Uri($"https://127.0.0.1:{port}/"), TimeSpan.FromSeconds(10), pin, ca));
        Exception? refused = null;
        try
        {
            (await client.GetStringAsync(new Uri($"https://{host}:{port}/"), Ct)).ShouldBe("OK");
        }
        catch (HttpRequestException ex)
        {
            refused = ex.InnerException.ShouldNotBeNull();
        }

        await answering;
        return refused;
    }

    private static async Task AnswerAsync(TcpListener listener, SslStreamCertificateContext certificate)
    {
        using var client = await listener.AcceptTcpClientAsync(Ct);
        await using var stream = new SslStream(client.GetStream());
        try
        {
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = certificate }, Ct);
            if (await stream.ReadAsync(new byte[1024], Ct) > 0)
            {
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray(), Ct);
            }
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException)
        {
            // The client refused the certificate and went away.
        }
    }

    private static Issued Issue(string subject, Issued? issuer, bool ca = false, string? name = null, string usage = ForServers, DateTimeOffset? until = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
        if (!ca)
        {
            var names = new SubjectAlternativeNameBuilder();
            if (name is null)
            {
                names.AddIpAddress(IPAddress.Loopback);
            }
            else
            {
                names.AddDnsName(name);
            }

            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
        }

        var from = _now.AddDays(-2);
        if (issuer is null)
        {
            return new Issued(request.CreateSelfSigned(from, from.AddDays(30)));
        }

        using var certificate = request.Create(issuer.Certificate, from.AddHours(1), until ?? from.AddDays(20), RandomNumberGenerator.GetBytes(8));
        using var withKey = certificate.CopyWithPrivateKey(key);
        return new Issued(X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null));
    }

    private sealed record Issued(X509Certificate2 Certificate) : IDisposable
    {
        public void Dispose() => Certificate.Dispose();
    }
}
