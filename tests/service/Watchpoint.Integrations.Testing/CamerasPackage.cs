namespace Watchpoint.Integrations.Testing;

/// <summary>Stages the package of the IP cameras (spec C-RTSP) like <see cref="SimulatorPackage"/>.</summary>
public static class CamerasPackage
{
    /// <summary>The package id.</summary>
    public const string Id = "watchpoint.integration.cameras";

    private const string Assembly = "Watchpoint.Integration.Cameras";

    /// <summary>Writes the package as an unpacked folder, from the connector's own build output: that of a test holds the files of one connector only.</summary>
    /// <param name="repository">The root of the repository.</param>
    /// <param name="target">The folder to write (created).</param>
    /// <param name="key">The signing key.</param>
    /// <returns><paramref name="target"/>.</returns>
    public static string Stage(string repository, string target, TestKey key)
    {
        var source = Path.Combine(repository, "src", "integrations", Assembly);

        // bin/<configuration>/<framework>, as of the test that runs.
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        return ConnectorPackage.Stage(source, Path.Combine(source, "bin", output.Parent!.Name, output.Name), target, key, [Assembly]);
    }
}
