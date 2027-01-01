using System.Text.Json;
using Watchpoint.Integration.Abstractions;

namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>
/// Isolated integration hosts (IHO §6): connector instances that run in a host process of their group. IRT asks for a
/// connector when a connection's host mode is <c>Isolated</c>; the connector it gets is a proxy that starts (or reuses)
/// the group's host process when it is initialized, and forwards every call over the host link.
/// </summary>
public interface IIsolatedHosts
{
    /// <summary>Creates the proxy of a new connector instance. Nothing starts until <see cref="IConnector.InitializeAsync"/>.</summary>
    /// <param name="spec">What the host needs to load and run the connector.</param>
    /// <returns>The connector proxy (it also implements every feature interface; <c>ConnectorFeatures.Has</c> tells which the real connector has).</returns>
    IConnector CreateConnector(IsolatedConnectorSpec spec);
}

/// <summary>A connector instance to run in an isolated host (IHO §4 <c>HostedConnectionSpec</c>).</summary>
/// <param name="ConnectionId">The connection.</param>
/// <param name="PackageId">The package.</param>
/// <param name="PackageVersion">The package version.</param>
/// <param name="PackageDir">The verified copy of the package on this machine.</param>
/// <param name="ConnectorClass">The connector class (<c>Assembly::Namespace.Type</c>).</param>
/// <param name="Settings">The connection settings (raw; the grouping reads <c>isolationGroup</c> from them).</param>
/// <param name="SecretFields">The secret fields the connector may read (the others are refused).</param>
/// <param name="Permissions">The manifest permissions.</param>
public sealed record IsolatedConnectorSpec(Guid ConnectionId, string PackageId, string PackageVersion, string PackageDir, string ConnectorClass,
    JsonElement Settings, IReadOnlyList<string> SecretFields, IReadOnlySet<string> Permissions)
{
    /// <summary>Gets a value indicating whether the instance runs in a process of its own whatever its settings say (it did not stop before).</summary>
    public bool OwnProcess { get; init; }

    /// <summary>Gets those of <see cref="SecretFields"/> that are prefixes: the connector may read every <c>&lt;field&gt;:&lt;name&gt;</c> (SCM, manifest).</summary>
    public IReadOnlyList<string> SecretPatterns { get; init; } = [];

    /// <summary>Gets until when the protocol trace is on, if it is (later changes: <see cref="IHostedInstance.SetProtocolTrace"/>).</summary>
    public DateTimeOffset? ProtocolTraceUntil { get; init; }

    /// <summary>Gets the resource limits the manifest asks for the host (IHO §6.3).</summary>
    public HostResourceLimits Limits { get; init; } = HostResourceLimits.Default;

    /// <summary>Gets the host build the package needs: <c>any</c>, or <c>x86</c> (Windows only; such instances never share a host with others).</summary>
    public string HostArchitecture { get; init; } = IsolationGroups.AnyArchitecture;

    /// <summary>
    /// Gets the SHA-256 of the package's <c>manifest.json</c> (lowercase hexadecimal): what a remote host fetches and verifies the
    /// package by (IHO §9). Empty for isolated hosts, which load the node's verified copy.
    /// </summary>
    public string PackageSha256 { get; init; } = string.Empty;

    /// <summary>Gets the backup host of a connection on a remote host (IHO §9), if it has one.</summary>
    public Guid? BackupHostId { get; init; }
}

/// <summary>How connections share isolated host processes (IHO §6.1).</summary>
public enum IsolationGrouping
{
    /// <summary>One host per package version (default).</summary>
    PerPackage,

    /// <summary>One host per connection.</summary>
    PerConnection,

    /// <summary>One host per name given in <c>isolationGroupName</c>.</summary>
    Named,
}

/// <summary>Group keys of isolated hosts (IHO §6.1): one host process per key.</summary>
public static class IsolationGroups
{
    /// <summary>The connection setting that chooses the grouping (<c>PerPackage</c>, <c>PerConnection</c>, <c>Named</c>).</summary>
    public const string GroupSetting = "isolationGroup";

    /// <summary>The host architecture of packages that run in the default host build.</summary>
    public const string AnyArchitecture = "any";

    /// <summary>The host architecture of packages that need the 32-bit host build.</summary>
    public const string X86 = "x86";

    /// <summary>The connection setting naming the group of a <c>Named</c> grouping.</summary>
    public const string NameSetting = "isolationGroupName";

    /// <summary>The grouping a connection's settings choose; <see cref="IsolationGrouping.PerPackage"/> when absent or unknown, or <c>Named</c> without a name.</summary>
    /// <param name="settings">The connection settings.</param>
    /// <returns>The grouping and, for <c>Named</c>, the name.</returns>
    public static (IsolationGrouping Grouping, string? Name) Of(JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty(GroupSetting, out var group) || group.ValueKind != JsonValueKind.String
            || !Enum.TryParse<IsolationGrouping>(group.GetString(), ignoreCase: true, out var grouping) || !Enum.IsDefined(grouping))
        {
            return (IsolationGrouping.PerPackage, null);
        }

        if (grouping != IsolationGrouping.Named)
        {
            return (grouping, null);
        }

        return settings.TryGetProperty(NameSetting, out var name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString())
            ? (IsolationGrouping.Named, name.GetString()!.Trim())
            : (IsolationGrouping.PerPackage, null);
    }

    /// <summary>
    /// The key of the host a connector instance runs in: <c>pkg:&lt;id&gt;@&lt;version&gt;</c>, <c>conn:&lt;id&gt;</c> or <c>grp:&lt;name&gt;</c>;
    /// with <c>|x86</c> after it for packages that need the 32-bit host build.
    /// </summary>
    /// <param name="spec">The instance.</param>
    /// <returns>The key.</returns>
    public static string KeyOf(IsolatedConnectorSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var key = (spec.OwnProcess ? (IsolationGrouping.PerConnection, null) : Of(spec.Settings)) switch
        {
            (IsolationGrouping.PerConnection, _) => "conn:" + spec.ConnectionId.ToString("D"),
            (IsolationGrouping.Named, { } name) => "grp:" + name,
            _ => $"pkg:{spec.PackageId}@{spec.PackageVersion}",
        };
        return string.Equals(spec.HostArchitecture, X86, StringComparison.OrdinalIgnoreCase) ? key + "|x86" : key;
    }
}
