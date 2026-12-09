using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests.Support;

/// <summary>
/// A net-snmp <c>snmpd</c> (Alpine package) answering v2c community <c>public</c> and v3 user <c>ops</c> (SHA-256 / AES-128) on UDP 161,
/// with the net-snmp tools (<c>snmptrap</c>, <c>snmpinform</c>) to send notifications to the host.
/// </summary>
public sealed class NetSnmpFixture : IAsyncLifetime
{
    /// <summary>The image the agent is installed on (pinned; the same base as other fixtures).</summary>
    public const string Image = "python:3.12-alpine@sha256:e064671ca452259bab50e8e2c7bd896e39e9a343bb06ca25234adf6fe18d0fc7";

    public const string AuthKey = "authpass123";
    public const string PrivKey = "privpass123";
    private const string AgentPort = "161/udp";

    private IContainer? _container;
    private string? _directory;

    /// <summary>Gets the host port mapped to the agent's UDP 161.</summary>
    public int Port => _container!.GetMappedPublicPort(AgentPort);

    /// <summary>Gets the container's address on the Docker network: the source of its traps as seen by the host.</summary>
    public string Address => _container!.IpAddress;

    public async ValueTask InitializeAsync()
    {
        if (!DockerAvailability.IsAvailable())
        {
            return;
        }

        _directory = Directory.CreateTempSubdirectory("netsnmp-").FullName;
        var config = Path.Combine(_directory, "snmpd.conf");
        await File.WriteAllTextAsync(config, $"""
            agentAddress udp:161
            rocommunity public default
            createUser ops SHA-256 {AuthKey} AES {PrivKey}
            rouser ops priv
            sysLocation Hall A
            sysContact noc@example.org
            sysName netsnmp-test
            """);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(config, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        _container = new ContainerBuilder(Image)
            .WithPortBinding(AgentPort, true)
            .WithExtraHost("host.docker.internal", "host-gateway")
            .WithBindMount(config, "/etc/snmp/snmpd.conf", AccessMode.ReadOnly)
            .WithEntrypoint("sh", "-c")
            .WithCommand("apk add --no-cache net-snmp net-snmp-tools >/dev/null && exec snmpd -f -Lo -C -c /etc/snmp/snmpd.conf udp:161")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("NET-SNMP version"))
            .Build();
        await _container.StartAsync();
    }

    /// <summary>Runs a net-snmp tool in the container, e.g. <c>snmptrap</c>; returns its exit code and output.</summary>
    public async Task<(long ExitCode, string Output)> ExecAsync(string command, CancellationToken ct)
    {
        var result = await _container!.ExecAsync(["sh", "-c", command], ct);
        return (result.ExitCode ?? -1, result.Stdout + result.Stderr);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        if (_directory is not null)
        {
            Directory.Delete(_directory, true);
        }
    }
}
