using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.Integration.Mqtt.Tests;

/// <summary>A broker that asks for TLS under its own CA and for credentials, with settings that passed the API's checks.</summary>
public sealed class MqttBrokerSecurityTests(MosquittoFixture fixture) : IClassFixture<MosquittoFixture>
{
    private JsonObject Settings(int port, string? caPem, string mode = "customCa")
    {
        var tls = new JsonObject { ["mode"] = mode };
        if (caPem is not null)
        {
            tls["customCaCertificate"] = caPem;
        }

        return new JsonObject
        {
            ["host"] = fixture.Host,
            ["port"] = port,
            ["tls"] = tls,
            ["auth"] = new JsonObject { ["username"] = MosquittoFixture.UserName },
            ["mappings"] = MqttSettingsTests.SpecSettings()["mappings"]!.DeepClone(),
        };
    }

    private static async Task<(MqttConnector Connector, TestConnectorContext Context)> CreateAsync(JsonObject settings,
        params (string Field, string Value)[] secrets)
    {
        var context = new TestConnectorContext(MqttSettingsTests.ThroughTheApi(settings), TestTime.CreateProvider());
        context.Secrets = new TestSecretAccessor(secrets.ToDictionary(s => s.Field, s => s.Value));
        var connector = new MqttConnector { TestWindow = TimeSpan.FromMilliseconds(100) };
        (await connector.InitializeAsync(context, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        return (connector, context);
    }

    private static string OtherCa()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=MosquittoTestCA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10));
        return certificate.ExportCertificatePem();
    }

    private static bool Skipped()
    {
        if (DockerAvailability.IsAvailable())
        {
            return false;
        }

        Assert.Skip(DockerAvailability.SkipReason);
        return true;
    }

    [Fact]
    public async Task MQTT_I_007_A_broker_with_user_name_password_and_custom_CA_accepts_the_connection()
    {
        var ct = TestContext.Current.CancellationToken;
        if (Skipped())
        {
            return;
        }

        var (connector, context) = await CreateAsync(Settings(fixture.PasswordPort, fixture.CaCertificate.ExportCertificatePem()),
            ("password", MosquittoFixture.Password));

        var test = await connector.TestAsync(ct);
        test.Success.ShouldBeTrue(test.Message?.Key);
        await connector.StartAsync(ct);
        await Eventually.UntilAsync(() => context.Health.History.Any(h => h.Status == ConnectionStatus.Connected), because: "connected", ct: ct);
        await connector.StopAsync(ct);
    }

    [Theory]
    [InlineData("wrong password", FailureCategory.AuthenticationFailed, "messages.connection.authentication")]
    [InlineData("untrusted CA", FailureCategory.TlsError, "messages.connection.tls")]
    [InlineData("system trust", FailureCategory.TlsError, "messages.connection.tls")]
    [InlineData("other host name", FailureCategory.TlsError, "messages.connection.tls")]
    [InlineData("wrong pin", FailureCategory.TlsError, "messages.connection.tls")]
    public async Task MQTT_I_008_A_refused_connection_says_why(string what, FailureCategory category, string key)
    {
        var ct = TestContext.Current.CancellationToken;
        if (Skipped())
        {
            return;
        }

        var ca = fixture.CaCertificate.ExportCertificatePem();
        var password = MosquittoFixture.Password;
        var settings = Settings(fixture.PasswordPort, ca);
        switch (what)
        {
            case "wrong password":
                password = "test-only-wrong-password";
                break;
            case "untrusted CA":
                settings["tls"]!["customCaCertificate"] = OtherCa();
                break;
            case "system trust":
                settings = Settings(fixture.PasswordPort, null, "system");
                break;
            case "other host name":
                // Another loopback address: the broker answers, its certificate does not name it.
                settings["host"] = "127.0.0.2";
                break;
            default:
                settings = Settings(fixture.PasswordPort, null, "pin");
                settings["tls"]!["pinSha256"] = new string('0', 64);
                break;
        }

        var (connector, _) = await CreateAsync(settings, ("password", password));

        var test = await connector.TestAsync(ct);

        test.Success.ShouldBeFalse();
        test.Failure.ShouldBe(category);
        test.Message!.Key.ShouldBe(key);
        string.Join(' ', test.Message.Args.Values).ShouldNotContain(password);
    }

    [Fact]
    public async Task MQTT_I_009_A_pinned_certificate_and_a_client_certificate_connect()
    {
        var ct = TestContext.Current.CancellationToken;
        if (Skipped())
        {
            return;
        }

        var pinned = Settings(fixture.PasswordPort, null, "pin");
        pinned["tls"]!["pinSha256"] = fixture.ServerPin;
        var (withPin, _) = await CreateAsync(pinned, ("password", MosquittoFixture.Password));
        (await withPin.TestAsync(ct)).Success.ShouldBeTrue();

        var certificate = Settings(fixture.ClientCertificatePort, fixture.CaCertificate.ExportCertificatePem());
        certificate["auth"] = new JsonObject { ["clientCertificate"] = true };
        var (withCertificate, _) = await CreateAsync(certificate,
            ("clientCertificate", fixture.ClientCertificate.ExportCertificatePem()), ("clientKey", fixture.ClientKeyPem));
        (await withCertificate.TestAsync(ct)).Success.ShouldBeTrue();

        var (without, _) = await CreateAsync(certificate);
        (await without.TestAsync(ct)).Failure.ShouldBe(FailureCategory.InvalidSettings);
    }
}
