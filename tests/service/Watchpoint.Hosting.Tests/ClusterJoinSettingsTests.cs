using Microsoft.Extensions.Configuration;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Host.Modules;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>What a node that joins the cluster takes over from this one (spec CLU §4.1).</summary>
public sealed class ClusterJoinSettingsTests
{
    [Fact]
    public void HST_U_058_A_joining_node_takes_over_the_database_settings_without_passwords_and_the_routes()
    {
        var node = new NodeSettings();
        node.Nats.ClusterPort = 6333;
        node.Nats.Routes = ["nats-route://witness:6222"];
        ClusterJoinSettings Of(params (string Key, string? Value)[] values) => ClusterModule.JoinSettings(
            new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build(), node);

        var site = Of(("Database:Databases:default:Host", "db.site"), ("Database:Databases:default:PasswordDev", "hidden"), ("Database:Databases:history:Host", "db1,db2"),
            ("Database:Databases:history:PasswordRef", "bootstrap:database.history"), ("Http:Certificate:PasswordRef", "bootstrap:mine"));
        site.Settings.Keys.Order().ToList().ShouldBe(["Database:Databases:default:Host", "Database:Databases:history:Host", "Database:Databases:history:PasswordRef"]);
        site.Settings.Values.ShouldNotContain("hidden");
        site.BootstrapSecrets.Order().ToList().ShouldBe(["database.default", "database.history"]);
        site.Routes.ShouldBe([$"nats-route://{System.Net.Dns.GetHostName()}:6333", "nats-route://witness:6222"]);
        site.LocalDatabase.ShouldBeNull();

        foreach (var host in new[] { "localhost", "127.0.0.1", "::1", "/var/run/postgresql", null })
        {
            Of(("Database:Databases:default:Name", "watchpoint"), ("Database:Databases:default:Host", host)).LocalDatabase.ShouldBe("default", host);
        }
    }
}
