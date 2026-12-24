using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using MessagePack;
using MessagePack.Resolvers;
using Shouldly;
using Xunit;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// Every type a live topic sends has a MessagePack form (spec API §8.3; T9.05h). A topic lists its types in
/// <c>ItemTypes</c> and the hub refuses any other, so a new topic cannot send a type this test has not seen.
/// </summary>
public sealed class LiveTopicItemTests
{
    [Fact]
    public void API_U_083_Every_type_a_live_topic_sends_can_be_serialized()
    {
        var topics = Topics().ToList();
        topics.Count.ShouldBeGreaterThan(10);

        var faults = new List<string>();
        foreach (var topic in topics)
        {
            var contract = topic.GetInterfaces().Single(i => i.Name == "ILiveTopic");
            var types = (IReadOnlyList<Type>)contract.GetProperty("ItemTypes")!.GetValue(RuntimeHelpers.GetUninitializedObject(topic))!;
            types.ShouldNotBeEmpty(topic.Name);
            var seen = new HashSet<Type>();
            foreach (var type in types)
            {
                Check(type, $"{topic.Name}: {type.Name}", seen, faults);
            }
        }

        faults.ShouldBeEmpty();
    }

    // The serializer of the hub builds a formatter per type and only meets a missing one when a value arrives, so the
    // members are followed here.
    private static void Check(Type type, string path, HashSet<Type> seen, List<string> faults)
    {
        if (!seen.Add(type))
        {
            return;
        }

        if (!HasFormatter(type))
        {
            faults.Add($"{path} has no MessagePack form");
            return;
        }

        foreach (var argument in type.IsArray ? [type.GetElementType()!] : type.GetGenericArguments())
        {
            Check(argument, $"{path}<{argument.Name}>", seen, faults);
        }

        if (type.GetCustomAttribute<MessagePackObjectAttribute>() is null)
        {
            return;
        }

        foreach (var property in type.GetProperties().Where(p => p.GetCustomAttribute<KeyAttribute>() is not null))
        {
            Check(property.PropertyType, $"{path}.{property.Name}", seen, faults);
        }
    }

    private static bool HasFormatter(Type type)
    {
        try
        {
            return StandardResolver.Instance.GetFormatterDynamic(type) is not null;
        }
        catch (Exception e) when (e is MessagePackSerializationException or TypeInitializationException or TargetInvocationException)
        {
            return false;
        }
    }

    private static IEnumerable<Type> Topics()
    {
        foreach (var assembly in SolutionAssemblies.All)
        {
            using var stream = File.OpenRead(assembly.Path);
            using var pe = new PEReader(stream);
            var md = pe.GetMetadataReader();
            if (md.GetString(md.GetAssemblyDefinition().Name) != "Watchpoint.Api"
                && !md.AssemblyReferences.Any(r => md.GetString(md.GetAssemblyReference(r).Name) == "Watchpoint.Api"))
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
}
