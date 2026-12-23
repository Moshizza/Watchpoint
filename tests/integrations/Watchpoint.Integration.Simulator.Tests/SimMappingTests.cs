using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Simulator.Mapping;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Simulator.Tests;

public sealed class SimMappingTests
{
    [Fact]
    public void SIM_U_037_A_list_payload_value_maps_to_a_list()
    {
        var value = SimMapping.ToWpValue(new List<string> { "zone-001-01", "zone-001-02" });

        value.AsList().ShouldBe([WpValue.String("zone-001-01"), WpValue.String("zone-001-02")]);
    }

    [Fact]
    public void SIM_U_038_A_JSON_array_payload_value_maps_to_a_list()
    {
        var value = SimMapping.ToWpValue(JsonSerializer.SerializeToElement(new List<string> { "zone-001-01", "zone-001-02" }));

        value.AsList().ShouldBe([WpValue.String("zone-001-01"), WpValue.String("zone-001-02")]);
    }
}
