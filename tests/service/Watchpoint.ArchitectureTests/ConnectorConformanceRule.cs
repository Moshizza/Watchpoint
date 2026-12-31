using Shouldly;
using Xunit;

namespace Watchpoint.ArchitectureTests;

/// <summary>The rules every connector must keep (spec INT §12) are only worth something when every package is tested for them.</summary>
public sealed class ConnectorConformanceRule
{
    [Fact]
    public void INT_U_054_Every_connector_package_runs_the_conformance_tests()
    {
        var packages = Directory.EnumerateDirectories(Path.Combine(RepositoryPaths.Root, "src", "integrations"))
            .Where(folder => File.Exists(Path.Combine(folder, "manifest.json"))).Select(folder => Path.GetFileName(folder)!).ToList();
        packages.Count.ShouldBeGreaterThanOrEqualTo(5);
        packages.Where(name => !RunsThem(Path.Combine(RepositoryPaths.Root, "tests", "integrations", name + ".Tests"))).ShouldBeEmpty();
    }

    private static bool RunsThem(string tests) => Directory.Exists(tests)
        && Directory.EnumerateFiles(tests, "*.cs").Any(file => File.ReadAllText(file).Contains(": ConnectorConformanceTests<", StringComparison.Ordinal));
}
