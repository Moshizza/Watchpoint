using System.Globalization;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.State;

/// <summary>STA ↔ MOD (integration matrix §2.7): the overall state STA keeps is the one MOD's evaluator computes.</summary>
[Trait("layer", "C")]
[Trait("spec", "STA")]
public sealed class StaModContractTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Table-driven from MOD's own standard library: for every standard device type, one device with no value, one per
    /// code of each enumerated property, one per value of each boolean property with severities, and, for a type that
    /// declares measurement thresholds, a value in each band. The values go through the real pipeline ingest (PIP
    /// validation and conversion) into STA; STA's summary must equal MOD's evaluator on the same values and attributes.
    /// </summary>
    [Fact]
    public async Task X_STA_MOD_C_001_Overall_state_per_standard_type_equals_the_model_evaluator()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_STA_MOD_C_001_Overall_state_per_standard_type_equals_the_model_evaluator), Ct,
            new ContractNodeOptions { Seed = false });
        var registry = node.Get<IRegistryReader>();
        var catalog = node.Get<ITypeCatalog>();
        var evaluator = node.Get<IStateSummaryEvaluator>();
        var states = node.Get<IStateReader>();
        await node.ApplyAsync(new RegistryChange.UpdateSite(registry.Site with { Name = LocalizedName.Of("Contract"), DefaultTimezone = "UTC" }),
            new RegistryChange.UpsertLocation(new Location(LocationId.New(), null, LocalizedName.Of("Root"), LocationKind.Site, string.Empty, 0, null, null, null, 0, 0)));
        var connection = ConnectionId.New();
        var server = Builders.Server(registry.Root(), connection);
        await node.ApplyAsync(new RegistryChange.UpsertServer(server));

        var types = catalog.List(new TypeQuery(Role: TypeRole.Device, Source: "standard"))
            .GroupBy(t => t.Ref.Id)
            .Select(g => g.MaxBy(t => t.Ref.Version)!)
            .ToList();
        types.Count.ShouldBeGreaterThan(5, "the standard library is loaded");
        var cases = types.SelectMany(Cases).ToList();
        foreach (var chunk in cases.Chunk(1000))
        {
            await node.ApplyAsync([.. chunk.Select(c => new RegistryChange.UpsertDevice(c.Device with { ServerId = server.Id, LocationId = registry.Root() }))]);
        }

        var observations = cases.SelectMany(c => c.Values.Select(v => new Observation
        {
            Id = Guid.CreateVersion7(),
            Kind = ObservationKind.Property,
            Device = c.Device.Id,
            Property = v.Key,
            Value = v.Value,
            Connection = connection,
        })).ToList();
        foreach (var batch in observations.Chunk(IngestLimits.MaxBatchSize))
        {
            var ingested = await node.Get<IObservationIngest>().IngestAsync(batch, Ct);
            ingested.Rejected.ShouldBeEmpty(string.Join(", ", ingested.Rejected.Take(5).Select(r => r.Error.Code.Value)));
        }

        var last = await node.Get<IEventLogReader>().GetLastSequenceAsync(Ct);
        await Eventually.UntilAsync(() => states.CurrentSequence >= last, TestTimeouts.Container, "STA applied every record", ct: Ct);

        var mismatches = new List<string>();
        foreach (var c in cases)
        {
            var state = states.Get(c.Device.Id.Value);
            state.IsSuccess.ShouldBeTrue($"{c.Name}: no state");
            var view = new ValuesView(c.Values);
            var expected = evaluator.Evaluate(c.Type, view, new DeviceFlags(false, false), c.Device.Attributes, null);
            var actual = state.Value.Summary;
            if (actual.State != expected.State || actual.UnderlyingState != expected.UnderlyingState || actual.Cause != expected.Cause)
            {
                mismatches.Add($"{c.Name}: STA {actual.State}/{actual.UnderlyingState}/{actual.Cause}, MOD {expected.State}/{expected.UnderlyingState}/{expected.Cause}");
            }
        }

        mismatches.ShouldBeEmpty();
        cases.Select(c => evaluator.Evaluate(c.Type, new ValuesView(c.Values), new DeviceFlags(false, false), c.Device.Attributes, null).State).Distinct().Count()
            .ShouldBeGreaterThan(3, "the value sets cover several overall states");
    }

    private static IEnumerable<ValueCase> Cases(DeviceTypeDefinition type)
    {
        var name = type.Ref.Id.Value;
        yield return Case(type, $"{name} (no value)", []);
        foreach (var (path, property) in type.Properties.OrderBy(p => p.Key.ToString(), StringComparer.Ordinal))
        {
            if (property.ValueType == "enum")
            {
                foreach (var code in property.EnumValues)
                {
                    yield return Case(type, $"{name} {path}={code.Code}", [new(path, WpValue.Enum(code.Code))]);
                }
            }
            else if (property.ValueType == "boolean" && property.BooleanSeverity is not null)
            {
                yield return Case(type, $"{name} {path}=true", [new(path, WpValue.Bool(true))]);
                yield return Case(type, $"{name} {path}=false", [new(path, WpValue.Bool(false))]);
            }
        }

        if (type.Attributes.RawElement.TryGetProperty("properties", out var declared) && declared.TryGetProperty("alarmAbove", out _)
            && type.Properties.FirstOrDefault(p => p.Value.ValueType is "decimal" or "integer") is { Key: { } measured })
        {
            var thresholds = new Dictionary<string, WpValue>
            {
                ["warningAbove"] = WpValue.Decimal(50m),
                ["alarmAbove"] = WpValue.Decimal(100m),
                ["warningBelow"] = WpValue.Decimal(-50m),
                ["alarmBelow"] = WpValue.Decimal(-100m),
            };
            foreach (var value in new[] { -150m, -60m, 0m, 60m, 150m })
            {
                yield return Case(type, $"{name} {measured}={value.ToString(CultureInfo.InvariantCulture)}",
                    [new(measured, type.Properties[measured].ValueType == "integer" ? WpValue.Int((long)value) : WpValue.Decimal(value))], thresholds);
            }
        }
    }

    private static ValueCase Case(DeviceTypeDefinition type, string name, KeyValuePair<PropertyPath, WpValue>[] values, Dictionary<string, WpValue>? attributes = null) =>
        new(name, type, Builders.Device(ServerId.New(), LocationId.New(), type.Ref.Id.Value, typeVersion: type.Ref.Version.ToString(), attributes: attributes),
            values.ToDictionary());

    private sealed record ValueCase(string Name, DeviceTypeDefinition Type, Device Device, IReadOnlyDictionary<PropertyPath, WpValue> Values);

    private sealed class ValuesView(IReadOnlyDictionary<PropertyPath, WpValue> values) : IDeviceStateView
    {
        public bool TryGet(PropertyPath path, out PropertyValueView value)
        {
            if (values.TryGetValue(path, out var v))
            {
                value = new PropertyValueView(v, Quality.Good);
                return true;
            }

            value = default;
            return false;
        }
    }
}
