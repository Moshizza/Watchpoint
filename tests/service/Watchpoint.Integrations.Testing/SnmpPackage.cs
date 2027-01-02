namespace Watchpoint.Integrations.Testing;

/// <summary>Stages the SNMP connector package (spec C-SNMP §3) the way <c>wppack</c> will.</summary>
public static class SnmpPackage
{
    /// <summary>The package id.</summary>
    public const string Id = "watchpoint.integration.snmp";

    private static readonly string[] _privateAssemblies = ["Watchpoint.Integration.Snmp", "SharpSnmpLib"];
    private static readonly string[] _contentFolders = [.. ConnectorPackage.DefaultContentFolders, "capabilities"];

    /// <summary>Writes the package as an unpacked folder.</summary>
    /// <param name="contentSource">The connector's own project source directory (its <c>manifest.json</c>, content folders).</param>
    /// <param name="assemblyDir">Folder holding the built assemblies (may be shared with other connectors).</param>
    /// <param name="target">The folder to write (created).</param>
    /// <param name="key">The signing key.</param>
    /// <returns><paramref name="target"/>.</returns>
    public static string Stage(string contentSource, string assemblyDir, string target, TestKey key) =>
        ConnectorPackage.Stage(contentSource, assemblyDir, target, key, _privateAssemblies, _contentFolders);
}
