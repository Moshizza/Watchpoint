using System.Text.Json;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Upgrades;
using Watchpoint.Model.Documents;

namespace Watchpoint.Integrations.Tests;

/// <summary>The settings migrations of a package upgrade (IRT §11, T4.09).</summary>
public sealed class SettingsMigrationTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static SettingsMigrationDoc Migration(string from, string to, params SettingsPatchDoc[] patch)
    {
        SemVersionRange.TryParse(from, out var range).ShouldBeTrue();
        SemVersion.TryParse(to, out var version).ShouldBeTrue();
        return new SettingsMigrationDoc(range!, version!, patch);
    }

    private static string Migrate(IReadOnlyList<SettingsMigrationDoc> migrations, string settings, string from, string to) =>
        SettingsMigrator.Migrate(migrations, Json(settings), SemVersion.Parse(from).Value, SemVersion.Parse(to).Value).Value.GetRawText();

    [Fact]
    public void IRT_U_061_Upgrade_migrates_settings_with_JSON_Patch()
    {
        SettingsMigrationDoc[] migrations =
        [
            Migration("^1.0", "1.2.0",
                new SettingsPatchDoc("test", "/port", Value: Json("80")),
                new SettingsPatchDoc("add", "/endpoint", Value: Json("{}")),
                new SettingsPatchDoc("move", "/endpoint/host", "/host"),
                new SettingsPatchDoc("copy", "/endpoint/port", "/port"),
                new SettingsPatchDoc("remove", "/port"),
                new SettingsPatchDoc("add", "/zones/-", Value: Json("\"c\"")),
                new SettingsPatchDoc("replace", "/zones/0", Value: Json("\"z\"")),
                new SettingsPatchDoc("add", "/a~1b~0c", Value: Json("null"))),
            Migration("^1.0", "2.0.0", new SettingsPatchDoc("move", "/endpoint/address", "/endpoint/host")),
        ];
        const string Old = """{"host":"h","port":80,"zones":["a","b"]}""";

        // Both apply, in order, the second on the result of the first.
        Migrate(migrations, Old, "1.0.0", "2.0.0").ShouldBe("""{"zones":["z","b","c"],"endpoint":{"port":80,"address":"h"},"a/b~c":null}""");
        // Only up to the target version.
        Migrate(migrations, Old, "1.1.0", "1.5.0").ShouldBe("""{"zones":["z","b","c"],"endpoint":{"host":"h","port":80},"a/b~c":null}""");
        // Settings that are already past a migration are not migrated again; a version no range covers neither.
        const string Newer = """{"endpoint":{"host":"h"}}""";
        Migrate(migrations, Newer, "1.2.0", "2.0.0").ShouldBe("""{"endpoint":{"address":"h"}}""");
        Migrate(migrations, Old, "0.9.0", "2.0.0").ShouldBe(Old);
        // Going back runs nothing: the older version checks the settings as they are.
        Migrate(migrations, Old, "2.0.0", "1.0.0").ShouldBe(Old);
    }

    [Theory]
    [InlineData("remove", "/missing", null, null)]
    [InlineData("replace", "/missing", null, "\"s3cret-value\"")]
    [InlineData("add", "/missing/deeper", null, "1")]
    [InlineData("add", "/host/inside", null, "1")]
    [InlineData("add", "/zones/9", null, "1")]
    [InlineData("add", "/zones/01", null, "1")]
    [InlineData("remove", "/zones/-", null, null)]
    [InlineData("move", "/x", "/missing", null)]
    [InlineData("test", "/host", null, "\"other\"")]
    public void IRT_U_094_A_migration_that_does_not_apply_is_refused_without_naming_a_value(string op, string path, string? from, string? value)
    {
        var migrations = new[] { Migration("^1.0", "2.0.0", new SettingsPatchDoc("add", "/added", Value: Json("1")), new SettingsPatchDoc(op, path, from, value is null ? null : Json(value))) };

        var result = SettingsMigrator.Migrate(migrations, Json("""{"host":"s3cret-host","zones":[]}"""), new SemVersion(1, 0, 0), new SemVersion(2, 0, 0));

        result.Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeMigrationFailed);
        result.Error.Args.Keys.ShouldBe(["to", "operation", "op"], ignoreOrder: true);
        string.Join(' ', result.Error.Args.Values).ShouldNotContain("s3cret");
    }

    [Fact]
    public void IRT_U_094_A_migration_cannot_grow_the_settings_without_bound()
    {
        var copies = Enumerable.Range(0, 40).Select(i => new SettingsPatchDoc("copy", $"/c{i}", "/blob")).Prepend(new SettingsPatchDoc("add", "/blob", Value: Json($"\"{new string('x', 8000)}\"")));
        var result = SettingsMigrator.Migrate([Migration("^1.0", "2.0.0", [.. copies])], Json("{}"), new SemVersion(1, 0, 0), new SemVersion(2, 0, 0));

        result.Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeMigrationFailed);
    }
}
