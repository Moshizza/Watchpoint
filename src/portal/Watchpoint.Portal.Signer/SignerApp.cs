using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog;
using Serilog.Events;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Portal.Signer;

/// <summary>Builds the signer (spec LPT §7): one call, over TLS with certificates on both sides.</summary>
internal static partial class SignerApp
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        builder.Configuration.AddKeyPerFile("/run/secrets", optional: true);
        configure?.Invoke(builder);
        var settings = builder.Configuration.GetSection(SignerOptions.Section).Get<SignerOptions>() ?? new SignerOptions();
        Check(settings, builder.Environment);
        var clients = settings.Clients.Select(Convert.FromHexString).ToList();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            var time = kestrel.ApplicationServices.GetRequiredService<TimeProvider>();
            kestrel.ListenAnyIP(settings.Port, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                listen.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = X509Certificate2.CreateFromPemFile(settings.Certificate, settings.CertificateKey),
                    ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    ClientCertificateValidation = (certificate, _, _) => IsClient(certificate, clients, time.GetUtcNow()),
                });
            });
        });
        builder.Services.AddSerilog(log => log
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("Grpc", LogEventLevel.Warning)
            .WriteTo.Console(new Serilog.Formatting.Json.JsonFormatter()));
        builder.Services.Configure<SignerOptions>(builder.Configuration.GetSection(SignerOptions.Section));
        builder.Services.TryAddSingleton<ISigningKeys>(_ => settings.Pkcs11.Library is { Length: > 0 } ? new Pkcs11Keys(settings.Pkcs11) : new KeyFileKeys(settings.KeyFile));
        builder.Services.AddSingleton(_ => new SignatureRecord(settings.SignatureFile));
        builder.Services.AddGrpc(grpc => grpc.MaxReceiveMessageSize = 4 * LicenceDocument.MaxLength);
        var app = builder.Build();

        // Opened now, so that a wrong setting shows at the start and not at the first licence.
        app.Services.GetRequiredService<ISigningKeys>();
        if (app.Services.GetRequiredService<SignatureRecord>().IsNew)
        {
            LogNewFile(app.Logger);
        }

        app.MapGrpcService<SignerService>();
        return app;
    }

    private static void Check(SignerOptions settings, IHostEnvironment environment)
    {
        if (settings.SignatureFile.Length == 0 || settings.Certificate.Length == 0 || settings.CertificateKey.Length == 0 || settings.Clients.Length == 0)
        {
            throw new InvalidOperationException("Signer:SignatureFile, Signer:Certificate, Signer:CertificateKey and Signer:Clients must be set.");
        }

        var (hsm, file) = (settings.Pkcs11.Library is { Length: > 0 }, settings.KeyFile.Path is { Length: > 0 });
        if (hsm == file)
        {
            throw new InvalidOperationException("Set either Signer:Pkcs11:Library or Signer:KeyFile:Path.");
        }

        // Without an environment ASP.NET Core is in production, so a forgotten setting is the strict one.
        if (file && environment.IsProduction())
        {
            throw new InvalidOperationException("A signer in production has its key in an HSM or a hardware token (Signer:Pkcs11); the key file is for tests and for setting up.");
        }
    }

    // The very certificate, not a name or an authority: there is one portal.
    private static bool IsClient(X509Certificate2 certificate, List<byte[]> clients, DateTimeOffset now)
    {
        var fingerprint = certificate.GetCertHash(HashAlgorithmName.SHA256);
        return clients.Any(client => client.AsSpan().SequenceEqual(fingerprint)) && now >= certificate.NotBefore && now <= certificate.NotAfter;
    }

    [LoggerMessage(6053, LogLevel.Warning, "Signer started with a new signature file. After the first start this means that the old one is missing: stop and put it back")]
    private static partial void LogNewFile(Microsoft.Extensions.Logging.ILogger logger);
}
