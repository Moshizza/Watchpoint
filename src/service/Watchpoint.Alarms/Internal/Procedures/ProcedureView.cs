using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Alarms.Internal.Procedures;

/// <summary>The contact a Call step reaches when its <c>contactSource</c> is <c>location</c> (ALM §12, ALM-U-093).</summary>
/// <param name="LocationId">The location the contact comes from.</param>
/// <param name="Name">The location's name.</param>
/// <param name="Address">Its address.</param>
/// <param name="Phone">Its phone number, when the site directory has one.</param>
internal sealed record LocationContact(Guid LocationId, string Name, string? Address, string? Phone);

/// <summary>Resolves the contact of a device's location: the nearest location (the device's, then its ancestors) that has one.</summary>
internal interface IAlarmContactDirectory
{
    /// <summary>Resolves the contact for a device.</summary>
    /// <param name="device">The device.</param>
    /// <returns>The contact, or <see langword="null"/> (system alarm, unknown device).</returns>
    LocationContact? ForDevice(DeviceId device);
}

/// <summary>
/// Contacts from REG locations. REG locations carry a name and an address but no phone yet: the nearest location with an address wins,
/// else the device's own location; <see cref="LocationContact.Phone"/> stays empty until REG adds one.
/// </summary>
/// <param name="registry">The registry.</param>
internal sealed class RegistryContactDirectory(IRegistryReader registry) : IAlarmContactDirectory
{
    /// <inheritdoc/>
    public LocationContact? ForDevice(DeviceId device)
    {
        if (!registry.GetDevice(device).TryGetValue(out var d, out _) || !registry.GetLocation(d.LocationId).TryGetValue(out var own, out _))
        {
            return null;
        }

        // GetAncestors lists the ancestors from the nearest; the device's location comes first.
        var chain = new List<Location> { own };
        chain.AddRange(registry.GetAncestors(d.LocationId));
        var chosen = chain.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.Address)) ?? own;
        return new LocationContact(chosen.Id.Value, chosen.Name.ToString(), chosen.Address, null);
    }
}

/// <summary>The procedure part of <c>GET /api/v1/alarms/{id}</c> (UI contract UIO §9.1): the version the alarm was raised with, camelCase kinds.</summary>
/// <param name="Id">The procedure.</param>
/// <param name="Name">Its name.</param>
/// <param name="Steps">The steps.</param>
/// <param name="Version">The version.</param>
internal sealed record ProcedureDto(Guid Id, LocalizedName Name, IReadOnlyList<ProcedureStepDto> Steps, long Version)
{
    /// <summary>Builds the view of a procedure for an alarm; Call steps from the location get the resolved <c>contact</c>.</summary>
    /// <param name="procedure">The procedure version.</param>
    /// <param name="alarm">The alarm.</param>
    /// <param name="contacts">The contact directory.</param>
    /// <returns>The view.</returns>
    public static ProcedureDto For(Procedure procedure, Alarm alarm, IAlarmContactDirectory? contacts)
    {
        ArgumentNullException.ThrowIfNull(procedure);
        ArgumentNullException.ThrowIfNull(alarm);
        LocationContact? contact = null;
        var looked = false;
        var steps = procedure.Steps.Select(s =>
        {
            var parameters = s.Parameters;
            if (s.Kind == ProcedureStepKind.Call && parameters is { ValueKind: JsonValueKind.Object } p
                && p.TryGetProperty("contactSource", out var source) && source.ValueKind == JsonValueKind.String && source.GetString() == "location")
            {
                if (!looked)
                {
                    contact = alarm.Source.Device is { } device ? contacts?.ForDevice(device) : null;
                    looked = true;
                }

                if (contact is not null)
                {
                    var node = JsonNode.Parse(p.GetRawText())!.AsObject();
                    node["contact"] = JsonSerializer.SerializeToNode(new Dictionary<string, object?>
                    {
                        ["locationId"] = contact.LocationId.ToString(),
                        ["name"] = contact.Name,
                        ["address"] = contact.Address,
                        ["phone"] = contact.Phone,
                    }, Lifecycle.AlarmJson.Info<Dictionary<string, object?>>());
                    if (contact.Phone is not null && !node.ContainsKey("phone"))
                    {
                        node["phone"] = contact.Phone;
                    }

                    parameters = JsonSerializer.SerializeToElement(node, Lifecycle.AlarmJson.Info<JsonNode>());
                }
            }

            return new ProcedureStepDto(s.Id, Camel(s.Kind), s.Label, s.Mandatory, parameters, s.Branches);
        }).ToList();
        return new ProcedureDto(procedure.Id.Value, procedure.Name, steps, procedure.Version);
    }

    private static string Camel(ProcedureStepKind kind) => char.ToLowerInvariant(kind.ToString()[0]) + kind.ToString()[1..];
}

/// <summary>A step in <see cref="ProcedureDto"/>.</summary>
/// <param name="Id">The step id.</param>
/// <param name="Kind">The kind, camelCase.</param>
/// <param name="Label">The label.</param>
/// <param name="Mandatory">Whether it is mandatory.</param>
/// <param name="Parameters">The parameters (Call steps from the location carry the resolved <c>contact</c>).</param>
/// <param name="Branches">The branches.</param>
internal sealed record ProcedureStepDto(string Id, string Kind, LocalizedName Label, bool Mandatory, JsonElement? Parameters, IReadOnlyList<Branch>? Branches);
