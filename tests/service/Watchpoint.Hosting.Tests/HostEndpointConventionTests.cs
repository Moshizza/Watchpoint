using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Host;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>Every module's endpoints, composed as the host composes them, pass the API conventions (API §5.1).</summary>
public sealed class HostEndpointConventionTests
{
    [Fact]
    public void API_U_030_Every_host_endpoint_has_one_guard_and_a_unique_operation_id()
    {
        using var app = Program.ComposeForInspection();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).ToList();
        ApiConventions.Check(endpoints).ShouldBeEmpty();
        endpoints.OfType<RouteEndpoint>().Count(e => e.RoutePattern.RawText!.StartsWith("/api/", StringComparison.Ordinal)).ShouldBeGreaterThan(40);
    }

    /// <summary>What a session that may be revoked can still read (IDN §6.2): adding an endpoint here is a decision.</summary>
    [Fact]
    public void IDN_U_169_The_reads_of_the_operation_side_are_a_fixed_list()
    {
        using var app = Program.ComposeForInspection();
        var marked = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints)
            .Where(e => e.Metadata.GetMetadata<OperationReadMarker>() is not null)
            .Select(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName);
        marked.ShouldBe(
            [
                "Alarms_Counters", "Alarms_Get", "Alarms_List", "Auth_GetMe", "AutomationRuns_Get", "AutomationRuns_List", "AutomationScreens_Get", "AutomationTasks_List", "Automations_List", "Commands_Available", "Commands_Get", "Commands_GetGroup", "Commands_List",
                "Devices_GetDevice", "Devices_ListChildren", "Devices_ListDevices", "Devices_ListLinks", "Events_Get", "Events_Query", "Events_Types", "Health_Get", "Health_ItemHistory",
                "Locations_GetLocation", "Locations_ListLocations", "Rights_MyPermissions", "Servers_GetServer", "Servers_ListServers", "Site_GetSite",
                "States_GetAggregates", "States_GetDeviceState", "States_GetStates", "States_QueryStates", "Synoptics_ForDevice", "Synoptics_ForLocation", "Synoptics_Get", "Synoptics_List",
                "Synoptics_Symbols", "Synoptics_Thumbnail", "Synoptics_Tile", "Synoptics_Tiles", "Synoptics_WebAddresses",
                "Tags_ListTagFamilies", "Tags_ListTags",
                "Types_GetCapability", "Types_GetSymbol", "Types_GetType", "Types_ListTypes", "Video_GetCapabilities", "Video_RequestLive",
            ],
            ignoreOrder: true);
        ((IEndpointRouteBuilder)app).ServiceProvider.GetServices<ILiveTopic>().Where(t => t.OperationRead).Select(t => t.Name)
            .ShouldBe(["aggregates", "alarms", "approvals", "automationRuns", "automationTasks", "commandGroups", "commands", "devices", "events", "health", "popups", "synoptics", "system"], ignoreOrder: true);
    }

    /// <summary>Endpoints without sign-in that show something only a right gives: refused while sessions or rights are unconfirmed.</summary>
    [Fact]
    public void API_U_097_The_endpoints_that_carry_their_own_right_are_a_fixed_list()
    {
        using var app = Program.ComposeForInspection();
        ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints)
            .Where(e => e.Metadata.GetMetadata<OwnRightMarker>() is not null)
            .Select(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName)
            .ShouldBe(["Files_Download"]);
    }

    [Fact]
    public void API_U_076_No_endpoint_takes_a_large_body_without_sign_in()
    {
        using var app = Program.ComposeForInspection();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();

        // Connectors' callbacks carry their own authentication and their own limit (IRT §8); nothing else may.
        var larger = endpoints.Where(e => ApiConventions.UnauthenticatedBodyLimit(e) > 64 * 1024).Select(e => e.RoutePattern.RawText).ToList();
        larger.ShouldBe(["/integrations/{connectionId:guid}/{**path}"]);
        endpoints.ShouldAllBe(e => ApiConventions.UnauthenticatedBodyLimit(e) <= 1024 * 1024);
    }
}
