using System.Reflection;
using System.Text.Json;
using Google.Protobuf.Reflection;
using Shouldly;
using Watchpoint.IntegrationHost;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Protobuf;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>What the host program may depend on, the stability of the link protocol and host grouping (IHO §4, §5, §6.1).</summary>
public sealed class HostContractTests
{
    private static readonly string[] _hostWatchpointReferences =
    [
        "Watchpoint.Integration.Abstractions", "Watchpoint.Integration.Sdk", "Watchpoint.Integrations.Loading", "Watchpoint.Kernel", "Watchpoint.Kernel.Protobuf",
    ];

    private static readonly string[] _loadingWatchpointReferences =
    [
        "Watchpoint.Integration.Abstractions", "Watchpoint.Integration.Sdk", "Watchpoint.Kernel", "Watchpoint.Kernel.Protobuf",
    ];

    private static readonly string[] _forbiddenPrefixes = ["Microsoft.AspNetCore", "Microsoft.EntityFrameworkCore", "Npgsql", "Microsoft.Extensions.Hosting"];

    [Fact]
    public void IHO_U_001_Host_program_references_only_the_contract_loading_and_kernel()
    {
        var host = References(typeof(HostSession).Assembly);
        host.Where(n => n.StartsWith("Watchpoint.", StringComparison.Ordinal)).ShouldBeSubsetOf(_hostWatchpointReferences);
        host.ShouldNotContain(n => _forbiddenPrefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal)), "the host carries no web stack, storage or node modules");

        var loading = References(typeof(ConnectorFeatures).Assembly);
        loading.Where(n => n.StartsWith("Watchpoint.", StringComparison.Ordinal)).ShouldBeSubsetOf(_loadingWatchpointReferences);
        loading.ShouldNotContain(n => _forbiddenPrefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal)));
    }

    [Fact]
    public void IHO_U_002_Protocol_keeps_every_published_message_field_and_enum_value()
    {
        var published = FileDescriptorSet.Parser.ParseFrom(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "descriptors", "integration_host.pb")));
        var current = new[] { IntegrationHostReflection.Descriptor, ValuesReflection.Descriptor }
            .Select(d => FileDescriptorProto.Parser.ParseFrom(d.SerializedData))
            .ToDictionary(f => f.Name, StringComparer.Ordinal);
        published.File.Select(f => f.Name).ShouldBe(["values.proto", "integration_host.proto"], ignoreOrder: true);

        List<string> breaks = [];
        foreach (var file in published.File)
        {
            var now = current[file.Name];
            file.Package.ShouldBe(now.Package);
            CompareMessages(file.Package, file.MessageType, now.MessageType, breaks);
            CompareEnums(file.Package, file.EnumType, now.EnumType, breaks);
            foreach (var service in file.Service)
            {
                var methods = now.Service.SingleOrDefault(s => s.Name == service.Name)?.Method.ToDictionary(m => m.Name, StringComparer.Ordinal);
                foreach (var method in service.Method)
                {
                    if (methods?.GetValueOrDefault(method.Name) is not { } m || m.InputType != method.InputType || m.OutputType != method.OutputType
                        || m.ClientStreaming != method.ClientStreaming || m.ServerStreaming != method.ServerStreaming)
                    {
                        breaks.Add($"rpc {service.Name}.{method.Name} changed or removed");
                    }
                }
            }
        }

        breaks.ShouldBeEmpty();
    }

    [Fact]
    public void IHO_U_002_Compatibility_check_detects_a_renumbered_field()
    {
        var published = FileDescriptorProto.Parser.ParseFrom(IntegrationHostReflection.Descriptor.SerializedData);
        var changed = published.Clone();
        var hello = changed.MessageType.Single(m => m.Name == "Hello");
        hello.Field.Single(f => f.Name == "host_id").Number = 99;
        changed.MessageType.Single(m => m.Name == "Welcome").Field.Remove(changed.MessageType.Single(m => m.Name == "Welcome").Field.Single(f => f.Name == "resumed"));

        List<string> breaks = [];
        CompareMessages(published.Package, published.MessageType, changed.MessageType, breaks);

        breaks.ShouldBe(["watchpoint.host.v1.Hello.host_id (1) changed or removed", "watchpoint.host.v1.Welcome.resumed (6) changed or removed"], ignoreOrder: true);
    }

    [Theory]
    [InlineData(null, null, "pkg:vendor.test@1.0.0")]
    [InlineData("perPackage", null, "pkg:vendor.test@1.0.0")]
    [InlineData("perConnection", null, "conn:0196a1b2-0000-7000-8000-000000000001")]
    [InlineData("named", " cameras ", "grp:cameras")]
    [InlineData("named", "", "pkg:vendor.test@1.0.0")]
    [InlineData("whatever", null, "pkg:vendor.test@1.0.0")]
    public void IHO_U_016_Grouping_keys(string? grouping, string? name, string expected)
    {
        var settings = new Dictionary<string, object?> { ["host"] = "10.0.0.1" };
        if (grouping is not null)
        {
            settings[IsolationGroups.GroupSetting] = grouping;
        }

        if (name is not null)
        {
            settings[IsolationGroups.NameSetting] = name;
        }

        var spec = HostHarness.Spec(Guid.Parse("0196a1b2-0000-7000-8000-000000000001"), settings: JsonSerializer.SerializeToElement(settings));

        IsolationGroups.KeyOf(spec).ShouldBe(expected);
    }

    [Fact]
    public async Task IHO_U_016_Connections_share_a_host_by_group_key()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await HostHarness.StartAsync(_ => new ProbeConnector());
        var perConnection = JsonSerializer.SerializeToElement(new Dictionary<string, string> { [IsolationGroups.GroupSetting] = "perConnection" });
        List<Integration.Abstractions.IConnector> connectors =
        [
            harness.Connector(HostHarness.Spec()), harness.Connector(HostHarness.Spec()), harness.Connector(HostHarness.Spec(package: "vendor.other")),
            harness.Connector(HostHarness.Spec(settings: perConnection)),
        ];
        List<Integration.Testing.Fakes.TestConnectorContext> contexts = [];
        try
        {
            foreach (var connector in connectors)
            {
                var context = HostHarness.Context();
                contexts.Add(context);
                (await connector.InitializeAsync(context, ct)).IsSuccess.ShouldBeTrue();
            }

            harness.Launcher.Launches.Count.ShouldBe(3, "two connections of one package share a host; another package and a perConnection one get their own");
            harness.Manager.Hosts.Select(h => h.Key[..5]).Order().ShouldBe(["conn:", "pkg:v", "pkg:v"]);
            harness.Manager.Hosts.Single(h => h.Key == "pkg:vendor.test@1.0.0").Session!.InstanceCount.ShouldBe(2);
        }
        finally
        {
            foreach (var connector in connectors)
            {
                await connector.DisposeAsync();
            }

            contexts.ForEach(c => c.Dispose());
        }
    }

    private static string[] References(Assembly assembly) => [.. assembly.GetReferencedAssemblies().Select(a => a.Name!)];

    private static void CompareMessages(string scope, IEnumerable<DescriptorProto> published, IEnumerable<DescriptorProto> current, List<string> breaks)
    {
        var now = current.ToDictionary(m => m.Name, StringComparer.Ordinal);
        foreach (var message in published)
        {
            var name = $"{scope}.{message.Name}";
            if (!now.TryGetValue(message.Name, out var match))
            {
                breaks.Add($"{name} removed");
                continue;
            }

            var fields = match.Field.ToDictionary(f => f.Number);
            foreach (var field in message.Field)
            {
                if (!fields.TryGetValue(field.Number, out var f) || f.Name != field.Name || f.Type != field.Type || f.TypeName != field.TypeName || f.Label != field.Label
                    || f.HasOneofIndex != field.HasOneofIndex)
                {
                    breaks.Add($"{name}.{field.Name} ({field.Number}) changed or removed");
                }
            }

            CompareMessages(name, message.NestedType, match.NestedType, breaks);
            CompareEnums(name, message.EnumType, match.EnumType, breaks);
        }
    }

    private static void CompareEnums(string scope, IEnumerable<EnumDescriptorProto> published, IEnumerable<EnumDescriptorProto> current, List<string> breaks)
    {
        var now = current.ToDictionary(e => e.Name, StringComparer.Ordinal);
        foreach (var e in published)
        {
            var values = now.GetValueOrDefault(e.Name)?.Value.ToDictionary(v => v.Number);
            foreach (var value in e.Value)
            {
                if (values?.GetValueOrDefault(value.Number)?.Name != value.Name)
                {
                    breaks.Add($"{scope}.{e.Name}.{value.Name} ({value.Number}) changed or removed");
                }
            }
        }
    }
}
