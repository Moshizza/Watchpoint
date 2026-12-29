using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using Shouldly;
using Xunit;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// The whole live topic catalogue (API §8.5, §8.6): every topic states how an open subscription follows the loss of a right.
/// A new topic fails here until it is put in one of the three groups.
/// </summary>
public sealed class LiveTopicRightsTests
{
    /// <summary>A permission, and the hub ends the subscription when it is lost; <c>automationRuns</c> and <c>automationTasks</c> also ask with every item they send.</summary>
    private static readonly string[] _endedByTheHub = ["automationRuns", "automationTasks", "connections", "health", "hosts", "videoExports"];

    /// <summary>The topic narrows what it sends to the user's rights.</summary>
    private static readonly string[] _filteredByRights = ["aggregates", "alarms", "devices", "events", "synoptics"];

    /// <summary>
    /// No permission of the topic: <c>approvals</c>, <c>commandGroups</c>, <c>commands</c> and <c>drafts</c> ask with every item
    /// they send; <c>jobs</c> are the user's own (an administrator: all); <c>popups</c> asks before every message; <c>system</c> is for everyone.
    /// </summary>
    private static readonly string[] _noTopicPermission = ["approvals", "commandGroups", "commands", "drafts", "jobs", "popups", "system"];

    [Fact]
    public void API_U_074_Every_live_topic_states_how_it_follows_a_lost_right()
    {
        var topics = Topics().Select(Declared).ToList();

        Names(topics.Where(t => t.Permission is not null && !t.FiltersByRights)).ShouldBe(_endedByTheHub);
        Names(topics.Where(t => t.FiltersByRights)).ShouldBe(_filteredByRights);
        Names(topics.Where(t => t.Permission is null && !t.FiltersByRights)).ShouldBe(_noTopicPermission);
    }

    private static List<string> Names(IEnumerable<(string Name, object? Permission, bool FiltersByRights)> topics) =>
        [.. topics.Select(t => t.Name).Order(StringComparer.Ordinal)];

    /// <summary>What a topic says of itself; its properties are constants, so it needs no constructor arguments.</summary>
    private static (string Name, object? Permission, bool FiltersByRights) Declared(Type type)
    {
        var topic = RuntimeHelpers.GetUninitializedObject(type);
        var contract = type.GetInterfaces().Single(i => i.Name == "ILiveTopic");
        object? Read(string property) => contract.GetProperty(property)!.GetValue(topic);
        return ((string)Read("Name")!, Read("Permission"), (bool)Read("FiltersByRights")!);
    }

    private static IEnumerable<Type> Topics()
    {
        foreach (var assembly in SolutionAssemblies.All)
        {
            using var stream = File.OpenRead(assembly.Path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata || !References(pe.GetMetadataReader(), "Watchpoint.Api"))
            {
                continue;
            }

            foreach (var type in Assembly.LoadFrom(assembly.Path).GetTypes()
                .Where(t => t is { IsClass: true, IsAbstract: false } && t.GetInterfaces().Any(i => i.FullName == "Watchpoint.Api.Contracts.Live.ILiveTopic")))
            {
                yield return type;
            }
        }
    }

    private static bool References(MetadataReader md, string name) =>
        md.GetString(md.GetAssemblyDefinition().Name) == name || md.AssemblyReferences.Any(r => md.GetString(md.GetAssemblyReference(r).Name) == name);
}
