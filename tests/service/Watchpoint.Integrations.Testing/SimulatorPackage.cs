namespace Watchpoint.Integrations.Testing;

/// <summary>
/// Stages the simulator package (spec C-SIM §3) the way <c>wppack</c> will: the build output of
/// <c>Watchpoint.Integration.Simulator</c> (manifest, types, i18n, settings, docs, assemblies with the deps.json),
/// a <c>files</c> list with SHA-256 hashes, and a signature. Shared contract assemblies are not shipped.
/// </summary>
public static class SimulatorPackage
{
    /// <summary>The package id.</summary>
    public const string Id = "watchpoint.integration.simulator";

    private static readonly string[] _privateAssemblies = ["Watchpoint.Integration.Simulator", "Watchpoint.Integration.Simulator.Engine"];

    /// <summary>Writes the package as an unpacked folder.</summary>
    /// <param name="buildOutput">Folder holding the simulator's build output (its <c>manifest.json</c> and assemblies).</param>
    /// <param name="target">The folder to write (created).</param>
    /// <param name="key">The signing key.</param>
    /// <returns><paramref name="target"/>.</returns>
    /// <remarks>Only for a build output that holds no other connector: every connector copies a <c>manifest.json</c> there,
    /// and the last one wins. Otherwise use <see cref="Stage(string, string, string, TestKey)"/>.</remarks>
    public static string Stage(string buildOutput, string target, TestKey key) =>
        Stage(buildOutput, buildOutput, target, key);

    /// <summary>Writes the package as an unpacked folder, from a build output that may be shared with other connectors.</summary>
    /// <param name="contentSource">The simulator's own project source directory (its <c>manifest.json</c>, content folders).</param>
    /// <param name="assemblyDir">Folder holding the built assemblies (may be shared with other connectors).</param>
    /// <param name="target">The folder to write (created).</param>
    /// <param name="key">The signing key.</param>
    /// <returns><paramref name="target"/>.</returns>
    public static string Stage(string contentSource, string assemblyDir, string target, TestKey key) =>
        ConnectorPackage.Stage(contentSource, assemblyDir, target, key, _privateAssemblies);
}
