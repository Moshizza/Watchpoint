namespace Watchpoint.ArchitectureTests;

/// <summary>Finds repository-relative paths from the test output folder (ARCH-9…ARCH-11, TST §6, T0.17).</summary>
internal static class RepositoryPaths
{
    public static string Root { get; } = FindRoot();

    /// <summary>The source directory of a <c>Watchpoint.*</c> service module, e.g. <c>src/service/Watchpoint.Registry</c>.</summary>
    public static string ServiceProjectDirectory(string repositoryRoot, string assemblyName) =>
        Path.Combine(repositoryRoot, "src", "service", assemblyName);

    public static string Relative(string repositoryRoot, string path) => Path.GetRelativePath(repositoryRoot, path);

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
