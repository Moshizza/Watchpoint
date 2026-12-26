using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Options;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Contracts;

namespace Watchpoint.Portal.Issuance;

/// <summary><see cref="Signature"/>, or why there is none.</summary>
internal readonly record struct SignerAnswer(string KeyId, byte[]? Signature, StatusCode Reason = StatusCode.OK);

/// <summary>Reads a licence as the product does, with the product's own keys. The signer is not asked which key is right.</summary>
internal sealed record ProductReader(Func<string, Result<LicenceDocument>> Read);

/// <summary>Asks the signer (spec LPT §7), over TLS with certificates that both sides know.</summary>
internal sealed class SignerClient : IDisposable
{
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(15);
    private readonly SignerClientOptions _options;
    private readonly GrpcChannel? _channel;
    private readonly X509Certificate2? _certificate;

    public SignerClient(IOptions<PortalOptions> options)
    {
        _options = options.Value.Signer;
        if (_options.Address is not { Length: > 0 } address)
        {
            return;
        }

        var expected = Convert.FromHexString(_options.ServerFingerprint);
        _certificate = X509Certificate2.CreateFromPemFile(_options.Certificate, _options.CertificateKey);
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = _patience,
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = [_certificate],
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is X509Certificate2 server && server.GetCertHash(HashAlgorithmName.SHA256).AsSpan().SequenceEqual(expected),
            },
        };

        // An HttpClient and not the handler: with the handler the channel refuses for up to two minutes after the signer came back.
        _channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions { DisposeHttpClient = true, HttpClient = new HttpClient(handler) });
    }

    public async Task<SignerAnswer> SignAsync(string payload, CancellationToken ct)
    {
        if (_channel is null)
        {
            return new SignerAnswer(_options.KeyId, null, StatusCode.Unavailable);
        }

        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(_patience);
        try
        {
            var reply = await new LicenceSigner.LicenceSignerClient(_channel).SignAsync(
                new SignRequest { Payload = payload, KeyId = _options.KeyId }, cancellationToken: patience.Token);
            return new SignerAnswer(_options.KeyId, reply.Signature.ToByteArray());
        }
        catch (RpcException e) when (!ct.IsCancellationRequested)
        {
            return new SignerAnswer(_options.KeyId, null, e.StatusCode);
        }
    }

    public void Dispose()
    {
        _channel?.Dispose();
        _certificate?.Dispose();
    }
}
