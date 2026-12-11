using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Time.Testing;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Loading.Packages;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Hosting.Tests.Harness;

/// <summary>A site CA for tests, issuing remote host and server certificates like SEC does (IHO §8).</summary>
internal sealed class TestPki : IDisposable
{
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";

    public TestPki(string name = "Test Site CA")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        Ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
    }

    /// <summary>Gets the CA (with its key).</summary>
    public X509Certificate2 Ca { get; }

    /// <summary>A client certificate for a remote host (CN = host id, client usage).</summary>
    public X509Certificate2 Client(string commonName, DateTimeOffset? notAfter = null, bool clientUsage = true) =>
        Issue(commonName, clientUsage ? ClientAuth : ServerAuth, [], notAfter);

    /// <summary>A server certificate for the link listener.</summary>
    public X509Certificate2 Server(IReadOnlyList<string> dnsNames) => Issue(dnsNames.Count > 0 ? dnsNames[0] : "node", ServerAuth, dnsNames, null);

    /// <summary>A client certificate for a host's own key (as SEC issues it from a CSR: only the public key is used), without the key.</summary>
    public X509Certificate2 ClientFor(ECDsa key, string commonName, DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null)
    {
        var request = Request(new CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256), ClientAuth, []);
        return request.Create(Ca, notBefore ?? DateTimeOffset.UtcNow.AddMinutes(-5), notAfter ?? DateTimeOffset.UtcNow.AddYears(1), Serial());
    }

    /// <summary>A client certificate for the key of a PEM CSR.</summary>
    public X509Certificate2 ClientFromCsr(string csrPem, string commonName)
    {
        var csr = CertificateRequest.LoadSigningRequestPem(csrPem, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.Default);
        var request = Request(new CertificateRequest(new X500DistinguishedName($"CN={commonName}"), csr.PublicKey, HashAlgorithmName.SHA256), ClientAuth, []);
        return request.Create(Ca, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1), Serial());
    }

    public void Dispose() => Ca.Dispose();

    private static byte[] Serial()
    {
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        return serial;
    }

    private CertificateRequest Request(CertificateRequest request, string usage, IReadOnlyList<string> dnsNames)
    {
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Ca, true, false));
        var names = new SubjectAlternativeNameBuilder();
        foreach (var name in dnsNames)
        {
            names.AddDnsName(name);
        }

        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        return request;
    }

    private X509Certificate2 Issue(string commonName, string usage, IReadOnlyList<string> dnsNames, DateTimeOffset? notAfter)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = Request(new CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256), usage, dnsNames);
        using var certificate = request.Create(Ca, DateTimeOffset.UtcNow.AddMinutes(-5), notAfter ?? DateTimeOffset.UtcNow.AddYears(1), Serial());
        using var withKey = certificate.CopyWithPrivateKey(key);
        // Through PKCS#12, so the key is usable by SslStream on every platform.
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }
}

/// <summary>The registry's side of remote host trust, in memory.</summary>
internal sealed class FakeRemoteHostTrust(TestPki pki) : IRemoteHostTrust
{
    public Dictionary<Guid, RemoteHostCredential> Hosts { get; } = [];

    public HashSet<string> Revoked { get; } = new(StringComparer.Ordinal);

    public List<(Guid Host, string Thumbprint)> Authenticated { get; } = [];

    public X509Certificate2 CertificateAuthority => pki.Ca;

    public IReadOnlyList<PackageKey> SitePackageKeys { get; set; } = [];

    public bool AllowDevelopmentPackages { get; set; }

    /// <summary>Pairs a host: returns its client certificate, recorded as its current one.</summary>
    public X509Certificate2 Pair(Guid hostId, bool enabled = true)
    {
        var certificate = pki.Client(hostId.ToString("D"));
        Hosts[hostId] = new RemoteHostCredential(hostId, enabled, Thumbprint(certificate), null);
        return certificate;
    }

    public static string Thumbprint(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);

    public Task<X509Certificate2> IssueServerCertificateAsync(IReadOnlyList<string> dnsNames, TimeSpan validity, CancellationToken ct) =>
        Task.FromResult(pki.Server(["localhost", .. dnsNames]));

    public RemoteHostCredential? Find(Guid hostId) => Hosts.GetValueOrDefault(hostId);

    public bool IsRevoked(string thumbprint) => Revoked.Contains(thumbprint);

    public void OnAuthenticated(Guid hostId, string thumbprint)
    {
        lock (Authenticated)
        {
            Authenticated.Add((hostId, thumbprint));
        }
    }

    /// <summary>Gets the CSRs renewal requests carried.</summary>
    public List<string> Renewals { get; } = [];

    public Task<Result<string>> RenewAsync(Guid hostId, string csrPem, CancellationToken ct)
    {
        lock (Renewals)
        {
            Renewals.Add(csrPem);
        }

        // As the registry: the new certificate becomes current, the old one stays valid until the host first uses the new one.
        using var issued = pki.ClientFromCsr(csrPem, hostId.ToString("D"));
        if (Hosts.TryGetValue(hostId, out var credential))
        {
            Hosts[hostId] = credential with { Thumbprint = Thumbprint(issued), PreviousThumbprint = credential.Thumbprint };
        }

        return Task.FromResult(Result.Success(issued.ExportCertificatePem()));
    }

    /// <summary>A clock far after every certificate's end.</summary>
    public static FakeTimeProvider Later(TimeSpan after) => new(DateTimeOffset.UtcNow + after);
}
