using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;

namespace Watchpoint.Ctl;

/// <summary>
/// The new node's side of a join (spec CLU §4.5): a node without a site of its own proves a token to a node of the cluster, gets everything encrypted for it,
/// keeps it aside, tries the database and an event log server with it, and only then puts it in its place.
/// </summary>
internal sealed class NodeJoin
{
    private const int MaxAnswerBytes = 1024 * 1024;
    private static readonly TimeSpan _requestTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _connectTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions _json = JsonSerializerOptions.Web;

    private readonly JoinOptions _options;
    private readonly CtlConsole _console;
    private readonly IConfigurationRoot _configuration;
    private readonly NodeSettings _settings;
    private readonly NodePaths _paths;
    private readonly string _data;
    private readonly PendingJoin _pending;
    private readonly string _natsStore;

    public NodeJoin(JoinOptions options, CtlConsole console)
    {
        (_options, _console) = (options, console);
        var configPath = Path.GetFullPath(options.ConfigPath ?? Path.Combine(NodePaths.Resolve().Data, "watchpoint.json"));
        try
        {
            _configuration = new ConfigurationBuilder().AddJsonFile(configPath, optional: options.ConfigPath is null).AddEnvironmentVariables("WATCHPOINT__").Build();
        }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
        {
            throw new CtlException("The settings cannot be read: " + ex.Message);
        }

        _settings = NodeSettings.Bind(_configuration);
        _paths = NodePaths.Resolve(_settings.Paths);
        _data = Path.GetFullPath(_paths.Data);
        _natsStore = string.IsNullOrWhiteSpace(_settings.Nats.StorePath) ? Path.Combine(_data, "nats") : _settings.Nats.StorePath;
        _pending = new PendingJoin(_data, _natsStore, configPath);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var folder = new DataFolderLock(_data);
        JoinPlan plan;
        if (_options.Address is { } address)
        {
            RefuseSiteOfItsOwn();
            if (JoinedNodeSecrets.CanWrite(Secrets(_settings.Node.Id)) is { IsSuccess: false } cannot)
            {
                throw new CtlException($"This node cannot keep the secrets of a cluster (Secrets:MasterKeyProvider): {Reason(cannot.Error)}. The token was not used.");
            }

            var token = ReadToken();
            TakeFolder(folder);
            RefuseSiteOfItsOwn(); // The service may have been started meanwhile.
            plan = await RequestAsync(address, token, ct).ConfigureAwait(false);
        }
        else
        {
            plan = PlanToContinue();
            TakeFolder(folder);
            plan = PlanToContinue(); // Another wpctl may have finished it meanwhile.
        }

        if (!Directory.Exists(Path.Combine(_data, "secrets")))
        {
            await TryDatabaseAsync(plan, ct).ConfigureAwait(false);
            await TryRoutesAsync(plan, ct).ConfigureAwait(false);
        }

        _pending.Finish(plan);
        Say("This node is a member of the cluster now. Start the service: the node appears in the cluster after its first heartbeat.");
    }

    private JoinPlan PlanToContinue() => _pending.Read() ?? throw new CtlException("There is no join to continue. Begin one: wpctl cluster join <address>.");

    /// <summary>No service and no other <c>wpctl</c> may run on the folder while this writes into it (spec HST §4).</summary>
    private void TakeFolder(DataFolderLock folder)
    {
        _paths.EnsureData();
        var isNew = !File.Exists(folder.FilePath);
        if (!folder.TryTake())
        {
            throw new CtlException($"The Watchpoint service, or another wpctl, runs on the data folder {_data}. Nothing was changed. Stop the service, then try again.");
        }

        if (isNew)
        {
            PendingJoin.GiveToOwnerOf(_data, folder.FilePath); // The service must be able to open it.
        }

        if (!folder.IsProven)
        {
            _console.Error.WriteLine($"The data folder {_data} may not be protected against a second service: put it on a local disk of this computer.");
        }
    }

    private void Say(string text) => _console.Out.WriteLine(text);

    /// <summary>A node with a site has secrets, a log and settings that would be lost. It is never merged.</summary>
    private void RefuseSiteOfItsOwn()
    {
        if (_pending.Read() is not null && Directory.Exists(Path.Combine(_data, "secrets")))
        {
            throw new CtlException("A join was cut off while it was put in place. Finish it: wpctl cluster join --continue.");
        }

        if (_settings.Site.Id != Guid.Empty || Directory.Exists(Path.Combine(_data, "secrets")) || Directory.Exists(Path.Combine(_data, "certs"))
            || Directory.Exists(Path.Combine(_natsStore, "store")))
        {
            throw new CtlException($"This node has a site of its own ({_data}): it would lose it. Only a node that was never started can join; use an empty data folder.");
        }
    }

    private JoinToken ReadToken()
    {
        string? text;
        try
        {
            text = _options.TokenFile is { } file ? File.ReadAllText(file) : _console.AskSecret("Join token: ");
        }
        catch (FileNotFoundException)
        {
            throw new CtlException("The token file does not exist.");
        }

        return JoinToken.Parse(text).TryGetValue(out var token, out _)
            ? token
            : throw new CtlException("This is no join token. A token has three parts with a dot between them; copy it as a whole.");
    }

    private async Task<JoinPlan> RequestAsync(Uri address, JoinToken token, CancellationToken ct)
    {
        // The id is the same at the next try: a node that was let in once is let in again, and not known twice.
        var nodeId = _settings.Node.Id != Guid.Empty ? _settings.Node.Id : _pending.Read()?.NodeId ?? Guid.CreateVersion7();
        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var nodeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var agreement = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var (names, addresses) = OwnAddresses();
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new JoinRequest(nodeId, _settings.Node.Name, Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0", _settings.Node.Roles, names, addresses,
                Csr(serverKey, _settings.Node.Name), Csr(nodeKey, nodeId.ToString("D")), agreement.ExportSubjectPublicKeyInfo(), _options.WithoutWitness),
            _json);
        Say($"Asking {address.Host} to let {_settings.Node.Name} in.");
        using var shown = new ShownCertificate();
        var wrapped = await PostAsync(address, new JoinBody(token.Id, payload, JoinCrypto.Prove(token, payload)), shown, ct).ConfigureAwait(false);
        byte[] plain;
        try
        {
            plain = JoinCrypto.Unwrap(wrapped, agreement, token, payload);
        }
        catch (CryptographicException)
        {
            throw new CtlException("The answer is not of the cluster this token belongs to. Nothing was changed.");
        }

        JoinBundle? bundle = null;
        try
        {
            bundle = JsonSerializer.Deserialize<JoinBundle>(plain, _json)!;
            using var ca = X509Certificate2.CreateFromPem(bundle.CaCertificate);
            if (ca.GetCertHashString(HashAlgorithmName.SHA256) != token.CaFingerprint || !shown.IsTrusted(address, ca))
            {
                throw new CtlException("The server that answered shows a certificate that is not of this cluster. Nothing was changed. Somebody may stand between; "
                    + "a server certificate of your own must be valid for the address you typed.");
            }

            // The first server is reached by the address that was typed, also when its own name means nothing here.
            var typed = bundle.Routes.Count > 0 && Uri.TryCreate(bundle.Routes[0], UriKind.Absolute, out var first)
                ? [string.Create(CultureInfo.InvariantCulture, $"nats-route://{address.Host}:{first.Port}")]
                : Array.Empty<string>();
            var plan = new JoinPlan(nodeId, bundle.SiteId, bundle.Settings, [.. typed.Concat(bundle.Routes).Distinct(StringComparer.OrdinalIgnoreCase)], bundle.Peers);
            _pending.Create();
            var written = JoinedNodeSecrets.Write(Secrets(nodeId), bundle.Secrets, new JoinedNodeCertificates(bundle.CaCertificate, bundle.ServerCertificate, serverKey, bundle.NodeCertificate, nodeKey),
                NullLoggerFactory.Instance);
            if (!written.IsSuccess)
            {
                _pending.Discard();
                throw new CtlException("The secrets of the cluster cannot be kept on this node: " + Reason(written.Error)
                    + ". The token is used up: make a new one.");
            }

            _pending.Write(plan);
            return plan;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(bundle?.Secrets);
        }
    }

    private static async Task<WrappedJoinBundle> PostAsync(Uri address, JoinBody body, ShownCertificate shown, CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = _connectTimeout,
            SslOptions = new SslClientAuthenticationOptions
            {
                // The CA is not known before the answer: the token knows only its hash, and a server does not send its CA. So the certificate is remembered and
                // checked with the answer, before anything is written. Until then nothing secret was sent, and only a holder of the token can make the answer.
                RemoteCertificateValidationCallback = (_, certificate, _, errors) => shown.Remember(certificate, errors),
            },
        };
        using var http = new HttpClient(handler) { Timeout = _requestTimeout, MaxResponseContentBufferSize = MaxAnswerBytes };
        try
        {
            using var answer = await http.PostAsJsonAsync(new Uri(address, "/api/v1/cluster/join"), body, _json, ct).ConfigureAwait(false);
            if (answer.IsSuccessStatusCode)
            {
                return await answer.Content.ReadFromJsonAsync<WrappedJoinBundle>(_json, ct).ConfigureAwait(false) ?? throw new CtlException("The answer is empty.");
            }

            throw Refused(answer.StatusCode, await answer.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new CtlException($"{address} does not answer as a node of a cluster: {ex.InnerException?.Message ?? ex.Message}", ExitCodes.Temporary);
        }
    }

    internal static CtlException Refused(HttpStatusCode status, string body)
    {
        string? code = null;
        try
        {
            using var problem = JsonDocument.Parse(body);
            code = problem.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
        }
        catch (JsonException)
        {
            // Not a node.
        }

        return code switch
        {
            "cluster.join.token_invalid" => new("The token is not valid: it is unknown, used or older than 15 minutes. Make a new one."),
            "cluster.join.no_witness" => new("With this node the cluster has two nodes and no witness. The second one takes over the work when the first one fails or is stopped, but only the first keeps the event log: "
                + "while the first is away, both stop. A third node or a witness removes that. To accept it until then: --without-witness. The token is still good."),
            "cluster.join.node_exists" => new("The cluster has a node with this name or id. Change Node:Name in the settings; the token is still good."),
            "cluster.version.incompatible" => new("The cluster runs another version of Watchpoint. Nodes work together with the same or a neighbouring minor version, such as 1.2 and 1.3. Install the version of the cluster here; the token is still good."),
            "cluster.join.rate_limited" => new("Too many tries from this address. Wait a minute.", ExitCodes.Temporary),
            "cluster.no_quorum" => new("The cluster has no majority at the moment. Try again when it has.", ExitCodes.Temporary),
            "cluster.disabled" => new("That node is not in a cluster: set Cluster:Enabled there and start it again."),
            "cluster.join.log_alone" => new("The event log of that node is not ready for a cluster yet; its health says why."),
            "cluster.join.not_licensed" => new("A node of the cluster has no licence and its time without one is over: until that is solved no other node can join. Its health says which node it is."),
            "api.node.not_ready" => new("That node is still starting. Try again in a minute.", ExitCodes.Temporary),
            "api.request.invalid" or "common.validation.failed" => new("That node cannot read the request. It may run another version of Watchpoint: install the version of the cluster here."),
            _ => new($"That node did not let this one in, for a reason this program does not know ({code ?? "HTTP " + ((int)status).ToString(CultureInfo.InvariantCulture)}). The log of that node says more."),
        };
    }

    /// <summary>With the settings and the password the node will have.</summary>
    private async Task TryDatabaseAsync(JoinPlan plan, CancellationToken ct)
    {
        Say("Trying the database.");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(plan.Settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build();
        await using var services = new ServiceCollection().AddLogging()
            .AddWatchpointStorage(configuration, isDevelopment: false).AddPostgresStorage()
            .AddWatchpointSecrets(_configuration, o => (o.DataDirectory, o.NodeId) = (_pending.Folder, plan.NodeId.ToString("D")))
            .BuildServiceProvider();
        try
        {
            var stores = services.GetRequiredService<IStoreConnectionFactory>();
            var probe = await stores.GetProvider(StoreKind.Configuration).ProbeAsync(stores.GetDatabase(StoreKind.Configuration), ct).ConfigureAwait(false);
            if (!probe.IsSuccess)
            {
                throw Later("the database", Reason(probe.Error));
            }
        }
        catch (StorageStartupException ex)
        {
            throw Later("the database", ex.Message);
        }
    }

    /// <summary>One event log server must take the node; the others are named when they do not answer.</summary>
    private async Task TryRoutesAsync(JoinPlan plan, CancellationToken ct)
    {
        Say("Trying the event log servers of the cluster.");
        using var bootstrap = new ServiceCollection().AddLogging()
            .AddWatchpointSecrets(_configuration, o => (o.DataDirectory, o.NodeId) = (_pending.Folder, plan.NodeId.ToString("D")))
            .BuildServiceProvider();
        var link = bootstrap.GetRequiredService<ISiteCertificateService>().GetNodeLink();
        using var pem = X509Certificate2.CreateFromPem(link.Certificate, link.Key);
        using var own = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        var known = plan.Peers.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var problems = await Task.WhenAll(plan.Routes.Select(r => TryRouteAsync(new Uri(r), own, known, ct))).ConfigureAwait(false);
        if (problems.All(p => p is not null))
        {
            throw Later("an event log server", string.Join("; ", problems));
        }

        foreach (var problem in problems.OfType<string>())
        {
            Say("Not reached now, tried again by the node: " + problem);
        }
    }

    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private static async Task<string?> TryRouteAsync(Uri route, X509Certificate2 own, HashSet<string> known, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var problem = "no answer";
        while (true)
        {
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(route.IdnHost, route.Port, limit.Token).ConfigureAwait(false);
                await using var tls = new SslStream(tcp.GetStream(), false,
                    (_, certificate, _, _) => certificate is X509Certificate2 c && known.Contains(Convert.ToHexStringLower(SHA256.HashData(c.PublicKey.ExportSubjectPublicKeyInfo()))));
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = route.IdnHost, ClientCertificates = [own] }, limit.Token).ConfigureAwait(false);

                // A server that does not know this node ends the connection here instead of saying who it is.
                var greeting = new byte[5];
                await tls.ReadExactlyAsync(greeting, limit.Token).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException)
            {
                // The nodes of the cluster hear of the new one a moment after the answer.
                problem = ex.Message;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return $"{route.Host}:{route.Port}: {problem}";
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return $"{route.Host}:{route.Port}: {problem}";
            }
        }
    }

    private static CtlException Later(string what, string? why) => new(
        $"This node was let in, but it does not reach {what}: {why}. Nothing is in its place yet. Open the way (firewall, name, address), then: wpctl cluster join --continue", ExitCodes.Temporary);

    /// <summary>What went wrong in words: whoever reads it sees no list of codes.</summary>
    internal static string Reason(Error error) => error.Code.Value switch
    {
        _ when error.Args.TryGetValue("reason", out var reason) => Convert.ToString(reason, CultureInfo.InvariantCulture)!,
        StorageErrors.UnavailableCode => "it does not answer, or it refuses the name or the password" + (error.DeveloperDetail is { Length: > 0 } detail ? $" ({detail})" : string.Empty),
        StorageErrors.UnsupportedVersionCode => $"its version {error.Args["actual"]} is too old, {error.Args["minimum"]} is the oldest that works",
        SecretsErrors.IntegrityFailedCode => "what the cluster sent cannot be read",
        var code => $"a reason this program has no words for ({code})",
    };

    private SecretsOptions Secrets(Guid nodeId) => new()
    {
        DataDirectory = _pending.Folder,
        NodeId = nodeId.ToString("D"),
        MasterKeyProvider = _configuration["Secrets:MasterKeyProvider"],
    };

    private static string Csr(ECDsa key, string name) =>
        new CertificateRequest(new X500DistinguishedName("CN=" + name.Replace(",", " ", StringComparison.Ordinal)), key, HashAlgorithmName.SHA256).CreateSigningRequestPem();

    /// <summary>The names and addresses the others and the browsers reach this node by, for its certificates (SEC §7).</summary>
    private (List<string> Names, List<string> Addresses) OwnAddresses()
    {
        var names = new List<string> { Dns.GetHostName(), "localhost" };
        var addresses = new List<IPAddress> { IPAddress.Loopback, IPAddress.IPv6Loopback };
        try
        {
            addresses.AddRange(NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).Where(a => !IPAddress.IsLoopback(a) && !a.IsIPv6LinkLocal));
        }
        catch (Exception ex) when (ex is NetworkInformationException or ArgumentException)
        {
            // What --address says.
        }

        foreach (var more in _options.Addresses)
        {
            if (IPAddress.TryParse(more, out var ip))
            {
                addresses.Insert(0, ip);
            }
            else
            {
                names.Insert(0, more);
            }
        }

        // The cluster takes 16 of each at most.
        return ([.. names.Where(n => Uri.CheckHostName(n) == UriHostNameType.Dns).Distinct(StringComparer.OrdinalIgnoreCase).Take(16)], [.. addresses.Distinct().Take(16).Select(a => a.ToString())]);
    }

    private sealed record JoinBody(Guid TokenId, byte[] Payload, byte[] Proof);

    /// <summary>The certificate a server showed, for the check that is possible only later.</summary>
    private sealed class ShownCertificate : IDisposable
    {
        private X509Certificate2? _certificate;
        private bool _trusted;

        public bool Remember(X509Certificate? certificate, SslPolicyErrors errors)
        {
            if (certificate is null)
            {
                return false;
            }

            _certificate?.Dispose();
            _certificate = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            _trusted = errors == SslPolicyErrors.None;
            return true;
        }

        /// <summary>A certificate of the site CA, or one of the customer that this machine trusts for the address. Without TLS only on this machine.</summary>
        public bool IsTrusted(Uri address, X509Certificate2 ca)
        {
            if (address.Scheme != Uri.UriSchemeHttps)
            {
                return address.IsLoopback;
            }

            if (_certificate is null)
            {
                return false;
            }

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return _trusted || chain.Build(_certificate);
        }

        public void Dispose() => _certificate?.Dispose();
    }
}
