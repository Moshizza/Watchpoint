using System.Text.Json;
using Shouldly;
using Watchpoint.Licensing.Format;
using Xunit;

namespace Watchpoint.Licensing.Tests;

/// <summary>What a licence can hold has a text on the licence page (spec LIC §11).</summary>
public sealed class LicenceTextTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("fr")]
    [InlineData("ar")]
    [Trait("layer", "U")]
    [Trait("spec", "LIC")]
    public void LIC_U_340_Every_licence_model_has_its_text(string culture)
    {
        using var bundle = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "src", "ui", "packages", "i18n", "locales", culture, "app.json")));
        var texts = bundle.RootElement.GetProperty("config").GetProperty("licence").GetProperty("models");

        Enum.GetNames<LicenceModelKind>().Select(JsonNamingPolicy.CamelCase.ConvertName)
            .Where(kind => !texts.TryGetProperty(kind, out var text) || string.IsNullOrWhiteSpace(text.GetString())).ShouldBeEmpty();
    }

    private static string Root()
    {
        // From the test output folder (CallerFilePath is path-mapped in CI builds).
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Directory.Packages.props")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root not found from " + AppContext.BaseDirectory);
    }
}
