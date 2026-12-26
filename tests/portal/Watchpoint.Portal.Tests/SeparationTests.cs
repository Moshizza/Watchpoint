using System.Xml.Linq;
using Shouldly;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>The portal and the product share one project, and nothing of the portal is shipped to a site (spec LPT §3).</summary>
public sealed class SeparationTests
{
    private static readonly string _root = Root();

    [Fact]
    public void LPT_U_084_The_portal_and_the_product_share_the_licence_format_only()
    {
        var projects = Directory.EnumerateFiles(_root, "*.csproj", SearchOption.AllDirectories)
            .Select(file => (Path: Relative(file), References: XDocument.Load(file).Descendants("ProjectReference").Select(r => Relative(Path.Combine(Path.GetDirectoryName(file)!, r.Attribute("Include")!.Value.Replace('\\', '/')))).ToList()))
            .ToList();
        projects.ShouldContain(p => IsPortal(p.Path));
        projects.ShouldContain(p => !IsPortal(p.Path));
        foreach (var (path, references) in projects)
        {
            references.ShouldAllBe(r => IsPortal(r) == IsPortal(path) || (IsPortal(path) && r == "src/service/Watchpoint.Licensing.Format/Watchpoint.Licensing.Format.csproj"), path);
        }
    }

    [Fact]
    public void LPT_U_085_Nothing_that_is_shipped_to_a_site_names_the_portal_s_folder()
    {
        var files = Directory.EnumerateFiles(Path.Combine(_root, "deploy"), "*", SearchOption.AllDirectories)
            .Append(Path.Combine(_root, "src", "service", "Watchpoint.slnx")).ToList();
        files.Count.ShouldBeGreaterThan(5);
        files.ShouldAllBe(file => !File.ReadAllText(file).Contains("src/portal") && !File.ReadAllText(file).Contains("Watchpoint.Portal"));
    }

    private static bool IsPortal(string path) => path.StartsWith("src/portal/", StringComparison.Ordinal) || path.StartsWith("tests/portal/", StringComparison.Ordinal);

    private static string Relative(string path) => Path.GetRelativePath(_root, Path.GetFullPath(path)).Replace('\\', '/');

    internal static string Root()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder!.FullName, "Directory.Packages.props")))
        {
            folder = folder.Parent;
        }

        return folder.FullName;
    }
}
