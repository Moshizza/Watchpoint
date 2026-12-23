using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// ARCH-13 (T1.25e): a subscription of a live topic derives from <c>LiveSubscription&lt;T&gt;</c>, which keeps deltas and
/// snapshots in order (API §8.4). One that implements <c>ILiveSubscription</c> itself can lose an update without any test
/// noticing.
/// </summary>
internal static class LiveOrderRule
{
    private const string Interface = "ILiveSubscription";

    /// <summary>
    /// The base itself, and the subscriptions that keep the order in their own way: those of the state change feed (resume and
    /// recount per batch, STA §6.5) and the event journal (one channel and one sequence per subscription, EVT §8).
    /// </summary>
    private static readonly HashSet<string> _own = new(StringComparer.Ordinal)
    {
        "Watchpoint.Api: LiveSubscription",
        "Watchpoint.State: DevicesTopic.Subscription",
        "Watchpoint.State: AggregatesTopic.Subscription",
        "Watchpoint.Events: EventsLiveTopic.Subscription",
    };

    public static IReadOnlyList<string> Violations(IReadOnlyList<ArchAssembly> assemblies) =>
    [
        .. assemblies.SelectMany(Implementations).Where(t => !_own.Contains(t))
            .Select(t => $"{t} implements {Interface} itself; derive from LiveSubscription<T> (API §8.4)"),
    ];

    /// <summary>The types that name the interface in their own declaration (a derived type does not).</summary>
    internal static IReadOnlyList<string> Implementations(ArchAssembly assembly)
    {
        using var stream = File.OpenRead(assembly.Path);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        return
        [
            .. md.TypeDefinitions.Select(md.GetTypeDefinition)
                .Where(t => t.GetInterfaceImplementations().Any(i => InterfaceName(md, md.GetInterfaceImplementation(i).Interface) == Interface))
                .Select(t => $"{assembly.Name}: {Name(md, t)}"),
        ];
    }

    private static string? InterfaceName(MetadataReader md, EntityHandle handle) => handle.Kind switch
    {
        HandleKind.TypeReference => md.GetString(md.GetTypeReference((TypeReferenceHandle)handle).Name),
        HandleKind.TypeDefinition => md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)handle).Name),
        _ => null,
    };

    private static string Name(MetadataReader md, TypeDefinition type) =>
        type.GetDeclaringType() is { IsNil: false } outer ? $"{Name(md, md.GetTypeDefinition(outer))}.{md.GetString(type.Name)}" : md.GetString(type.Name);
}
