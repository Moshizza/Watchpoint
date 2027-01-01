using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;
using Xunit;

namespace Watchpoint.ArchitectureTests;

/// <summary>The rules detect violations: fixture assemblies are compiled in memory and written to a temporary folder.</summary>
[Trait("layer", "I")]
[Trait("spec", "TST")]
public sealed class RuleViolationTests : IDisposable
{
    private static readonly MetadataReference[] _bcl =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "netstandard.dll")
            .Select(p => MetadataReference.CreateFromFile(p)),
    ];

    private readonly string _directory = Directory.CreateTempSubdirectory("wp-arch-").FullName;
    private readonly List<string> _fixtureRoots = [];

    [Fact]
    public void TST_I_009_ARCH_3_detects_a_violation()
    {
        var provider = Compile("Watchpoint.FixtureProvider", """
            namespace Watchpoint.FixtureProvider.Internal { public sealed class Helper { public static int Value() => 1; } }
            namespace Watchpoint.FixtureProvider.Contracts { public interface IProviderApi { int Get(); } }
            """);
        var offender = Compile("Watchpoint.FixtureOffender", """
            namespace Watchpoint.FixtureOffender { public static class UsesInternals { public static int Get() => Watchpoint.FixtureProvider.Internal.Helper.Value(); } }
            """, provider);
        var compliant = Compile("Watchpoint.FixtureCompliant", """
            namespace Watchpoint.FixtureCompliant { public sealed class UsesContract(Watchpoint.FixtureProvider.Contracts.IProviderApi api) { public int Get() => api.Get(); } }
            """, provider);
        var assemblies = new[] { provider, offender, compliant }.Select(c => ArchAssembly.Read(c.Path)).ToList();

        var violations = ArchitectureRules.Arch3(assemblies);

        var violation = violations.ShouldHaveSingleItem();
        violation.ShouldStartWith("Watchpoint.FixtureOffender uses Watchpoint.FixtureProvider.Internal.Helper");
        ArchitectureRules.Arch4(assemblies).ShouldHaveSingleItem().ShouldContain("Watchpoint.FixtureProvider.Internal.Helper");
    }

    [Fact]
    public void TST_I_009_ARCH_14_detects_a_violation()
    {
        var offender = Compile("Watchpoint.FixtureLive", """
            namespace Watchpoint.FixtureLive
            {
                public interface ILiveSubscription { }
                public abstract class LiveSubscription : ILiveSubscription { }
                public sealed class GoodTopic { private sealed class Subscription : LiveSubscription { } }
                public sealed class BadTopic { private sealed class Subscription : ILiveSubscription { } }
            }
            """);

        LiveOrderRule.Violations([ArchAssembly.Read(offender.Path)]).Where(v => v.Contains("Topic", StringComparison.Ordinal))
            .ShouldHaveSingleItem().ShouldStartWith("Watchpoint.FixtureLive: BadTopic.Subscription implements ILiveSubscription itself");
    }

    [Fact]
    public void TST_I_009_ARCH_9_detects_a_violation()
    {
        var root = FixtureRepository("""
            ## 9. Errors

            `fixture.thing.not_found`
            """);
        WriteFixtureSource(root, """
            using Watchpoint.Kernel.Results;
            namespace Watchpoint.Fixture;
            internal static class Uses
            {
                public static Error Known() => Error.NotFound("fixture.thing.not_found");
                public static Error Unknown() => Error.NotFound("fixture.thing.not_documented");
            }
            """);

        var violations = ArchitectureRules.Arch9(FixtureAssemblies(), root);

        violations.ShouldHaveSingleItem().ShouldContain("fixture.thing.not_documented");
    }

    [Fact]
    public void TST_I_009_ARCH_13_detects_a_violation()
    {
        var root = FixtureRepository("## 9. Errors");
        WriteFixtureSource(root, """
            namespace Watchpoint.Fixture;
            internal sealed record Shift(string Name, string? ShiftCalendar);
            """);

        CalendarRule.Violations(FixtureAssemblies(), root).ShouldHaveSingleItem().ShouldContain("ShiftCalendar");

        WriteFixtureSource(root, """
            namespace Watchpoint.Fixture;
            internal sealed record Shift(string Name, string? ShiftCalendar);
            internal sealed class ShiftCalendars : Watchpoint.Scheduling.Contracts.ICalendarReferenceProvider;
            """);
        CalendarRule.Violations(FixtureAssemblies(), root).ShouldBeEmpty();
    }

    [Fact]
    public void TST_I_009_ARCH_15_detects_a_violation()
    {
        var root = FixtureRepository("## 9. Errors");
        var dir = Path.Combine(root, "src", "service", "Watchpoint.Fixture", "Migrations");
        Directory.CreateDirectory(dir);
        void Write(string up) => File.WriteAllText(Path.Combine(dir, "20270101000000_Fixture.cs"), $$"""
            void Up(MigrationBuilder migrationBuilder) { {{up}} }
            void Down(MigrationBuilder migrationBuilder) { migrationBuilder.DropColumn(name: "a", table: "t"); }
            """);

        foreach (var bad in new[]
        {
            "migrationBuilder.DropColumn(name: \"a\", table: \"t\");", "migrationBuilder.RenameColumn(\"a\", \"t\", \"b\");", "migrationBuilder.AlterColumn<int>(\"a\", \"t\");",
            "migrationBuilder.Sql(\"alter table t drop column a\");", "migrationBuilder.AddColumn<int>(name: \"a\", table: \"t\", nullable: false);",
        })
        {
            Write(bad);
            MigrationRule.Violations(root).ShouldHaveSingleItem(bad);
        }

        Write("migrationBuilder.AddColumn<int>(name: \"a\", table: \"t\", nullable: false, defaultValue: 0); migrationBuilder.DropIndex(\"i\");");
        MigrationRule.Violations(root).ShouldBeEmpty();
    }

    [Fact]
    public void TST_I_010_ARCH_10_detects_a_violation()
    {
        var root = FixtureRepository("""
            ## 9. Errors

            ## 10. Observability

            | EventId | Level | Message |
            |---|---|---|
            | 9001 | Information | Known |

            event ids 9000-9099
            """);
        WriteFixtureSource(root, """
            using Microsoft.Extensions.Logging;
            namespace Watchpoint.Fixture;
            internal static partial class FixtureLog
            {
                [LoggerMessage(EventId = 9001, Level = LogLevel.Information, Message = "Known")]
                public static partial void Known(ILogger logger);

                [LoggerMessage(EventId = 9999, Level = LogLevel.Information, Message = "Out of range")]
                public static partial void OutOfRange(ILogger logger);
            }
            """);

        var violations = ArchitectureRules.Arch10(FixtureAssemblies(), root);

        violations.ShouldHaveSingleItem().ShouldContain("9999");
    }

    [Fact]
    public void TST_I_011_ARCH_11_detects_a_violation()
    {
        var root = FixtureRepository("""
            ## 9. Errors
            ## 10. Observability
            """);
        File.WriteAllText(Path.Combine(root, "Architecture", "specs", "RGT-rights.md"), """
            # RGT — Rights

            | | |
            |---|---|
            | Projects | `src/service/Watchpoint.Rights` |

            ## 4. Permission catalogue

            ### 4.1 Catalogue v1

            | Family | Codes |
            |---|---|
            | fixture | `fixture.known.view` (Devices) |
            """);
        WriteFixtureSource(root, """
            namespace Watchpoint.Fixture;
            internal static class Uses
            {
                public static void Known(Builder builder) => builder.RequirePermission("fixture.known.view");
                public static void Unknown(Builder builder) => builder.RequirePermission("fixture.unknown.view");
            }
            internal sealed class Builder;
            internal static class Extensions
            {
                public static void RequirePermission(this Builder builder, string permission) { }
            }
            """);

        var violations = ArchitectureRules.Arch11(FixtureAssemblies(), root);

        violations.ShouldHaveSingleItem().ShouldContain("fixture.unknown.view");
    }

    [Fact]
    public void TST_I_011_ARCH_11_reads_every_branch_and_refuses_an_object_type_permission_it_cannot_read()
    {
        var root = FixtureRepository("""
            ## 9. Errors
            ## 10. Observability
            """);
        File.WriteAllText(Path.Combine(root, "Architecture", "specs", "RGT-rights.md"), """
            # RGT — Rights

            | | |
            |---|---|
            | Projects | `src/service/Watchpoint.Rights` |

            ## 4. Permission catalogue

            ### 4.1 Catalogue v1

            | Family | Codes |
            |---|---|
            | fixture | `fixture.known.view` (Devices) |
            """);
        WriteFixtureSource(root, """
            namespace Watchpoint.Fixture;
            internal sealed class Type
            {
                public object PermissionFor(int access) => PermissionCode.FromTrusted(access switch { 0 => "fixture.known.view", _ => access > 1 ? "fixture.unknown.edit" : "fixture.known.view" });
            }
            internal sealed class Built(string prefix)
            {
                public object PermissionFor(int access) => PermissionCode.FromTrusted($"{prefix}.{access}");
                public object Generated(int access) => PermissionCode.FromTrusted($"{prefix}.{access}");
            }
            internal static class PermissionCode
            {
                public static object FromTrusted(string code) => code;
            }
            """);

        var violations = ArchitectureRules.Arch11(FixtureAssemblies(), root);

        violations.Count.ShouldBe(2);
        violations.ShouldContain(v => v.Contains("fixture.unknown.edit"));
        violations.ShouldContain(v => v.Contains("write the code out"));
    }

    [Fact]
    public void TST_I_009_ARCH_12_detects_a_violation()
    {
        var root = Directory.CreateTempSubdirectory("wp-arch-repo-").FullName;
        _fixtureRoots.Add(root);
        var dir = Path.Combine(root, "tests", "service", "Watchpoint.Fixture.Tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Harness.cs"), """
            using Microsoft.EntityFrameworkCore;
            namespace Watchpoint.Fixture.Tests;
            internal static class Harness
            {
                public static DbContextOptions Tracks(string cs) => new DbContextOptionsBuilder().UseSqlite(cs).Options;
                public static DbContextOptions Matches(string cs) =>
                    new DbContextOptionsBuilder().UseSqlite(cs).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options;
            }
            """);

        var violation = TrackingRule.Violations(root).ShouldHaveSingleItem();
        violation.ShouldStartWith(Path.Combine("tests", "service", "Watchpoint.Fixture.Tests", "Harness.cs") + ":5 calls UseSqlite");
    }

    [Fact]
    public void TST_I_009_ARCH_16_detects_a_violation()
    {
        var root = FixtureRepository(string.Empty);
        WriteFixtureSource(root, """
            namespace Watchpoint.Fixture;
            /// <summary>Not a use: IStateReader.</summary>
            internal sealed class Harmless;
            internal sealed class Exporter(IStateReader states)
            {
                public object Read() => states;
            }
            """);

        StateReadersRule.Violations(root).ShouldHaveSingleItem().ShouldStartWith("Watchpoint.Fixture: Exporter reads values of properties");
    }

    private static IReadOnlyList<ArchAssembly> FixtureAssemblies() => [new("Watchpoint.Fixture", "unused", [], [])];

    private string FixtureRepository(string errorsAndObservability)
    {
        var root = Directory.CreateTempSubdirectory("wp-arch-repo-").FullName;
        _fixtureRoots.Add(root);
        Directory.CreateDirectory(Path.Combine(root, "Architecture", "specs"));
        File.WriteAllText(Path.Combine(root, "Architecture", "specs", "TEST-fixture.md"), $"""
            # TEST — Fixture

            | | |
            |---|---|
            | Projects | `src/service/Watchpoint.Fixture` |

            {errorsAndObservability}
            """);
        return root;
    }

    private static void WriteFixtureSource(string root, string source)
    {
        var dir = Path.Combine(root, "src", "service", "Watchpoint.Fixture");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Fixture.cs"), source);
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
        foreach (var root in _fixtureRoots)
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private (string Path, MetadataReference Reference) Compile(string name, string source, params (string Path, MetadataReference Reference)[] references)
    {
        var compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source)],
            [.. _bcl, .. references.Select(r => r.Reference)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(_directory, name + ".dll");
        var result = compilation.Emit(path);
        result.Success.ShouldBeTrue(string.Join(Environment.NewLine, result.Diagnostics));
        return (path, MetadataReference.CreateFromFile(path));
    }
}
