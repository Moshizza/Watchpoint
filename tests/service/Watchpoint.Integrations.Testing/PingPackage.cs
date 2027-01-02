namespace Watchpoint.Integrations.Testing;

/// <summary>Stages the ping connector package (spec C-PING §3) the way <c>wppack</c> will.</summary>
public static class PingPackage
{
    /// <summary>The package id.</summary>
    public const string Id = "watchpoint.integration.ping";

    private const string MainAssembly = "Watchpoint.Integration.Ping";

    /// <summary>Writes the package as an unpacked folder.</summary>
    /// <param name="contentSource">The connector's own project source directory (its <c>manifest.json</c>, content folders).</param>
    /// <param name="assemblyDir">Folder holding the built assembly (may be shared with other connectors).</param>
    /// <param name="target">The folder to write (created).</param>
    /// <param name="key">The signing key.</param>
    /// <returns><paramref name="target"/>.</returns>
    public static string Stage(string contentSource, string assemblyDir, string target, TestKey key) =>
        ConnectorPackage.Stage(contentSource, assemblyDir, target, key, [MainAssembly], [.. ConnectorPackage.DefaultContentFolders, "capabilities", "rules"]);
}
