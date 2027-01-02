using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.Ctl.Tests;

/// <summary><c>wpctl cluster join</c> without a cluster (spec CLU §4.5, DEP §10); with one: CLU-I-003.</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class JoinCommandTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("wpctl-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Config => Path.Combine(_data, "watchpoint.json");

    public void Dispose() => Directory.Delete(_data, recursive: true);

    [Theory]
    [InlineData("name:8443", "https://name:8443/")]
    [InlineData("https://10.0.0.1", "https://10.0.0.1/")]
    [InlineData("http://127.0.0.1:5000", "http://127.0.0.1:5000/")]
    [InlineData("https://[2001:db8::1]:8443", "https://[2001:db8::1]:8443/")]
    public void CLU_U_100_An_address_of_the_cluster(string text, string expected) => JoinOptions.Parse([text]).Address!.ToString().ShouldBe(expected);

    [Theory]
    [InlineData("cluster", "join")]
    [InlineData("cluster", "join", "http://10.0.0.1")]
    [InlineData("cluster", "join", "https://user:secret@name")]
    [InlineData("cluster", "join", "name", "--unknown=0123456789abcdef.token")]
    [InlineData("cluster", "join", "name", "0123456789abcdef.token")]
    [InlineData("cluster", "join", "name", "--address", "a b")]
    [InlineData("cluster", "join", "name", "--continue")]
    [InlineData("cluster", "join", "name", "--token-file")]
    [InlineData("status")]
    public async Task CLU_U_101_A_command_line_that_cannot_be_used_ends_with_2_and_repeats_nothing_secret(params string[] args)
    {
        var (code, text) = await RunAsync(args);
        code.ShouldBe(ExitCodes.Usage);
        text.ShouldNotBeEmpty();
        text.ShouldNotContain("0123456789abcdef");
        text.ShouldNotContain("secret");
    }

    [Theory]
    [InlineData("Site:Id")]
    [InlineData("secrets")]
    [InlineData("certs")]
    [InlineData("nats/store")]
    public async Task CLU_U_102_A_node_with_a_site_of_its_own_is_refused_before_the_token_is_read(string trace)
    {
        File.WriteAllText(Config, Settings(site: trace == "Site:Id"));
        if (trace != "Site:Id")
        {
            Directory.CreateDirectory(Path.Combine(_data, trace));
        }

        var (code, text) = await RunAsync("cluster", "join", "https://127.0.0.1:1", "--config", Config);
        (code, text).ShouldSatisfyAllConditions(r => r.code.ShouldBe(ExitCodes.Error), r => r.text.ShouldContain("a site of its own"));
    }

    [Theory]
    [InlineData("cluster.join.not_licensed")]
    [InlineData("api.node.not_ready")]
    [InlineData("api.request.invalid")]
    [InlineData("something.new")]
    [InlineData(null)]
    public void CLU_U_128_A_refusal_is_a_sentence(string? code)
    {
        var said = NodeJoin.Refused(System.Net.HttpStatusCode.Conflict, code is null ? "<html>" : $$"""{"code":"{{code}}"}""").Message;
        said.ShouldEndWith(".");
        said.Split(' ').Length.ShouldBeGreaterThan(5);
        said.Contains("does not know (" + (code ?? "HTTP 409") + ")", StringComparison.Ordinal).ShouldBe(code is null or "something.new", "a code is only named beside words");

        Error[] own = [StorageErrors.Unavailable("default"), StorageErrors.UnsupportedVersion("16", "15.4"), SecretsErrors.IntegrityFailed("cluster-join"), SecretsErrors.MasterKeyUnavailable("file", "it cannot be written")];
        own.ShouldAllBe(e => !NodeJoin.Reason(e).Contains(e.Code.Value, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CLU_U_103_Nothing_is_left_when_nobody_answers_or_the_token_is_none()
    {
        File.WriteAllText(Config, Settings());
        var none = await RunAsync("cluster", "join", "https://127.0.0.1:1", "--config", Config);
        (none.Code, none.Text.Contains("no join token", StringComparison.Ordinal)).ShouldBe((ExitCodes.Error, true), none.Text);

        var token = Path.Combine(_data, "token");
        File.WriteAllText(token, "0197a5b0c0007000800000000000000a." + new string('A', 43) + "." + new string('F', 64) + "\n");
        var silent = await RunAsync("cluster", "join", "https://127.0.0.1:1", "--config", Config, "--token-file", token);
        silent.Code.ShouldBe(ExitCodes.Temporary, silent.Text);
        silent.Text.ShouldNotContain(new string('A', 43));
        Directory.GetDirectories(_data).ShouldBeEmpty();
        (await RunAsync("cluster", "join", "--continue", "--config", Config)).Text.ShouldContain("no join to continue");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CLU_U_129_A_join_beside_a_running_service_is_refused_and_the_token_stays_good(bool again)
    {
        File.WriteAllText(Config, Settings());
        var token = Path.Combine(_data, "token");
        File.WriteAllText(token, "0197a5b0c0007000800000000000000a." + new string('A', 43) + "." + new string('F', 64) + "\n");
        if (again)
        {
            Directory.CreateDirectory(Path.Combine(_data, "join.pending"));
            File.WriteAllText(Path.Combine(_data, "join.pending", "plan.json"), JsonSerializer.Serialize(new JoinPlan(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), [], []), JsonSerializerOptions.Web));
        }

        using var service = new Watchpoint.Kernel.Shutdown.DataFolderLock(_data);
        service.TryTake().ShouldBeTrue();
        var (code, text) = await (again ? RunAsync("cluster", "join", "--continue", "--config", Config) : RunAsync("cluster", "join", "https://127.0.0.1:1", "--config", Config, "--token-file", token));

        code.ShouldBe(ExitCodes.Error, text);
        text.ShouldContain("Stop the service");
        text.ShouldContain(_data);
        text.ShouldNotContain("Asking");
        Directory.Exists(Path.Combine(_data, "join.pending")).ShouldBe(again);
    }

    [Fact]
    public void CLU_U_104_The_settings_of_the_node_stay_and_those_of_the_cluster_replace_its_database()
    {
        var merged = JsonNode.Parse(PendingJoin.Merge("""
            {
              // Of the machine.
              "node": { "name": "b", "roles": [ "media" ] },
              "Http": { "Urls": [ "https://0.0.0.0:443" ] },
              "nats": { "port": 5222, "serverName": "mine", "Routes": [ "nats-route://old:1" ] },
              "database": { "Databases": { "old": { "Host": "localhost", "PasswordDev": "x" } } },
            }
            """, Plan()))!;
        merged["node"]!["name"]!.GetValue<string>().ShouldBe("b");
        merged["node"]!["Id"]!.GetValue<string>().ShouldBe(Plan().NodeId.ToString());
        merged["Site"]!["Id"]!.GetValue<string>().ShouldBe(Plan().SiteId.ToString());
        merged["Http"]!["Urls"]![0]!.GetValue<string>().ShouldBe("https://0.0.0.0:443");
        merged["nats"]!["port"]!.GetValue<int>().ShouldBe(5222);
        merged["nats"]!["Routes"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe(["nats-route://a:6222"]);
        merged["nats"]!.AsObject().ContainsKey("serverName").ShouldBeFalse("the others know its server by the node id");
        merged["Cluster"]!["Enabled"]!.GetValue<bool>().ShouldBeTrue();
        merged.AsObject().ContainsKey("database").ShouldBeFalse();
        merged["Database"]!["Databases"]!["default"]!["Host"]!.GetValue<string>().ShouldBe("db.example");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task CLU_U_105_A_join_that_is_cut_off_while_it_is_put_in_place_is_finished(int done)
    {
        File.WriteAllText(Config, Settings());
        var pending = new PendingJoin(_data, Path.Combine(_data, "nats"), Config);
        pending.Create();
        foreach (var name in new[] { "secrets", "certs" })
        {
            Directory.CreateDirectory(Path.Combine(pending.Folder, name));
            File.WriteAllText(Path.Combine(pending.Folder, name, "file"), name);
        }

        pending.Read().ShouldBeNull("not complete without its plan");
        pending.Write(Plan());
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(pending.Folder).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        if (done >= 1)
        {
            Directory.Move(Path.Combine(pending.Folder, "secrets"), Path.Combine(_data, "secrets"));
        }

        if (done >= 2)
        {
            Directory.Move(Path.Combine(pending.Folder, "certs"), Path.Combine(_data, "certs"));
        }

        if (done >= 3)
        {
            Directory.CreateDirectory(Path.Combine(_data, "nats"));
            File.WriteAllText(Path.Combine(_data, "nats", "peers.json"), "half");
        }

        if (done >= 4)
        {
            // Everything is in its place, and the folder is gone (5) or half gone (4): that is no join to finish any more.
            pending.Finish(pending.Read()!);
            if (done == 4)
            {
                Directory.CreateDirectory(Path.Combine(_data, "join.done"));
                File.WriteAllText(Path.Combine(_data, "join.done", "plan.json"), "{}");
            }

            (await RunAsync("cluster", "join", "--continue", "--config", Config)).Text.ShouldContain("no join to continue");
            (await RunAsync("cluster", "join", "https://127.0.0.1:1", "--config", Config)).Text.ShouldContain("a site of its own");
        }
        else if (done > 0)
        {
            // Another token does not help: what began is finished.
            (await RunAsync("cluster", "join", "https://127.0.0.1:1", "--config", Config)).Text.ShouldContain("--continue");
            var (code, text) = await RunAsync("cluster", "join", "--continue", "--config", Config);
            code.ShouldBe(ExitCodes.Ok, text);
        }
        else
        {
            pending.Finish(pending.Read()!);
        }

        Directory.Exists(pending.Folder).ShouldBeFalse();
        File.ReadAllText(Path.Combine(_data, "secrets", "file")).ShouldBe("secrets");
        File.ReadAllText(Path.Combine(_data, "certs", "file")).ShouldBe("certs");
        JsonSerializer.Deserialize<List<ClusterPeer>>(File.ReadAllText(Path.Combine(_data, "nats", "peers.json")), JsonSerializerOptions.Web).ShouldBe(Plan().Peers);
        JsonNode.Parse(File.ReadAllText(Config))!["Site"]!["Id"]!.GetValue<string>().ShouldBe(Plan().SiteId.ToString());
        File.Exists(Path.Combine(_data, "nats", "without-log")).ShouldBeTrue("its server begins without a part of the event log (CLU §4.5)");
    }

    [Fact]
    public void CLU_U_105_A_join_that_is_given_up_is_gone_in_one_step()
    {
        var pending = new PendingJoin(_data, Path.Combine(_data, "nats"), Config);
        pending.Create();
        pending.Write(Plan());
        Directory.CreateDirectory(Path.Combine(_data, "join.done", "of-an-earlier-one"));
        pending.Discard();
        Directory.GetDirectories(_data).ShouldBeEmpty();
        pending.Create();
        pending.Read().ShouldBeNull();
        Directory.GetFiles(pending.Folder).ShouldBeEmpty();
    }

    [Fact]
    public void CLU_U_108_Root_gives_what_is_new_to_the_service_and_leaves_the_settings_to_their_owner()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Environment.IsPrivilegedProcess, "Only root can give files away.");
        var elsewhere = Directory.CreateTempSubdirectory("wpctl-etc-").FullName;
        try
        {
            var config = Path.Combine(elsewhere, "watchpoint.json");
            File.WriteAllText(config, Settings());
            Run("chown", "1234:1235", _data);
            Run("chown", "2234:2235", config);
            var pending = new PendingJoin(_data, Path.Combine(_data, "nats"), config);
            pending.Create();
            Directory.CreateDirectory(Path.Combine(pending.Folder, "secrets"));
            File.WriteAllText(Path.Combine(pending.Folder, "secrets", "master.key"), "x");
            pending.Finish(Plan());

            foreach (var path in new[] { "secrets", "secrets/master.key", "nats", "nats/peers.json", "nats/without-log" })
            {
                Run("stat", "-c", "%u:%g", Path.Combine(_data, path)).ShouldBe("1234:1235", path);
            }

            Run("stat", "-c", "%u:%g", config).ShouldBe("2234:2235");
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [Fact]
    public void CLU_U_109_On_Windows_nobody_else_can_read_the_secrets_whatever_the_folder_above_allows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The rights of Windows.");
        if (OperatingSystem.IsWindows())
        {
            var open = new DirectorySecurity();
            open.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(_data).SetAccessControl(open);
            var pending = new PendingJoin(_data, Path.Combine(_data, "nats"), Config);
            pending.Create();
            Directory.CreateDirectory(Path.Combine(pending.Folder, "secrets"));
            File.WriteAllText(Path.Combine(pending.Folder, "secrets", "master.key"), "x");
            Check(pending.Folder);
            Check(Path.Combine(pending.Folder, "secrets", "master.key"));
            pending.Finish(Plan());
            Check(Path.Combine(_data, "secrets"));
            Check(Path.Combine(_data, "secrets", "master.key"));
        }

        [SupportedOSPlatform("windows")]
        static void Check(string path)
        {
            FileSystemSecurity rights = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
            var found = new HashSet<SecurityIdentifier>();
            foreach (FileSystemAccessRule rule in rights.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                found.Add((SecurityIdentifier)rule.IdentityReference);
            }

            found.ShouldBe(WindowsRights.Accounts(), ignoreOrder: true, path);
        }
    }

    [Fact]
    public async Task CLU_U_110_A_provider_that_can_hold_no_key_is_told_before_the_token_is_read()
    {
        var settings = JsonNode.Parse(Settings())!;
        settings["Secrets"] = new JsonObject { ["MasterKeyProvider"] = "environment" };
        File.WriteAllText(Config, settings.ToJsonString());
        var (code, text) = await RunAsync("cluster", "join", "https://127.0.0.1:1", "--config", Config);
        code.ShouldBe(ExitCodes.Error);
        text.ShouldContain("The token was not used");
    }

    private static string Run(string tool, params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo(tool, args) { RedirectStandardOutput = true, UseShellExecute = false })!;
        var text = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        process.ExitCode.ShouldBe(0);
        return text;
    }

    private static JoinPlan Plan() => new(
        Guid.Parse("0197a5b0-c000-7000-8000-00000000000b"), Guid.Parse("0197a5b0-c000-7000-8000-0000000000aa"),
        new Dictionary<string, string> { ["Database:Databases:default:Host"] = "db.example", ["Database:Databases:default:Name"] = "watchpoint" }, ["nats-route://a:6222"],
        [new ClusterPeer(Guid.Parse("0197a5b0-c000-7000-8000-00000000000b"), "b", new string('b', 64), "0197a5b0-c000-7000-8000-00000000000b")]);

    private static async Task<(int Code, string Text)> RunAsync(params string[] args)
    {
        using var text = new StringWriter();
        return (await CtlApp.RunAsync(args, new CtlConsole(text, text, _ => "not a token"), Ct), text.ToString());
    }

    private string Settings(bool site = false)
    {
        var settings = new JsonObject { ["Paths"] = new JsonObject { ["Data"] = _data }, ["Node"] = new JsonObject { ["Name"] = "b" } };
        if (site)
        {
            settings["Site"] = new JsonObject { ["Id"] = Plan().SiteId.ToString() };
        }

        return settings.ToJsonString();
    }
}
