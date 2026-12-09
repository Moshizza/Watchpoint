using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Integration.Snmp.Profiles;
using Watchpoint.Wptypes;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests;

public sealed class SnmpPackageTests
{
    private static readonly string[] _cultures = ["en", "fr", "ar"];

    internal static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }

    private static string PackageDir => Path.Combine(RepoRoot(), "src", "integrations", "Watchpoint.Integration.Snmp");

    private static string Stage()
    {
        var staged = Directory.CreateTempSubdirectory("wppack-snmp-").FullName;
        foreach (var sub in new[] { "types", "capabilities", "i18n", "settings", "docs", "profiles", "mibs" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(PackageDir, sub), "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(staged, sub, Path.GetRelativePath(Path.Combine(PackageDir, sub), file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, true);
            }
        }

        var assembly = typeof(SnmpConnector).Assembly.Location;
        Directory.CreateDirectory(Path.Combine(staged, "lib"));
        File.Copy(assembly, Path.Combine(staged, "lib", Path.GetFileName(assembly)), true);

        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(PackageDir, "manifest.json")))!.AsObject();
        var files = new JsonArray();
        foreach (var file in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
        {
            files.Add(new JsonObject
            {
                ["path"] = Path.GetRelativePath(staged, file).Replace('\\', '/'),
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))),
            });
        }

        manifest["files"] = files;
        File.WriteAllText(Path.Combine(staged, "manifest.json"), manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return staged;
    }

    private static bool HasKey(JsonElement bundle, string key)
    {
        var node = bundle;
        foreach (var segment in key.Split('.'))
        {
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(segment, out node))
            {
                return false;
            }
        }

        return node.ValueKind == JsonValueKind.String && node.GetString()!.Length > 0;
    }

    private static IEnumerable<string> Leaves(JsonElement node, string prefix)
    {
        foreach (var property in node.EnumerateObject())
        {
            var key = prefix.Length == 0 ? property.Name : prefix + "." + property.Name;
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var leaf in Leaves(property.Value, key))
                {
                    yield return leaf;
                }
            }
            else
            {
                yield return key;
            }
        }
    }

    [Fact]
    public void SNMP_U_022_Manifest_types_and_translations_validate_with_wptypes()
    {
        var staged = Stage();
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = WptypesCli.Run(["validate", staged, "--with", Path.Combine(RepoRoot(), "types"), "--strict-i18n"], output, error);
            exit.ShouldBe(0, output.ToString() + error.ToString());
        }
        finally
        {
            Directory.Delete(staged, true);
        }
    }

    [Fact]
    public void SNMP_U_022_Translations_cover_the_same_keys_messages_settings_and_errors_in_en_fr_ar()
    {
        var bundles = _cultures.ToDictionary(c => c, c => JsonDocument.Parse(File.ReadAllText(Path.Combine(PackageDir, "i18n", c + ".json"))).RootElement);
        var english = Leaves(bundles["en"], string.Empty).Order().ToList();
        foreach (var culture in _cultures.Skip(1))
        {
            Leaves(bundles[culture], string.Empty).Order().ToList().ShouldBe(english, culture);
        }

        const string package = "packages.watchpoint.integration.snmp.";
        var required = SnmpMessages.All.Select(k => package + k)
            .Concat(new[]
            {
                SnmpConnector.ProfileUnknownCode, SnmpConnector.UnknownAgentCode, SnmpConnector.UnknownActionCode, SnmpConnector.OidUnresolvedCode,
                SnmpConnector.InvalidValueCode, SnmpSettingsParser.CredentialsUnknownCode, SnmpSettingsParser.VersionMismatchCode,
                SnmpSettingsParser.UserRequiredCode, SnmpSettingsParser.PrivWithoutAuthCode, SnmpSettingsParser.InvalidSourceCode,
                SnmpSettingsParser.TimeoutNotBelowIntervalCode, ProfileLoader.MibMissingCode, ProfileLoader.OidUnresolvedCode, ProfileLoader.TypeUnknownCode,
                ProfileLoader.PropertyUnknownCode, ProfileLoader.AttributeUnknownCode, ProfileLoader.EventUnknownCode, ProfileLoader.CommandUnknownCode,
                ProfileLoader.DeviceUnknownCode, ProfileLoader.FilterInvalidCode, ProfileLoader.TemplateInvalidCode, ProfileLoader.MapInvalidCode,
                ProfileLoader.TargetRequiredCode,
            }.Select(code => package + "errors." + code))
            .Concat(SettingsFields().Select(f => package + "settings." + f + ".label"))
            .ToList();
        foreach (var culture in _cultures)
        {
            required.Where(k => !HasKey(bundles[culture], k)).ShouldBeEmpty(culture);
        }
    }

    private static SortedSet<string> SettingsFields()
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(PackageDir, "settings", "snmp.settings.json")));
        var names = new SortedSet<string>(StringComparer.Ordinal);
        void Walk(JsonElement node)
        {
            foreach (var container in new[] { "properties" })
            {
                if (node.TryGetProperty(container, out var properties))
                {
                    foreach (var property in properties.EnumerateObject())
                    {
                        names.Add(property.Name);
                        Walk(property.Value);
                    }
                }
            }

            if (node.TryGetProperty("x-wp-items", out var items))
            {
                Walk(items);
            }
        }

        Walk(schema.RootElement);
        return names;
    }
}
