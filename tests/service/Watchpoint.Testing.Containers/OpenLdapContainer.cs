using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Watchpoint.Testing.Containers;

/// <summary>
/// An OpenLDAP server (<see cref="ContainerImages.OpenLdap"/>) for the directory sign-in tests (spec IDN-I-007…IDN-I-012):
/// base <see cref="BaseDn"/>, plain LDAP (StartTLS available) on 389 and LDAPS on 636 with a server certificate issued by a
/// CA made for this container (<see cref="CaCertificatePem"/>, <see cref="ServerPin"/>). Not shared: each test starts its own.
/// </summary>
public sealed class OpenLdapContainer : IAsyncDisposable
{
    /// <summary>The base DN (domain <c>corp.example</c>).</summary>
    public const string BaseDn = "dc=corp,dc=example";

    /// <summary>The administrator DN (the service account of the tests).</summary>
    public const string AdminDn = "cn=admin," + BaseDn;

    /// <summary>The administrator password.</summary>
    public const string AdminPassword = "Ldap-Admin-Secret-1";

    private const string CertificateDirectory = "/container/service/slapd/assets/certs/";
    private const string SeedDirectory = "/container/service/slapd/assets/config/bootstrap/ldif/custom/";

    // RFC 7919 ffdhe2048: the image would otherwise generate DH parameters at start, which takes minutes.
    private const string DhParameters = """
        -----BEGIN DH PARAMETERS-----
        MIIBCAKCAQEA//////////+t+FRYortKmq/cViAnPTzx2LnFg84tNpWp4TZBFGQz
        +8yTnc4kmz75fS/jY2MMddj2gbICrsRhetPfHtXV/WVhJDP1H18GbtCFY2VVPe0a
        87VXE15/V8k1mE8McODmi3fipona8+/och3xWKE2rec1MKzKT0g6eXq8CrGCsyT7
        YdEIqUuyyOP7uWrat2DX9GgdT0Kj3jlN9K5W7edjcrsZCwenyO4KbXCeAvzhzffi
        7MA0BM0oNC9hkXL+nOmFg/+OTxIy7vKBg8P+OxtMb61zO7X8vC7CIAXFjvGDfRaD
        ssbzSibBsu/6iGtCOGEoXJf//////////wIBAg==
        -----END DH PARAMETERS-----

        """;

    private readonly IContainer _container;

    private OpenLdapContainer(IContainer container, string caPem, string pin)
    {
        _container = container;
        CaCertificatePem = caPem;
        ServerPin = pin;
    }

    /// <summary>The host name to connect to; the server certificate names it.</summary>
    public string Host => _container.Hostname;

    /// <summary>The published port of plain LDAP (389).</summary>
    public int LdapPort => _container.GetMappedPublicPort(389);

    /// <summary>The published port of LDAPS (636).</summary>
    public int LdapsPort => _container.GetMappedPublicPort(636);

    /// <summary>The PEM of the CA that issued the server certificate.</summary>
    public string CaCertificatePem { get; }

    /// <summary>The base64 SHA-256 of the server certificate's SubjectPublicKeyInfo.</summary>
    public string ServerPin { get; }

    /// <summary>
    /// Starts the server with <paramref name="seedLdif"/> added at bootstrap (entries under <see cref="BaseDn"/>). Skips the
    /// test when Docker is missing.
    /// </summary>
    /// <param name="seedLdif">The entries to add.</param>
    /// <param name="options">The fixture options; the defaults when <see langword="null"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The started container; the caller disposes it.</returns>
    public static async Task<OpenLdapContainer> StartAsync(string seedLdif, ContainerFixtureOptions? options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(seedLdif);
        DockerAvailability.Ensure(options ?? new ContainerFixtureOptions());

        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Watchpoint test directory CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var now = DateTimeOffset.UtcNow;
        using var ca = caRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));

        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        names.AddIpAddress(IPAddress.IPv6Loopback);
        if (Environment.GetEnvironmentVariable("TESTCONTAINERS_HOST_OVERRIDE") is { Length: > 0 } hostOverride)
        {
            if (IPAddress.TryParse(hostOverride, out var address))
            {
                names.AddIpAddress(address);
            }
            else
            {
                names.AddDnsName(hostOverride);
            }
        }

        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var server = serverRequest.Create(ca, now.AddDays(-1), now.AddDays(30), RandomNumberGenerator.GetBytes(16));
        var pin = Convert.ToBase64String(SHA256.HashData(server.PublicKey.ExportSubjectPublicKeyInfo()));

        var container = new ContainerBuilder(ContainerImages.OpenLdap)
            .WithEnvironment("LDAP_ORGANISATION", "Corp")
            .WithEnvironment("LDAP_DOMAIN", "corp.example")
            .WithEnvironment("LDAP_ADMIN_PASSWORD", AdminPassword)
            .WithEnvironment("LDAP_TLS_CRT_FILENAME", "server.crt")
            .WithEnvironment("LDAP_TLS_KEY_FILENAME", "server.key")
            .WithEnvironment("LDAP_TLS_CA_CRT_FILENAME", "ca.crt")
            .WithEnvironment("LDAP_TLS_DH_PARAM_FILENAME", "dhparam.pem")
            .WithEnvironment("LDAP_TLS_VERIFY_CLIENT", "never")
            .WithResourceMapping(Encoding.ASCII.GetBytes(server.ExportCertificatePem()), CertificateDirectory + "server.crt")
            .WithResourceMapping(Encoding.ASCII.GetBytes(serverKey.ExportPkcs8PrivateKeyPem()), CertificateDirectory + "server.key")
            .WithResourceMapping(Encoding.ASCII.GetBytes(ca.ExportCertificatePem()), CertificateDirectory + "ca.crt")
            .WithResourceMapping(Encoding.ASCII.GetBytes(DhParameters), CertificateDirectory + "dhparam.pem")
            .WithResourceMapping(Encoding.UTF8.GetBytes(seedLdif), SeedDirectory + "50-seed.ldif")
            .WithPortBinding(389, true)
            .WithPortBinding(636, true)

            // slapd sizes its tables from the open file limit; with the "infinity" default of recent engines it hangs.
            .WithCreateParameterModifier(p => (p.HostConfig ??= new Docker.DotNet.Models.HostConfig()).Ulimits =
                [new Docker.DotNet.Models.Ulimit { Name = "nofile", Soft = 1024, Hard = 1024 }])
            .WithCommand("--copy-service")
            .Build();
        var fixture = new OpenLdapContainer(container, ca.ExportCertificatePem(), pin);
        try
        {
            await container.StartAsync(ct).ConfigureAwait(false);
            await fixture.WaitReadyAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await fixture.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return fixture;
    }

    /// <summary>Applies an LDIF change (<c>ldapmodify</c> as the administrator).</summary>
    /// <param name="ldif">The change records.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ModifyAsync(string ldif, CancellationToken ct)
    {
        await _container.CopyAsync(Encoding.UTF8.GetBytes(ldif), "/tmp/change.ldif", ct: ct).ConfigureAwait(false);
        var result = await _container.ExecAsync(["ldapmodify", "-x", "-H", "ldap://localhost", "-D", AdminDn, "-w", AdminPassword, "-f", "/tmp/change.ldif"], ct)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException("ldapmodify failed: " + result.Stderr);
        }
    }

    /// <summary>Stops the server (the directory becomes unreachable).</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public Task StopAsync(CancellationToken ct) => _container.StopAsync(ct);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _container.DisposeAsync();

    private async Task WaitReadyAsync(CancellationToken ct)
    {
        // The image starts slapd once to bootstrap, then again for good: ready when both listeners answer a search.
        var started = TimeProvider.System.GetTimestamp();
        string? last = null;
        while (TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromMinutes(2))
        {
            var plain = await _container.ExecAsync(["ldapsearch", "-x", "-H", "ldap://localhost", "-D", AdminDn, "-w", AdminPassword, "-b", BaseDn, "-s", "base"], ct)
                .ConfigureAwait(false);
            var tls = await _container.ExecAsync(["sh", "-c", $"LDAPTLS_REQCERT=never ldapsearch -x -H ldaps://localhost -D '{AdminDn}' -w '{AdminPassword}' -b '{BaseDn}' -s base"], ct)
                .ConfigureAwait(false);
            if (plain.ExitCode == 0 && tls.ExitCode == 0)
            {
                return;
            }

            last = plain.Stderr + tls.Stderr;
            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, ct).ConfigureAwait(false);
        }

        var logs = await _container.GetLogsAsync(ct: ct).ConfigureAwait(false);
        throw new TimeoutException($"OpenLDAP did not become ready: {last}\n{logs.Stdout}\n{logs.Stderr}");
    }
}
