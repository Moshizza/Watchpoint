using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Secrets.Internal;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.Secrets.Tests;

[Trait("layer", "U")]
[Trait("spec", "SEC")]
public sealed class MasterKeyAndBootstrapTests : IDisposable
{
    private readonly SecretsHarness _harness = new();

    [Fact]
    public async Task SEC_U_024_The_secrets_of_a_cluster_in_the_folder_of_a_node_that_joins()
    {
        using var first = new SecretsHarness();
        first.Bootstrap.Write("database.default", "db-password"u8).IsSuccess.ShouldBeTrue();
        var own = first.CreateCertificates();
        own.Initialize();
        using var exported = new ClusterJoinSecrets(first.Keys, first.Bootstrap).Export(["database.default"]).Value;
        var bytes = exported.Use(v => v.ToArray());
        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var nodeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        async Task<X509Certificate2> IssueAsync(ECDsa key) => (await own.IssueFromCsrAsync(
            new CertificateRequest("CN=b", key, HashAlgorithmName.SHA256).CreateSigningRequestPem(),
            new CertificateRequestSpec("node-1", [], [System.Net.IPAddress.Loopback], CertificateUsage.ServerAndClient, TimeSpan.FromDays(730)), TestContext.Current.CancellationToken)).Value;
        using var server = await IssueAsync(serverKey);
        using var node = await IssueAsync(nodeKey);
        var certificates = new JoinedNodeCertificates(own.GetCaCertificate().ExportCertificatePem(), server.ExportCertificatePem(), serverKey, node.ExportCertificatePem(), nodeKey);

        using var second = new SecretsHarness();

        // SEC-U-030: an earlier try was cut. Its files are replaced in one step, never written over: who has one open reads what it was.
        Directory.CreateDirectory(second.Options.CertificatesDirectory);
        string[] files = ["site-ca.crt", "node.crt", "node-link.crt"];
        var opened = files.Select(f =>
        {
            var path = Path.Combine(second.Options.CertificatesDirectory, f);
            File.WriteAllText(path, "half");
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }).ToList();
        if (OperatingSystem.IsWindows())
        {
            // Windows replaces no file that somebody has open and shares with nobody: it refuses, and the file stays what it was.
            foreach (var path in opened.Select(o => o.Name))
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var refused = Should.Throw<Exception>(() => SiteCertificateService.WriteCertificate(path, "new"));
                    (refused is IOException or UnauthorizedAccessException).ShouldBeTrue(refused.ToString());
                }

                File.ReadAllText(path).ShouldBe("half");
            }
        }

        JoinedNodeSecrets.Write(second.Options, bytes, certificates, NullLoggerFactory.Instance).IsSuccess.ShouldBeTrue();
        foreach (var stream in opened)
        {
            using var reader = new StreamReader(stream);
            (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).ShouldBe("half");
        }

        Directory.GetFiles(second.Options.CertificatesDirectory).Select(Path.GetFileName).ShouldBe(files, ignoreOrder: true);
        second.Keys.Ring.Current.KeyId.ShouldBe(first.Keys.Ring.Current.KeyId);
        using var password = second.Bootstrap.Read("database.default").Value;
        password.UseAsString(p => p).ShouldBe("db-password");
        var there = second.CreateCertificates();
        there.GetCaFingerprintSha256().ShouldBe(own.GetCaFingerprintSha256());
        there.GetServerCertificate().Thumbprint.ShouldBe(server.Thumbprint, "the one it got, not a new one");
        X509Certificate2.CreateFromPem(there.GetNodeLink().Certificate).Thumbprint.ShouldBe(node.Thumbprint);
        second.Bootstrap.Exists("nats.token").ShouldBeFalse();

        if (OperatingSystem.IsWindows())
        {
            using var windows = new SecretsHarness();
            windows.Options.MasterKeyProvider = DpapiMasterKeyProvider.ProviderName;
            JoinedNodeSecrets.Write(windows.Options, bytes, certificates, NullLoggerFactory.Instance).IsSuccess.ShouldBeTrue();
            windows.Keys.Ring.Current.KeyId.ShouldBe(first.Keys.Ring.Current.KeyId);
            File.Exists(Path.Combine(windows.Options.SecretsDirectory, "master.key")).ShouldBeFalse("protected, not plain");
            JoinedNodeSecrets.Write(windows.Options, bytes, certificates, NullLoggerFactory.Instance).IsSuccess.ShouldBeFalse();
        }

        // A node with secrets of its own keeps them; with the environment provider the operator must have set the key of the cluster.
        JoinedNodeSecrets.Write(second.Options, bytes, certificates, NullLoggerFactory.Instance).Error.Code.Value.ShouldBe(SecretsErrors.MasterKeyUnavailableCode);
        using var third = new SecretsHarness(new Dictionary<string, string> { [EnvironmentMasterKeyProvider.KeyVariable] = Convert.ToBase64String(new byte[32]) });
        using var key = new MasterKey(first.Keys.Ring.Current.Bytes);
        Should.Throw<SecretsException>(() => third.Keys.Import(key)).Error.Code.Value.ShouldBe(SecretsErrors.MasterKeyUnavailableCode);
        third.Environment[EnvironmentMasterKeyProvider.KeyVariable] = Convert.ToBase64String(first.Keys.Ring.Current.Bytes);
        Should.NotThrow(() => third.Keys.Import(key));
    }

    public void Dispose() => _harness.Dispose();

    [Fact]
    public void SEC_U_025_Messages_between_nodes_are_sealed_with_the_key_of_the_cluster()
    {
        var node = new NodeSeal(_harness.Keys);
        var message = node.Seal("video|1", "password"u8);
        message.AsSpan().IndexOf("password"u8).ShouldBe(-1);
        node.Open("video|1", message).Value.Use(v => v.ToArray()).ShouldBe("password"u8.ToArray());
        node.Open("video|2", message).Error.Code.Value.ShouldBe("secrets.integrity.failed");
        node.Open("video|1", message.AsSpan(0, 10)).IsSuccess.ShouldBeFalse();
        new ClusterJoinSecrets(_harness.Keys, _harness.Bootstrap).Open("video|1", message).IsSuccess.ShouldBeFalse("it is not a value of a join");
        EnvelopeCipher.OpenWithMasterKey(message[8..(8 + EnvelopeCipher.NonceSize)], message[(8 + EnvelopeCipher.NonceSize)..], "video|1"u8, _harness.Keys.Ring.Current)
            .ShouldBeNull("the master key itself is not used");
        using var other = new SecretsHarness();
        new NodeSeal(other.Keys).Open("video|1", message).IsSuccess.ShouldBeFalse("another cluster");
    }

    [Fact]
    public void SEC_U_022_What_a_cluster_join_seals_and_shares()
    {
        var join = new ClusterJoinSecrets(_harness.Keys, _harness.Bootstrap);
        var sealedValue = join.Seal("token|1", "value"u8);
        sealedValue.AsSpan().IndexOf("value"u8).ShouldBe(-1);
        join.Open("token|1", sealedValue).Value.Use(v => v.ToArray()).ShouldBe("value"u8.ToArray());
        join.Open("token|2", sealedValue).Error.Code.Value.ShouldBe("secrets.integrity.failed");
        join.Open("token|1", sealedValue.AsSpan(0, 10)).IsSuccess.ShouldBeFalse();
        using (var other = new SecretsHarness())
        {
            new ClusterJoinSecrets(other.Keys, other.Bootstrap).Open("token|1", sealedValue).IsSuccess.ShouldBeFalse("another cluster");
        }

        sealedValue[^1] ^= 1;
        join.Open("token|1", sealedValue).IsSuccess.ShouldBeFalse();

        _harness.CreateCertificates().Initialize();
        _harness.Bootstrap.Write("database.default", "password"u8).IsSuccess.ShouldBeTrue();
        _harness.Bootstrap.Write("mail.password", "mine"u8).IsSuccess.ShouldBeTrue();
        using var exported = join.Export(["database.default", "database.history", "node-tls.key"]).Value;
        using var json = exported.Use(e => System.Text.Json.JsonDocument.Parse(e.ToArray()));
        json.RootElement.GetProperty("masterKey").GetBytesFromBase64().ShouldBe(_harness.Keys.Ring.Current.Bytes.ToArray());
        json.RootElement.GetProperty("bootstrap").EnumerateObject().Select(p => p.Name).Order().ToList().ShouldBe(["database.default", "site-ca.key"]);
    }

    [Fact]
    public void SEC_U_012_File_key_provider_creates_0400_key()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes");
        }

        var provider = new FileMasterKeyProvider(_harness.Options, _harness.Logger("test"));

        using var created = provider.LoadOrCreate();
        using var loaded = provider.LoadOrCreate();

        new FileInfo(provider.KeyPath).Length.ShouldBe(32);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(provider.KeyPath).ShouldBe(UnixFileMode.UserRead);
        }
        loaded.KeyId.ShouldBe(created.KeyId);
        _harness.Logs.WithEventId(2202).ShouldHaveSingleItem();
        _harness.Logs.WithEventId(2201).ShouldHaveSingleItem();
        _harness.Logs.WithEventId(2203).ShouldBeEmpty();
    }

    [Fact]
    public void SEC_U_013_File_key_permissions_warning()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes");
        }

        var provider = new FileMasterKeyProvider(_harness.Options, _harness.Logger("test"));
        provider.LoadOrCreate().Dispose();
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(provider.KeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        provider.LoadOrCreate().Dispose();

        _harness.Logs.WithEventId(2203).ShouldHaveSingleItem().Properties["Path"].ShouldBe(provider.KeyPath);
    }

    [Fact]
    public void SEC_U_014_Environment_provider()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var env = new Dictionary<string, string> { [EnvironmentMasterKeyProvider.KeyVariable] = Convert.ToBase64String(key) };
        var provider = new EnvironmentMasterKeyProvider(n => env.GetValueOrDefault(n), _harness.Logger("test"));

        using var loaded = provider.LoadOrCreate();

        loaded.Bytes.ToArray().ShouldBe(key);
        env[EnvironmentMasterKeyProvider.KeyVariable] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(31));
        Should.Throw<SecretsException>(provider.LoadOrCreate).Error.Code.Value.ShouldBe(SecretsErrors.MasterKeyUnavailableCode);
        env.Clear();
        Should.Throw<SecretsException>(provider.LoadOrCreate).Error.Code.Value.ShouldBe(SecretsErrors.MasterKeyUnavailableCode);
        provider.IsAvailable().ShouldBeFalse();
        Directory.Exists(_harness.Options.SecretsDirectory).ShouldBeFalse(); // never creates anything
    }

    [Fact]
    public void SEC_U_015_DPAPI_provider()
    {
        if (OperatingSystem.IsWindows())
        {
            RunDpapi();
        }
        else
        {
            Assert.Skip("DPAPI exists on Windows only (runs in the Windows CI job)");
        }
    }

    private (IMasterKeyProvider Provider, string Path) Provider(string name, Action? whileWriting = null)
    {
        if (name == DpapiMasterKeyProvider.ProviderName)
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Skip("DPAPI exists on Windows only (runs in the Windows CI job)");
            }

            var dpapi = new DpapiMasterKeyProvider(_harness.Options, _harness.Logger("test")) { WhileWriting = whileWriting };
            return (dpapi, dpapi.KeyPath);
        }

        var file = new FileMasterKeyProvider(_harness.Options, _harness.Logger("test")) { WhileWriting = whileWriting };
        return (file, file.KeyPath);
    }

    [Theory]
    [InlineData(FileMasterKeyProvider.ProviderName)]
    [InlineData(DpapiMasterKeyProvider.ProviderName)]
    public void SEC_U_026_A_start_that_ends_while_the_key_is_written_leaves_none(string name)
    {
        var (provider, path) = Provider(name, () =>
        {
            foreach (var file in Directory.GetFiles(_harness.Options.SecretsDirectory))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.GetUnixFileMode(file).ShouldBe(UnixFileMode.UserRead, "also the one that is not ready");
                }
            }

            throw new IOException("simulated end of the process");
        });

        Should.Throw<IOException>(provider.LoadOrCreate);

        File.Exists(path).ShouldBeFalse("there completely or not at all");
        Directory.GetFiles(_harness.Options.SecretsDirectory).ShouldHaveSingleItem("what the start left");
        var (next, _) = Provider(name);
        using var created = next.LoadOrCreate();
        using var loaded = next.LoadOrCreate();
        loaded.KeyId.ShouldBe(created.KeyId);
        Directory.GetFiles(_harness.Options.SecretsDirectory).ShouldBe([path], "what was left is removed");

        // The key of a cluster is written the same way.
        File.Delete(path);
        var (joins, _) = Provider(name, () => throw new IOException("simulated end of the process"));
        Should.Throw<IOException>(() => joins.Import(created));
        File.Exists(path).ShouldBeFalse();
        next.Import(created);
        using var imported = next.LoadOrCreate();
        imported.KeyId.ShouldBe(created.KeyId);
        Directory.GetFiles(_harness.Options.SecretsDirectory).ShouldBe([path]);
    }

    [Theory]
    [InlineData(FileMasterKeyProvider.ProviderName)]
    [InlineData(DpapiMasterKeyProvider.ProviderName)]
    public void SEC_U_027_Two_starts_at_once_have_the_same_key(string name)
    {
        var (second, path) = Provider(name);
        string? other = null;
        var (first, _) = Provider(name, () =>
        {
            using var key = second.LoadOrCreate();
            using var again = second.LoadOrCreate();
            again.KeyId.ShouldBe(key.KeyId);
            other = key.KeyId;
            Directory.GetFiles(_harness.Options.SecretsDirectory).Length.ShouldBe(2, "a file that is still written is left alone");
        });

        using var got = first.LoadOrCreate();

        got.KeyId.ShouldBe(other.ShouldNotBeNull(), "the key that was there first is never replaced");
        Directory.GetFiles(_harness.Options.SecretsDirectory).ShouldBe([path]);

        File.Delete(path);
        using var own = MasterKey.Generate();
        Should.Throw<SecretsException>(() => first.Import(own)).Error.Code.Value.ShouldBe(SecretsErrors.MasterKeyUnavailableCode);
        using var kept = second.LoadOrCreate();
        kept.KeyId.ShouldBe(other);
        Directory.GetFiles(_harness.Options.SecretsDirectory).ShouldBe([path]);

        for (var round = 0; round < 25; round++)
        {
            File.Delete(path);
            var ids = new string[8];
            using var together = new Barrier(ids.Length);
            var threads = Enumerable.Range(0, ids.Length).Select(i => new Thread(() =>
            {
                together.SignalAndWait();
                using var key = second.LoadOrCreate();
                ids[i] = key.KeyId;
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            ids.Distinct().ShouldHaveSingleItem();
        }
    }

    [Theory]
    [InlineData(FileMasterKeyProvider.ProviderName)]
    [InlineData(DpapiMasterKeyProvider.ProviderName)]
    public void SEC_U_032_A_key_is_read_while_another_start_still_gives_it_its_name(string name)
    {
        var (provider, path) = Provider(name);
        using var created = provider.LoadOrCreate();
        using var naming = HeldAsByAMove(path);

        using var read = provider.LoadOrCreate();

        read.KeyId.ShouldBe(created.KeyId);
    }

    [Fact]
    public void SEC_U_033_The_bootstrap_secrets_are_read_while_another_process_still_gives_their_file_its_name()
    {
        _harness.Bootstrap.Write("nats.token", "value"u8).IsSuccess.ShouldBeTrue();
        using var naming = HeldAsByAMove(_harness.Bootstrap.FilePath);

        using var value = _harness.Bootstrap.Read("nats.token").Value;

        value.Use(v => Encoding.UTF8.GetString(v)).ShouldBe("value");
    }

    [Fact]
    public void SEC_U_035_A_bootstrap_secret_is_written_while_another_process_reads_their_file()
    {
        _harness.Bootstrap.Write("nats.token", "before"u8).IsSuccess.ShouldBeTrue();
        using var reader = FinalName.OpenRead(_harness.Bootstrap.FilePath);

        _harness.Bootstrap.Write("nats.token", "after"u8).IsSuccess.ShouldBeTrue();

        using var value = _harness.Bootstrap.Read("nats.token").Value;
        value.Use(v => Encoding.UTF8.GetString(v)).ShouldBe("after");
        using var text = new StreamReader(reader);
        JsonDocument.Parse(text.ReadToEnd()).Dispose(); // the reader still has all of the file it opened
    }

    [Theory]
    [InlineData(FileMasterKeyProvider.ProviderName)]
    [InlineData(DpapiMasterKeyProvider.ProviderName)]
    public void SEC_U_034_Who_reads_the_key_stops_no_other_start(string name)
    {
        var (second, path) = Provider(name);
        string? winner = null;
        FileStream? reader = null;
        var (first, _) = Provider(name, () =>
        {
            using var key = second.LoadOrCreate();
            winner = key.KeyId;
            reader = FinalName.OpenRead(path);
        });

        // Its own key is written and comes too late, and meanwhile the other one is read.
        using var got = first.LoadOrCreate();

        using (reader.ShouldNotBeNull())
        {
            got.KeyId.ShouldBe(winner);
            Directory.GetFiles(_harness.Options.SecretsDirectory).ShouldBe([path], "what it wrote is removed");
        }
    }

    /// <summary>Windows renames a file through a handle that may delete it, and refuses each other reader that does not share that.</summary>
    internal static FileStream HeldAsByAMove(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.DeleteOnClose);

    [Theory]
    [InlineData(FileMasterKeyProvider.ProviderName)]
    [InlineData(DpapiMasterKeyProvider.ProviderName)]
    public void SEC_U_028_A_short_key_file_is_refused_with_words_that_help(string name)
    {
        var (provider, path) = Provider(name);
        Directory.CreateDirectory(_harness.Options.SecretsDirectory);
        foreach (var length in new[] { 0, 31 })
        {
            File.WriteAllBytes(path, new byte[length]);

            var error = Should.Throw<SecretsException>(provider.LoadOrCreate).Error;

            error.Code.Value.ShouldBe(SecretsErrors.MasterKeyUnavailableCode);
            var reason = error.Args["reason"].ShouldBeOfType<string>();
            reason.ShouldContain(path);
            reason.ShouldContain("only on a node that never ran");
            new FileInfo(path).Length.ShouldBe(length, "never replaced");
        }
    }

    [Fact]
    public void SEC_U_016_Bootstrap_store_atomic_write()
    {
        _harness.Bootstrap.Write("database.default", "old-password"u8).IsSuccess.ShouldBeTrue();
        _harness.Bootstrap.AfterTempWrite = () => throw new IOException("simulated crash before rename");

        Should.Throw<IOException>(() => _harness.Bootstrap.Write("database.default", "new-password"u8));

        _harness.Bootstrap.AfterTempWrite = null;
        using var value = _harness.Bootstrap.Read("database.default").Value;
        value.UseAsString(s => s).ShouldBe("old-password");
        File.ReadAllText(_harness.Bootstrap.FilePath).ShouldNotContain("old-password");
        _harness.Bootstrap.Read("nats.token").Error.Code.Value.ShouldBe(SecretsErrors.NotFoundCode);
        _harness.Bootstrap.Write("Bad Name", "x"u8).Error.Code.Value.ShouldBe(SecretsErrors.RefInvalidCode);
    }

    [Fact]
    public void SEC_U_017_Bootstrap_NATS_token_migration()
    {
        var legacy = Path.Combine(_harness.Options.DataDirectory, "nats", "token");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, "nats-token-123");

        _harness.Bootstrap.ImportLegacyNatsToken();

        File.Exists(legacy).ShouldBeFalse();
        using var token = _harness.Bootstrap.Read("nats.token").Value;
        token.UseAsString(s => s).ShouldBe("nats-token-123");
        _harness.Logs.WithEventId(2230).ShouldHaveSingleItem();
    }

    [SupportedOSPlatform("windows")]
    private void RunDpapi()
    {
        var provider = new DpapiMasterKeyProvider(_harness.Options, _harness.Logger("test"));

        using var created = provider.LoadOrCreate();
        using var loaded = provider.LoadOrCreate();

        loaded.KeyId.ShouldBe(created.KeyId);
        var stored = File.ReadAllBytes(provider.KeyPath);
        stored.Length.ShouldNotBe(32);
        stored.AsSpan().IndexOf(created.Bytes).ShouldBe(-1); // not the raw key
    }
}
