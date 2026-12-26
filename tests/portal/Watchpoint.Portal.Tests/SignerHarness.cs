using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Contracts;
using Watchpoint.Portal.Issuance;
using Watchpoint.Portal.Signer;

namespace Watchpoint.Portal.Tests;

/// <summary>The signer on a port of this machine, with TLS as in use, and with a key that is made for the test and that no product knows.</summary>
internal sealed class SignerHarness : IAsyncDisposable
{
    public const string KeyId = "lic-test-run";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("wp-signer-");
    private WebApplication? _app;
    private int _port;

    public (byte[] PublicKey, byte[] PrivateKey) Key { get; } = Signatures.NewKeyPair();

    public string SignatureFile => Path.Combine(_folder.FullName, "signatures.jsonl");

    /// <summary>The settings with which a portal finds this signer.</summary>
    public Dictionary<string, string?> Portal => new()
    {
        ["Portal:Signer:Address"] = $"https://127.0.0.1:{_port}",
        ["Portal:Signer:ServerFingerprint"] = Fingerprint("signer"),
        ["Portal:Signer:Certificate"] = Pem("portal", "crt"),
        ["Portal:Signer:CertificateKey"] = Pem("portal", "key"),
        ["Portal:Signer:KeyId"] = KeyId,
    };

    /// <summary>The product's reader, with the key of this test in the place of the product's keys.</summary>
    public ProductReader Product => new(document => LicenceDocument.Parse(document, new TrustedKeys([new EmbeddedKey(KeyId, Key.PublicKey, null, null)])));

    public static async Task<SignerHarness> StartAsync(TimeProvider? time = null, Dictionary<string, string?>? settings = null)
    {
        var harness = new SignerHarness();
        harness.WriteCertificate("signer");
        harness.WriteCertificate("portal");
        harness.WriteCertificate("stranger");
        await harness.StartAgainAsync(time, settings);
        return harness;
    }

    public async Task StartAgainAsync(TimeProvider? time = null, Dictionary<string, string?>? settings = null)
    {
        _app = SignerApp.Build(["--environment=Development"], builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Signer:Port"] = _port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Signer:Certificate"] = Pem("signer", "crt"),
                ["Signer:CertificateKey"] = Pem("signer", "key"),
                ["Signer:Clients:0"] = Fingerprint("portal"),
                ["Signer:SignatureFile"] = SignatureFile,
                ["Signer:KeyFile:Path"] = "not used",
            });
            builder.Configuration.AddInMemoryCollection(settings ?? []);
            builder.Services.AddSingleton(time ?? TimeProvider.System);
            builder.Services.AddSingleton<ISigningKeys>(new MemoryKeys(Key.PrivateKey));
        });
        await _app.StartAsync(PortalHarness.Ct);
        _port = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().Replace("[::]", "127.0.0.1", StringComparison.Ordinal)).Port;
    }

    public async Task StopAsync()
    {
        await _app!.DisposeAsync();
        _app = null;
    }

    /// <summary>Asks as somebody with one of the certificates, or with none.</summary>
    public async Task<byte[]> SignAsync(string payload, string keyId = KeyId, string? certificate = "portal")
    {
        using var own = certificate is null ? null : X509Certificate2.CreateFromPemFile(Pem(certificate, "crt"), Pem(certificate, "key"));
        using var handler = new SocketsHttpHandler { UseProxy = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, server, _, _) => server!.GetCertHashString(HashAlgorithmName.SHA256) == Fingerprint("signer");
        handler.SslOptions.ClientCertificates = own is null ? null : [own];
        using var channel = GrpcChannel.ForAddress($"https://127.0.0.1:{_port}", new GrpcChannelOptions { HttpHandler = handler });
        return (await new LicenceSigner.LicenceSignerClient(channel).SignAsync(new SignRequest { Payload = payload, KeyId = keyId }, cancellationToken: PortalHarness.Ct)).Signature.ToByteArray();
    }

    public string Pem(string name, string kind) => Path.Combine(_folder.FullName, $"{name}.{kind}");

    public string Fingerprint(string name)
    {
        using var certificate = X509CertificateLoader.LoadCertificateFromFile(Pem(name, "crt"));
        return certificate.GetCertHashString(HashAlgorithmName.SHA256);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        _folder.Delete(recursive: true);
    }

    private void WriteCertificate(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = TimeProvider.System.GetUtcNow();
        using var certificate = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256).CreateSelfSigned(now.AddDays(-1), now.AddDays(400));
        File.WriteAllText(Pem(name, "crt"), certificate.ExportCertificatePem());
        File.WriteAllText(Pem(name, "key"), key.ExportPkcs8PrivateKeyPem());
    }

    private sealed class MemoryKeys(byte[] key) : ISigningKeys
    {
        public byte[]? Sign(string keyId, byte[] data) => keyId == KeyId ? Signatures.Sign(data, key) : null;

        public void Dispose()
        {
        }
    }
}
