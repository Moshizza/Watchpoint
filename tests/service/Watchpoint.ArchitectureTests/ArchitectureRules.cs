using System.Text.RegularExpressions;
using NetArchTest.Rules;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// The architecture rules of TST §6. Type rules (ARCH-4, ARCH-8) use NetArchTest; reference rules read assembly
/// metadata directly so that matches are exact. Each rule returns its violations (empty when the rule holds).
/// </summary>
internal static partial class ArchitectureRules
{
    public const string Kernel = "Watchpoint.Kernel";
    public const string Host = "Watchpoint.Host";
    public const string IntegrationAbstractions = "Watchpoint.Integration.Abstractions";
    public const string IntegrationSdk = "Watchpoint.Integration.Sdk";
    private const string LoggingAbstractions = "Microsoft.Extensions.Logging.Abstractions";

    private static readonly HashSet<string> _compositionRoots = new(StringComparer.Ordinal)
    {
        Host, "Watchpoint.IntegrationHost", "Watchpoint.ScriptHost", "Watchpoint.Ctl",
    };

    private static readonly string[] _efProviderPrefixes =
    [
        "Npgsql.EntityFrameworkCore.", "Microsoft.EntityFrameworkCore.SqlServer", "Microsoft.EntityFrameworkCore.Sqlite",
        "Microsoft.EntityFrameworkCore.InMemory", "Microsoft.EntityFrameworkCore.Cosmos", "Pomelo.EntityFrameworkCore.", "Oracle.EntityFrameworkCore",
    ];

    /// <summary>Gets whether the assembly is a Watchpoint assembly.</summary>
    public static bool IsWatchpoint(string name) => name.StartsWith("Watchpoint.", StringComparison.Ordinal);

    /// <summary>Gets whether the assembly is a connector package (<c>Watchpoint.Integration.&lt;Name&gt;</c>).</summary>
    public static bool IsConnector(string name) =>
        name.StartsWith("Watchpoint.Integration.", StringComparison.Ordinal)
        && name is not IntegrationAbstractions and not IntegrationSdk and not "Watchpoint.Integration.Testing"
        && !name.EndsWith(".Engine", StringComparison.Ordinal);

    /// <summary>Gets whether the assembly is a service module (discovered by name; contracts and hosts excluded).</summary>
    public static bool IsModule(string name) =>
        IsWatchpoint(name)
        && name != Kernel
        && name != "Watchpoint.Model.Documents"
        && name != "Watchpoint.Licensing.Format" // document model shared with the licensing portal (LIC §3), not a module
        && name != "Watchpoint.Integrations.Loading" // package loading shared by IRT and the integration host (IHO §3), not a module
        && !_compositionRoots.Contains(name)
        && !name.StartsWith("Watchpoint.Integration.", StringComparison.Ordinal)
        && !name.StartsWith("Watchpoint.Analyzers", StringComparison.Ordinal)
        && !name.EndsWith(".Abstractions", StringComparison.Ordinal)
        && !name.EndsWith(".Testing", StringComparison.Ordinal)
        && !name.StartsWith("Watchpoint.Kernel.", StringComparison.Ordinal);

    /// <summary>ARCH-1: <c>Watchpoint.Kernel</c> depends on no other Watchpoint assembly.</summary>
    public static IReadOnlyList<string> Arch1(IReadOnlyList<ArchAssembly> assemblies) =>
        [.. assemblies.Where(a => a.Name == Kernel).SelectMany(a => a.References.Where(IsWatchpoint).Select(r => $"{a.Name} references {r}"))];

    /// <summary>ARCH-2: no assembly depends on <c>Watchpoint.Host</c>.</summary>
    public static IReadOnlyList<string> Arch2(IReadOnlyList<ArchAssembly> assemblies) =>
        [.. assemblies.Where(a => a.References.Contains(Host)).Select(a => $"{a.Name} references {Host}")];

    /// <summary>
    /// ARCH-3: a module uses another module only through types in namespaces ending with <c>.Contracts</c>
    /// (or through that module's <c>.Abstractions</c> assembly, which is not a module).
    /// </summary>
    public static IReadOnlyList<string> Arch3(IReadOnlyList<ArchAssembly> assemblies)
    {
        var modules = assemblies.Select(a => a.Name).Where(IsModule).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. from a in assemblies
               where IsModule(a.Name)
               from t in a.TypeReferences
               where modules.Contains(t.Assembly) && t.Assembly != a.Name && !IsContractNamespace(t.Namespace)
               select $"{a.Name} uses {t}, which is not in a .Contracts namespace",
        ];
    }

    /// <summary>ARCH-4: types in <c>*.Internal</c> namespaces are not public.</summary>
    public static IReadOnlyList<string> Arch4(IReadOnlyList<ArchAssembly> assemblies) =>
        Failing(assemblies, types => types.That().ResideInNamespaceMatching(InternalNamespace().ToString()).ShouldNot().BePublic().GetResult(), "is public in an Internal namespace");

    /// <summary>ARCH-5: only <c>Watchpoint.Storage*</c> (and <c>Watchpoint.MigrationsDesign</c>) reference EF Core provider packages.</summary>
    public static IReadOnlyList<string> Arch5(IReadOnlyList<ArchAssembly> assemblies) =>
    [
        .. from a in assemblies
           where !a.Name.StartsWith("Watchpoint.Storage", StringComparison.Ordinal) && a.Name != "Watchpoint.MigrationsDesign"
           from r in a.References
           where _efProviderPrefixes.Any(p => r.StartsWith(p, StringComparison.Ordinal))
           select $"{a.Name} references EF Core provider {r}",
    ];

    /// <summary>
    /// ARCH-6: <c>Watchpoint.Integration.Abstractions</c> depends only on <c>Watchpoint.Kernel</c>,
    /// <c>Microsoft.Extensions.Logging.Abstractions</c> (INT §2: <c>ILoggerFactory</c> in the connector context) and the BCL.
    /// </summary>
    public static IReadOnlyList<string> Arch6(IReadOnlyList<ArchAssembly> assemblies) =>
    [
        .. from a in assemblies
           where a.Name == IntegrationAbstractions
           from r in a.References
           where r != Kernel && r != LoggingAbstractions && !IsBcl(r)
           select $"{a.Name} references {r}",
    ];

    /// <summary>ARCH-7: connectors reference only Kernel, Integration.Abstractions, Integration.Sdk, and their own Engine among Watchpoint assemblies.</summary>
    public static IReadOnlyList<string> Arch7(IReadOnlyList<ArchAssembly> assemblies) =>
    [
        .. from a in assemblies
           where IsConnector(a.Name)
           from r in a.References
           where IsWatchpoint(r) && r is not Kernel and not IntegrationAbstractions and not IntegrationSdk && r != $"{a.Name}.Engine"
           select $"{a.Name} references {r}",
    ];

    /// <summary>ARCH-8: no type is named <c>*Controller</c> (minimal APIs only).</summary>
    public static IReadOnlyList<string> Arch8(IReadOnlyList<ArchAssembly> assemblies) =>
        Failing(assemblies, types => types.ShouldNot().HaveNameEndingWith("Controller").GetResult(), "is a controller");

    /// <summary>
    /// ARCH-9 (T0.17): every error code literal passed to <c>Error.*</c>/<c>ErrorCode.FromTrusted</c>/<c>.Of</c> in a
    /// module's own source is documented in some module's errors section (a module implementing another module's
    /// contract legitimately returns that module's own codes "as they are", e.g. CMD §13), or is a Kernel common code
    /// (K §5.5).
    /// </summary>
    public static IReadOnlyList<string> Arch9(IReadOnlyList<ArchAssembly> assemblies) => Arch9(assemblies, RepositoryPaths.Root);

    internal static IReadOnlyList<string> Arch9(IReadOnlyList<ArchAssembly> assemblies, string repositoryRoot)
    {
        var specs = ModuleSpec.LoadAll(repositoryRoot);
        var documented = ModuleSpec.AllErrorCodes(specs);
        var common = ModuleSpec.CommonErrorCodes(repositoryRoot);
        var violations = new List<string>();
        foreach (var assembly in assemblies.Where(a => IsModule(a.Name)))
        {
            if (!specs.TryGetValue(assembly.Name, out var spec))
            {
                continue;
            }

            var dir = RepositoryPaths.ServiceProjectDirectory(repositoryRoot, assembly.Name);
            foreach (var literal in SourceLiterals.ScanLiterals(dir, LiteralTargets.ErrorCodeTargets))
            {
                if (literal.Value is null || documented.Contains(literal.Value) || common.Contains(literal.Value))
                {
                    continue;
                }

                violations.Add($"{assembly.Name}: {RepositoryPaths.Relative(repositoryRoot, literal.File)}:{literal.Line} " +
                    $"emits undocumented error code '{literal.Value}' (not in {spec.SpecFile} or any other spec)");
            }
        }

        return violations;
    }

    /// <summary>
    /// ARCH-10 (T0.17): every <c>LoggerMessage</c> event id of a module lies in its spec's declared range and appears
    /// in its spec's observability table.
    /// </summary>
    public static IReadOnlyList<string> Arch10(IReadOnlyList<ArchAssembly> assemblies) => Arch10(assemblies, RepositoryPaths.Root);

    internal static IReadOnlyList<string> Arch10(IReadOnlyList<ArchAssembly> assemblies, string repositoryRoot)
    {
        var specs = ModuleSpec.LoadAll(repositoryRoot);
        var violations = new List<string>();
        foreach (var assembly in assemblies.Where(a => IsModule(a.Name)))
        {
            if (!specs.TryGetValue(assembly.Name, out var spec))
            {
                continue;
            }

            var dir = RepositoryPaths.ServiceProjectDirectory(repositoryRoot, assembly.Name);
            foreach (var evt in LoggerMessageEvents.Scan(dir))
            {
                var inRange = spec.EventIdRange is { } range && evt.EventId >= range.Min && evt.EventId <= range.Max;
                var documented = !spec.HasDiscreteObservabilityTable || spec.ObservabilityEventIds.Contains(evt.EventId);
                if (inRange && documented)
                {
                    continue;
                }

                var problem = !inRange ? "is outside its spec's declared range" : "is not listed in its spec's observability table";
                violations.Add($"{assembly.Name}: {RepositoryPaths.Relative(repositoryRoot, evt.File)}:{evt.Line} " +
                    $"LoggerMessage event id {evt.EventId} {problem} ({spec.SpecFile})");
            }
        }

        return violations;
    }

    /// <summary>
    /// ARCH-11 (T0.17, D6): every <c>RequirePermission(…)</c>/<c>PermissionCode.FromTrusted(…)</c> literal is a code of
    /// RGT §4.1 or one of its documented <c>family.*</c> prefixes.
    /// </summary>
    public static IReadOnlyList<string> Arch11(IReadOnlyList<ArchAssembly> assemblies) => Arch11(assemblies, RepositoryPaths.Root);

    internal static IReadOnlyList<string> Arch11(IReadOnlyList<ArchAssembly> assemblies, string repositoryRoot)
    {
        var rgtText = File.ReadAllText(Path.Combine(repositoryRoot, "Architecture", "specs", "RGT-rights.md"));
        var (exact, prefixes) = SpecText.PermissionCodes(SpecText.Section(rgtText, "permission catalogue"));
        var violations = new List<string>();
        foreach (var assembly in assemblies.Where(a => IsModule(a.Name)))
        {
            var dir = RepositoryPaths.ServiceProjectDirectory(repositoryRoot, assembly.Name);
            foreach (var literal in SourceLiterals.ScanLiterals(dir, LiteralTargets.PermissionCodeTargets))
            {
                if (literal is { Value: null, Within: "PermissionFor" })
                {
                    // An object type's permissions (CFG §4) are written out: one put together at run time was unknown for months (#402).
                    violations.Add($"{assembly.Name}: {RepositoryPaths.Relative(repositoryRoot, literal.File)}:{literal.Line} " +
                        "names the permission of an object type in a way this test cannot read: write the code out");
                    continue;
                }

                if (literal.Value is null || exact.Contains(literal.Value) || prefixes.Any(p => literal.Value.StartsWith(p + ".", StringComparison.Ordinal)))
                {
                    continue;
                }

                violations.Add($"{assembly.Name}: {RepositoryPaths.Relative(repositoryRoot, literal.File)}:{literal.Line} " +
                    $"requires unknown permission code '{literal.Value}' (not in RGT §4.1)");
            }
        }

        return violations;
    }

    private static bool IsContractNamespace(string ns) =>
        ns.EndsWith(".Contracts", StringComparison.Ordinal) || ns.Contains(".Contracts.", StringComparison.Ordinal);

    private static bool IsBcl(string reference) =>
        reference is "System" or "mscorlib" or "netstandard"
        || reference.StartsWith("System.", StringComparison.Ordinal)
        || reference.StartsWith("Microsoft.Win32.", StringComparison.Ordinal);

    private static List<string> Failing(IReadOnlyList<ArchAssembly> assemblies, Func<Types, TestResult> rule, string problem)
    {
        var violations = new List<string>();
        foreach (var assembly in assemblies)
        {
            var result = rule(Types.FromFile(assembly.Path));
            if (!result.IsSuccessful)
            {
                violations.AddRange(result.FailingTypeNames.Select(t => $"{assembly.Name}: {t} {problem}"));
            }
        }

        return violations;
    }

    [GeneratedRegex(@"\.Internal(\.|$)")]
    private static partial Regex InternalNamespace();
}
