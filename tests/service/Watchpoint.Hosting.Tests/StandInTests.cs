using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>
/// A module that needs a decision of another one has a stand-in until that one is there. In the product every decision about rights and
/// admission is made by the real one (spec RGT §6.1).
/// </summary>
[Trait("layer", "U")]
[Trait("spec", "RGT")]
public sealed partial class StandInTests
{
    /// <summary>The services that decide who may do what, and what may run.</summary>
    private static readonly Type[] _deciders =
    [
        typeof(IPermissionEvaluator), typeof(IRightsEvaluator), typeof(IRightsDelegation), typeof(ICommandAuthorizer), typeof(IConfigurationAuthorizer), typeof(IRegistryWriteAuthorizer),
        typeof(IAlarmAuthorizer), typeof(IAlarmViewerDirectory), typeof(IConnectionAdmission), typeof(ISessionAdmission), typeof(ILicenceGate), typeof(IApiWriteGate),
    ];

    /// <summary>The stand-ins the product may use, by the name of the type, with the reason.</summary>
    private static readonly Dictionary<string, string> _allowed = new()
    {
        ["FallbackRouter"] = "not a stand-in: it sends a critical message that failed on another channel (NOT §5)",
    };

    [GeneratedRegex("^(Fallback|Unrestricted|AllowAll)")]
    private static partial Regex StandIn();

    [GeneratedRegex("(Authorizer|PermissionEvaluator|RightsEvaluator|Admission|Delegation|WriteGate|LicenceGate|ViewerDirectory)$")]
    private static partial Regex Decider();

    [Fact]
    public void RGT_U_135_No_decision_about_rights_or_admission_is_left_to_a_stand_in()
    {
        List<ServiceDescriptor> registered = [];
        using var app = Program.ComposeForInspection(registered.AddRange);

        // What a service gets is the last registration; one made by a factory is only known once it is resolved, as the deciders are below.
        var inUse = registered.Where(d => !d.IsKeyedService).GroupBy(d => d.ServiceType).Select(g => g.Last())
            .Select(d => (Service: d.ServiceType, By: d.ImplementationType ?? d.ImplementationInstance?.GetType()))
            .Concat(_deciders.SelectMany(t => app.Services.GetServices(t).Select(s => (Service: t, By: (Type?)s!.GetType()))))
            .Where(u => u.By is not null)
            .Select(u => (u.Service, By: u.By!.Name))
            .Distinct()
            .ToList();

        _deciders.Except(inUse.Select(u => u.Service)).ShouldBeEmpty("each of them is there");
        inUse.Where(u => StandIn().IsMatch(u.By) && !_allowed.ContainsKey(u.By)).Select(u => $"{u.Service.Name} is {u.By}").ShouldBeEmpty();
        _allowed.Keys.Except(inUse.Select(u => u.By)).ShouldBeEmpty("a stand-in that is gone leaves the list");
        registered.Select(d => d.ServiceType).Distinct()
            .Where(t => t.IsInterface && t.FullName!.StartsWith("Watchpoint.", StringComparison.Ordinal) && Decider().IsMatch(t.Name)).Except(_deciders)
            .Select(t => t.Name).ShouldBeEmpty("a new decider belongs in the list above");
    }
}
