using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Shouldly;
using Watchpoint.IntegrationHost;
using Watchpoint.IntegrationHost.Remote;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>The host program's remote mode (IHO §8–§10): pairing, its data folder, which nodes it trusts, reconnection, service install.</summary>
[Trait("layer", "U")]
[Trait("spec", "IHO")]
public sealed class RemoteHostProgramTests : IDisposable
{
    private readonly TestPki _pki = new();
    private readonly string _data = Directory.CreateTempSubdirectory("wp-remote-host-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Gets the data folder pairing creates.</summary>
    private string Host => Path.Join(_data, "host");

    public void Dispose()
    {
        _pki.Dispose();
        Directory.Delete(_data, recursive: true);
    }

    [Fact]
    public async Task IHO_U_033_Pairing_stops_before_anything_is_sent_when_the_CA_fingerprint_is_refused_or_does_not_match()
    {
        var node = new FakeNode(_pki);

        // A person answers no.
        var (code, output) = await PairAsync(node, input: "no\n");
        code.ShouldBe(HostPairing.NotConfirmed);
        output.ShouldContain(ServerTrust.Display(ServerTrust.Fingerprint(_pki.Ca)));

        // Unattended, with another CA's fingerprint.
        using var other = new TestPki("Another CA");
        (code, output) = await PairAsync(node, fingerprint: ServerTrust.Fingerprint(other.Ca));
        code.ShouldBe(HostPairing.NotConfirmed);
        output.ShouldContain("does not match");

        node.PairRequests.ShouldBe(0);
        new RemoteHostStore(Host).IsPaired.ShouldBeFalse();
    }

    [Fact]
    public async Task IHO_U_033_Pairing_with_a_confirmed_CA_pins_it_and_stores_a_certificate_for_a_key_made_here()
    {
        var node = new FakeNode(_pki);

        // Typed with separators and in lower case.
        var typed = ServerTrust.Display(ServerTrust.Fingerprint(_pki.Ca)).ToLowerInvariant();
        var (code, output) = await PairAsync(node, fingerprint: typed);

        code.ShouldBe(HostPairing.Paired, output);
        node.PairRequests.ShouldBe(1);
        node.Body!.Value.GetProperty("code").GetString().ShouldBe("ABCDE-FGHJK-M");
        node.Body.Value.GetProperty("machine").GetString().ShouldBe(Environment.MachineName);

        // The CA is fetched without a pinned CA, the pair request only with the confirmed one.
        node.HandlerCas.Count.ShouldBe(2);
        node.HandlerCas[0].ShouldBeNull();
        node.HandlerCas[1].ShouldBe(_pki.Ca.RawData);

        var store = new RemoteHostStore(Host);
        var config = store.Load()!;
        config.HostId.ShouldBe(node.HostId.ToString("D"));
        config.Addresses.ShouldBe(["https://node-1:7444", "https://node-2:7444"]);
        using var identity = store.LoadIdentity(config);
        identity.HasPrivateKey.ShouldBeTrue();
        identity.GetNameInfo(X509NameType.SimpleName, false).ShouldBe(config.HostId);
        File.ReadAllText(Path.Join(Host, "host.key")).ShouldNotContain(Convert.ToBase64String(identity.RawData));
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Path.Join(Host, "host.key")).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(Host).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Paired once: a second pairing is refused locally.
        (code, _) = await PairAsync(node, fingerprint: typed);
        code.ShouldBe(HostPairing.Refused);
        node.PairRequests.ShouldBe(1);
    }

    [Fact]
    public async Task IHO_U_033_Pairing_by_a_person_and_answers_that_are_not_for_this_host_are_refused()
    {
        // A person confirms.
        var node = new FakeNode(_pki);
        var (code, output) = await PairAsync(node, input: "yes\n");
        code.ShouldBe(HostPairing.Paired, output);
        Directory.Delete(Host, recursive: true);

        // The node answers with another CA than the confirmed one, or a certificate for another key: nothing is stored.
        using var other = new TestPki("Another CA");
        foreach (var tamper in new Func<JsonElement, object>[]
        {
            body => FakeNode.Answer(Guid.NewGuid(), other.ClientFromCsr(body.GetProperty("csr").GetString()!, Guid.Empty.ToString("D")), other.Ca),
            body => FakeNode.Answer(Guid.NewGuid(), _pki.Client(Guid.Empty.ToString("D")), _pki.Ca),
        })
        {
            (code, output) = await PairAsync(new FakeNode(_pki) { Respond = tamper }, fingerprint: ServerTrust.Fingerprint(_pki.Ca));
            code.ShouldBe(HostPairing.Failed, output);
            new RemoteHostStore(Host).IsPaired.ShouldBeFalse();
        }

        // A refusal shows the node's code.
        (code, output) = await PairAsync(new FakeNode(_pki) { Status = HttpStatusCode.BadRequest }, fingerprint: ServerTrust.Fingerprint(_pki.Ca));
        code.ShouldBe(HostPairing.Refused);
        output.ShouldContain("iho.pairing.code_invalid");
    }

    [Fact]
    public void IHO_U_033_A_node_is_trusted_by_the_OS_or_by_a_site_CA_server_certificate_only()
    {
        var now = DateTimeOffset.UtcNow;
        using var server = _pki.Server(["node-1"]);
        ServerTrust.Accept(server, null, SslPolicyErrors.RemoteCertificateChainErrors, _pki.Ca, now).ShouldBeTrue();
        ServerTrust.Accept(server, null, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch, _pki.Ca, now).ShouldBeTrue();

        // Another host's client certificate, another CA, the CA itself, nothing.
        using var client = _pki.Client(Guid.NewGuid().ToString("D"));
        ServerTrust.Accept(client, null, SslPolicyErrors.RemoteCertificateChainErrors, _pki.Ca, now).ShouldBeFalse();
        using var other = new TestPki("Another CA");
        using var foreign = other.Server(["node-1"]);
        ServerTrust.Accept(foreign, null, SslPolicyErrors.RemoteCertificateChainErrors, _pki.Ca, now).ShouldBeFalse();
        ServerTrust.Accept(_pki.Ca, null, SslPolicyErrors.RemoteCertificateChainErrors, _pki.Ca, now).ShouldBeFalse();
        ServerTrust.Accept(null, null, SslPolicyErrors.RemoteCertificateNotAvailable, _pki.Ca, now).ShouldBeFalse();

        // Expired.
        ServerTrust.Accept(server, null, SslPolicyErrors.RemoteCertificateChainErrors, _pki.Ca, now.AddYears(2)).ShouldBeFalse();

        // What the OS trusts (a customer certificate for the address).
        ServerTrust.Accept(foreign, null, SslPolicyErrors.None, _pki.Ca, now).ShouldBeTrue();
    }

    [Fact]
    public void IHO_U_036_Renewal_is_due_at_two_thirds_of_the_validity_and_a_cut_renewal_is_repaired_at_load()
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = _pki.ClientFor(key, Guid.NewGuid().ToString("D"), start, start.AddDays(300));
        HostCertificates.RenewalDue(certificate, start.AddDays(199)).ShouldBeFalse();
        HostCertificates.RenewalDue(certificate, start.AddDays(200)).ShouldBeTrue();

        var hostId = Guid.NewGuid().ToString("D");
        using var first = _pki.ClientFor(key, hostId);
        var store = new RemoteHostStore(_data);
        var config = new RemoteHostConfig(hostId, ["https://node:7444"], _pki.Ca.ExportCertificatePem(), first.ExportCertificatePem());
        store.Save(config, key);
        var oldKeyFile = File.ReadAllBytes(Path.Join(_data, "host.key"));

        using var nextKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var second = _pki.ClientFor(nextKey, hostId);
        HostCertificates.Problem(second, nextKey, hostId, _pki.Ca, DateTimeOffset.UtcNow).ShouldBeNull();
        HostCertificates.Problem(second, key, hostId, _pki.Ca, DateTimeOffset.UtcNow).ShouldNotBeNull();
        HostCertificates.Problem(second, nextKey, Guid.NewGuid().ToString("D"), _pki.Ca, DateTimeOffset.UtcNow).ShouldNotBeNull();
        var renewed = store.SaveRenewed(config, second.ExportCertificatePem(), nextKey);
        var newKeyFile = File.ReadAllBytes(Path.Join(_data, "host.key"));

        // Cut after the configuration was written, before the key was moved: the next key matches the certificate and wins.
        File.WriteAllBytes(Path.Join(_data, "host.key.next"), newKeyFile);
        File.WriteAllBytes(Path.Join(_data, "host.key"), oldKeyFile);
        using (var identity = store.LoadIdentity(store.Load()!))
        {
            RemoteHostStore.Matches(identity, nextKey).ShouldBeTrue();
        }

        File.Exists(Path.Join(_data, "host.key.next")).ShouldBeFalse();

        // Cut before the configuration was written: the next key does not match and is dropped.
        File.WriteAllBytes(Path.Join(_data, "host.key.next"), oldKeyFile);
        using (var identity = store.LoadIdentity(renewed))
        {
            RemoteHostStore.Matches(identity, nextKey).ShouldBeTrue();
        }

        File.Exists(Path.Join(_data, "host.key.next")).ShouldBeFalse();

        // A key that matches nothing: the host must be paired again.
        File.WriteAllBytes(Path.Join(_data, "host.key"), oldKeyFile);
        Should.Throw<InvalidDataException>(() => store.LoadIdentity(renewed));
    }

    [Fact]
    public void IHO_U_040_Addresses_are_tried_in_order_then_the_host_backs_off_from_1_to_60_seconds()
    {
        var rotation = new AddressRotation(["https://a:7444", "https://b:7444"]);
        List<(string Address, TimeSpan Delay)> attempts = [];
        for (var i = 0; i < 18; i++)
        {
            var address = rotation.Current;
            attempts.Add((address, rotation.Next(LinkEnd.NotConnected)));
        }

        attempts.Select(a => a.Address).Distinct().ShouldBe(["https://a:7444", "https://b:7444"]);
        attempts.Where((_, i) => i % 2 == 0).ShouldAllBe(a => a.Address == "https://a:7444" && a.Delay == TimeSpan.Zero);
        attempts.Where((_, i) => i % 2 == 1).Select(a => a.Delay.TotalSeconds).ShouldBe([1, 2, 4, 8, 16, 32, 60, 60, 60]);

        // A refusal counts like an unreachable address; once welcomed, the pauses start again from 1 s.
        rotation.Next(LinkEnd.Refused).ShouldBe(TimeSpan.Zero);
        rotation.Welcomed();
        rotation.Next(LinkEnd.NotConnected).ShouldBe(TimeSpan.FromSeconds(1));

        // A session that dropped starts again from the first address after 1 s.
        rotation.Next(LinkEnd.Refused);
        rotation.Current.ShouldBe("https://b:7444");
        rotation.Next(LinkEnd.Lost).ShouldBe(TimeSpan.FromSeconds(1));
        rotation.Current.ShouldBe("https://a:7444");
    }

    [Fact]
    public void IHO_U_047_The_systemd_unit_and_Windows_service_are_generated_and_installed_in_order()
    {
        string[] command = ["/opt/watchpoint host/Watchpoint.IntegrationHost"];
        var unit = ServiceInstaller.SystemdUnit(command, "/var/lib/watchpoint-integration-host", "watchpoint-host");
        unit.ShouldContain("ExecStart=\"/opt/watchpoint host/Watchpoint.IntegrationHost\" \"run\" \"--restarted-by-service\" \"--data\" \"/var/lib/watchpoint-integration-host\"\n");
        unit.ShouldContain("User=watchpoint-host\n");
        unit.ShouldContain("Restart=always\n");
        unit.ShouldContain("ProtectSystem=strict\n");
        unit.ShouldContain("ReadWritePaths=\"/var/lib/watchpoint-integration-host\"\n");
        unit.ShouldContain("WantedBy=multi-user.target\n");
        unit.ShouldNotContain("\r");
        ServiceInstaller.SystemdUnit(["/x"], "/data/50%", "u").ShouldContain("\"/data/50%%\"");

        // Not paired: nothing is installed.
        var (installer, runs, files, _) = Installer(exitCodes: _ => 0);
        installer.Install(command, _data, null, linux: true).ShouldBe(HostExitCodes.NotPaired);
        runs.ShouldBeEmpty();

        Pair();
        (installer, runs, files, _) = Installer(exitCodes: run => run.StartsWith("id ", StringComparison.Ordinal) ? 1 : 0);
        installer.Install(command, _data, null, linux: true).ShouldBe(0);
        runs.ShouldBe([
            "id -u watchpoint-host",
            $"useradd --system --no-create-home --home-dir {_data} --shell /usr/sbin/nologin watchpoint-host",
            $"chown -R watchpoint-host {_data}",
            "systemctl daemon-reload",
            "systemctl enable --now watchpoint-integration-host",
        ]);
        files.ShouldBe([(ServiceInstaller.UnitFile, ServiceInstaller.SystemdUnit(command, _data, "watchpoint-host"))]);

        (installer, runs, files, _) = Installer(exitCodes: _ => 0);
        installer.Uninstall(_data, linux: true).ShouldBe(0);
        runs.ShouldBe(["systemctl disable --now watchpoint-integration-host", "systemctl daemon-reload"]);
        files.ShouldBe([(ServiceInstaller.UnitFile, null)]);
        new RemoteHostStore(_data).IsPaired.ShouldBeTrue("uninstalling keeps the pairing");

        // Windows: a virtual account, restart on failure (also when the node restarts it), the data folder restricted.
        (installer, runs, _, _) = Installer(exitCodes: _ => 0);
        installer.Install([@"C:\Program Files\Watchpoint\Watchpoint.IntegrationHost.exe"], @"C:\ProgramData\Watchpoint\IntegrationHost", null, linux: false).ShouldBe(HostExitCodes.NotPaired);
        installer.Install([@"C:\Program Files\Watchpoint\Watchpoint.IntegrationHost.exe"], _data, null, linux: false).ShouldBe(0);
        runs[0].ShouldStartWith("sc.exe create WatchpointIntegrationHost binPath= ");
        runs[0].ShouldContain(@"obj= NT SERVICE\WatchpointIntegrationHost");
        ServiceInstaller.WindowsCommandLine([@"C:\Program Files\Watchpoint\Watchpoint.IntegrationHost.exe"], @"C:\ProgramData\Watchpoint\IntegrationHost")
            .ShouldBe(@"""C:\Program Files\Watchpoint\Watchpoint.IntegrationHost.exe"" run --restarted-by-service --data C:\ProgramData\Watchpoint\IntegrationHost");
        runs.ShouldContain(r => r.StartsWith("sc.exe failure WatchpointIntegrationHost reset= 86400 actions= restart/", StringComparison.Ordinal));
        runs.ShouldContain("sc.exe failureflag WatchpointIntegrationHost 1");
        runs.ShouldContain(r => r.StartsWith($"icacls {_data} /inheritance:r ", StringComparison.Ordinal) && r.Contains(@"NT SERVICE\WatchpointIntegrationHost:(OI)(CI)M", StringComparison.Ordinal));
        runs[^1].ShouldBe("sc.exe start WatchpointIntegrationHost");

        // A failed step stops the install with its exit code shown.
        (installer, runs, _, var output) = Installer(exitCodes: run => run.StartsWith("sc.exe failure ", StringComparison.Ordinal) ? 5 : 0);
        installer.Install(["host.exe"], _data, null, linux: false).ShouldBe(HostExitCodes.ServiceFailed);
        runs[^1].ShouldStartWith("sc.exe failure ");
        output.ToString().ShouldContain("exit code 5");
    }

    [Fact]
    public void IHO_U_047_Remote_commands_are_parsed_and_isolated_arguments_left_alone()
    {
        RemoteCommand.Parse(["--isolated", "--host-id", "x", "--endpoint", "y"]).ShouldBeNull();

        var pair = RemoteCommand.Parse(["pair", "ABCDE-FGHJK-M", "https://watchpoint.example:8443", "--ca-fingerprint", new string('a', 64), "--data", "/tmp/h"])!;
        pair.Error.ShouldBeNull();
        (pair.Verb, pair.Code, pair.Address!.ToString(), pair.DataDirectory).ShouldBe(("pair", "ABCDE-FGHJK-M", "https://watchpoint.example:8443/", "/tmp/h"));

        RemoteCommand.Parse(["pair", "CODE", "http://watchpoint.example"])!.Error.ShouldNotBeNull();
        RemoteCommand.Parse(["pair", "CODE"])!.Error.ShouldNotBeNull();
        RemoteCommand.Parse(["pair", "CODE", "https://w", "--ca-fingerprint", "abc"])!.Error.ShouldNotBeNull();
        RemoteCommand.Parse(["run", "--user", "x"])!.Error.ShouldNotBeNull();
        RemoteCommand.Parse(["service"])!.Error.ShouldNotBeNull();

        RemoteCommand.Parse(["run"])!.DataDirectory.ShouldBe(RemoteHostStore.DefaultDirectory());
        var install = RemoteCommand.Parse(["service", "install", "--user", "svc"])!;
        (install.Verb, install.User, install.Error).ShouldBe(("install", "svc", null));
        RemoteCommand.Parse(["service", "uninstall"])!.Verb.ShouldBe("uninstall");
    }

    private void Pair()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var hostId = Guid.NewGuid().ToString("D");
        using var certificate = _pki.ClientFor(key, hostId);
        new RemoteHostStore(_data).Save(new RemoteHostConfig(hostId, ["https://node:7444"], _pki.Ca.ExportCertificatePem(), certificate.ExportCertificatePem()), key);
    }

    private static (ServiceInstaller Installer, List<string> Runs, List<(string Path, string? Text)> Files, StringWriter Output) Installer(Func<string, int> exitCodes)
    {
        List<string> runs = [];
        List<(string, string?)> files = [];
        var output = new StringWriter();
        var installer = new ServiceInstaller(
            (program, arguments) =>
            {
                var line = string.Join(' ', [program, .. arguments]);
                runs.Add(line);
                return exitCodes(line);
            },
            (path, text) => files.Add((path, text)),
            output);
        return (installer, runs, files, output);
    }

    private async Task<(int Code, string Output)> PairAsync(FakeNode node, string input = "", string? fingerprint = null)
    {
        var output = new StringWriter();
        var pairing = new HostPairing(node.Handler, new StringReader(input), output, TimeProvider.System);
        var code = await pairing.RunAsync(new PairArguments("ABCDE-FGHJK-M", new Uri("https://watchpoint.example:8443"), fingerprint, Host), Ct);
        return (code, output.ToString());
    }

    /// <summary>The node's two pairing endpoints, in memory.</summary>
    private sealed class FakeNode(TestPki pki)
    {
        public Guid HostId { get; } = Guid.CreateVersion7();

        public int PairRequests { get; private set; }

        public JsonElement? Body { get; private set; }

        public List<byte[]?> HandlerCas { get; } = [];

        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        public Func<JsonElement, object>? Respond { get; init; }

        public static object Answer(Guid hostId, X509Certificate2 certificate, X509Certificate2 ca) => new
        {
            hostId = hostId.ToString("D"),
            certificate = certificate.ExportCertificatePem(),
            caCertificate = ca.ExportCertificatePem(),
            addresses = new[] { "https://node-1:7444", "https://node-2:7444" },
        };

        public HttpMessageHandler Handler(X509Certificate2? ca)
        {
            HandlerCas.Add(ca?.RawData);
            return new Endpoints(this);
        }

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/v1/system/ca")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { pem = pki.Ca.ExportCertificatePem(), fingerprintSha256 = ServerTrust.Fingerprint(pki.Ca) }) };
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/v1/hosts/pair")
            {
                PairRequests++;
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Body = body;
                if (Status != HttpStatusCode.OK)
                {
                    return new HttpResponseMessage(Status) { Content = JsonContent.Create(new { code = "iho.pairing.code_invalid", title = "Invalid code" }) };
                }

                var answer = Respond?.Invoke(body)
                    ?? Answer(HostId, pki.ClientFromCsr(body.GetProperty("csr").GetString()!, HostId.ToString("D")), pki.Ca);
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(answer) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private sealed class Endpoints(FakeNode node) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => node.SendAsync(request, cancellationToken);
        }
    }
}
