using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Formatter;

namespace Watchpoint.Integration.Mqtt;

public sealed record MqttSettings
{
    public required string Host { get; init; }
    public int Port { get; init; } = 1883;
    public string ProtocolVersion { get; init; } = "5.0";
    public bool AllowPlain { get; init; }
    public MqttTlsSettings Tls { get; init; } = new();
    public string? ClientId { get; init; }
    public bool CleanSession { get; init; }
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(30);
    public MqttAuthSettings Auth { get; init; } = new();
    public MqttAvailabilitySettings? Availability { get; init; }
    public int MaxMessagesPerSecond { get; init; } = 5000;
    public TimeSpan? StaleAfter { get; init; }
    public TimeSpan? DeviceOfflineAfter { get; init; }
    public int MaxDevices { get; init; } = 10000;
    public int MaxPacketBytes { get; init; } = 1024 * 1024;
    public int MaxQueuedMessages { get; init; } = 20_000;
}

public sealed record MqttTlsSettings
{
    public bool Enabled { get; init; }
    public string Mode { get; init; } = "system";
    public string? CustomCaCertificate { get; init; }
    public string? PinnedCertificateThumbprint { get; init; }
}

public sealed record MqttAuthSettings
{
    public string? Username { get; init; }
    public bool ClientCertificate { get; init; }
}

public sealed record MqttAvailabilitySettings
{
    public required string Topic { get; init; }
    public required string OnlinePayload { get; init; }
    public required string OfflinePayload { get; init; }
}

public sealed class MqttSession
{
    /// <summary>How long an MQTT 5 broker keeps a persistent session of a connection that is away (a day).</summary>
    internal const uint SessionExpirySeconds = 86_400;

    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    private readonly IMqttClient _client;

    public IMqttClient Client => _client;

    public MqttSession(IMqttClient? customClient = null)
    {
        _client = customClient ?? new MqttFactory().CreateMqttClient();
    }

    public static MqttClientOptions BuildClientOptions(
        MqttSettings settings,
        string clientId,
        string? password = null,
        X509Certificate2? clientCert = null,
        string? clientKey = null)
    {
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(settings.Host, settings.Port)
            .WithClientId(clientId)
            .WithCleanSession(settings.CleanSession);

        if (settings.ProtocolVersion == "3.1.1")
        {
            builder.WithProtocolVersion(MqttProtocolVersion.V311);
        }
        else if (settings.ProtocolVersion == "3.1")
        {
            builder.WithProtocolVersion(MqttProtocolVersion.V310);
        }
        else
        {
            builder.WithProtocolVersion(MqttProtocolVersion.V500);
            // Told to the broker (MQTT 5 only): it does not send what is larger.
            builder.WithMaximumPacketSize((uint)settings.MaxPacketBytes);
        }

        builder.WithKeepAlivePeriod(settings.KeepAlive);

        // MQTT 5 ends a session with the link unless it is given a time to live.
        if (!settings.CleanSession && settings.ProtocolVersion == "5.0")
        {
            builder.WithSessionExpiryInterval(SessionExpirySeconds);
        }

        if (!string.IsNullOrEmpty(settings.Auth.Username))
        {
            builder.WithCredentials(settings.Auth.Username, password);
        }

        if (settings.Tls.Enabled)
        {
            builder.WithTlsOptions(tls =>
            {
                tls.UseTls();

                if (settings.Tls.Mode == "pin")
                {
                    var pin = Convert.FromHexString(settings.Tls.PinnedCertificateThumbprint!);
                    tls.WithCertificateValidationHandler(args => IsPinned(args.Certificate, pin));
                }
                else if (settings.Tls.Mode == "customCa")
                {
                    var roots = new X509Certificate2Collection();
                    roots.ImportFromPem(settings.Tls.CustomCaCertificate);
                    tls.WithCertificateValidationHandler(args => IsIssuedBy(args.Certificate, args.Chain, args.SslPolicyErrors, roots));
                }

                if (clientCert != null)
                {
                    tls.WithClientCertificates([clientCert]);
                }
            });
        }

        return builder.Build();
    }

    private static bool IsPinned(X509Certificate? certificate, byte[] pin) =>
        certificate is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(certificate.GetRawCertData()), pin);

    /// <summary>A certificate for this host name, issued under one of <paramref name="roots"/> and no other.</summary>
    private static bool IsIssuedBy(X509Certificate? certificate, X509Chain? sent, SslPolicyErrors errors, X509Certificate2Collection roots)
    {
        if (certificate is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
        foreach (var element in sent?.ChainElements ?? Enumerable.Empty<X509ChainElement>())
        {
            chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }

        using var server = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return chain.Build(server);
    }
}
