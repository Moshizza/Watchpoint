namespace Watchpoint.Integrations.Testing;

/// <summary>Stages the MQTT connector package (spec C-MQTT §3) the way <c>wppack</c> will.</summary>
public static class MqttPackage
{
    /// <summary>The package id.</summary>
    public const string Id = "watchpoint.integration.mqtt";

    private const string MainAssembly = "Watchpoint.Integration.Mqtt";

    /// <summary>Writes the package as an unpacked folder.</summary>
    /// <param name="contentSource">The connector's own project source directory (its <c>manifest.json</c>, content folders).</param>
    /// <param name="assemblyDir">Folder holding the built assemblies (may be shared with other connectors).</param>
    /// <param name="target">The folder to write (created).</param>
    /// <param name="key">The signing key.</param>
    /// <returns><paramref name="target"/>.</returns>
    /// <remarks><c>MQTTnet</c> is the connector's one third-party dependency (<c>PackageLoadContext</c> resolves a
    /// package's own assemblies only from its <c>lib/</c> folder, C-MQTT §2) and must be shipped alongside the main
    /// assembly, unlike Modbus's or Simulator's connectors, which have none.</remarks>
    public static string Stage(string contentSource, string assemblyDir, string target, TestKey key) =>
        ConnectorPackage.Stage(contentSource, assemblyDir, target, key, [MainAssembly, "MQTTnet"]);
}
