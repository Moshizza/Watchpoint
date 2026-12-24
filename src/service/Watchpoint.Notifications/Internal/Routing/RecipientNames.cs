using System.Text.Json.Nodes;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Notifications.Internal.Templates;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Notifications.Internal.Routing;

/// <summary>
/// Puts names in the place of the ids that a request carries (spec NOT §6.2), for one recipient, when the message is written: no message, custom
/// template or webhook ever sees an id of a user, group or location here. A user reads the names of the locations <c>operate.devices.view</c>
/// covers, and "other locations" for the rest; contacts and ad-hoc addresses were chosen by a configurator and read all of them (§4 step 4).
/// Whoever gets the message may read who acted.
/// </summary>
/// <param name="user">The display name of a user, or <see langword="null"/>.</param>
/// <param name="group">The name of a user group, or <see langword="null"/>.</param>
/// <param name="path">A location after its ancestors, or empty when it does not exist.</param>
/// <param name="rights">The rights evaluator.</param>
/// <param name="phrases">The neutral texts.</param>
/// <param name="time">The clock.</param>
internal sealed class RecipientNames(
    Func<UserId, string?> user,
    Func<UserGroupId, LocalizedName?> group,
    Func<LocationId, IReadOnlyList<(LocationId Id, LocalizedName Name)>> path,
    IRightsEvaluator rights,
    DefaultTemplates phrases,
    TimeProvider time)
{
    /// <summary>The permission that shows a location (REG §11).</summary>
    public const string LocationPermission = "operate.devices.view";

    /// <summary>Request fields with ids; they never reach a template.</summary>
    public const string StartedById = "startedById", LocationIds = "locationIds", OwnerUserId = "ownerUserId", OwnerGroupId = "ownerGroupId";

    /// <summary>Replaces the ids in the model of a message.</summary>
    /// <param name="model">The model.</param>
    /// <param name="recipient">The recipient.</param>
    /// <param name="culture">The culture of the message.</param>
    public void Apply(JsonObject model, ResolvedRecipient recipient, string culture)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(recipient);
        if (model["maintenance"] is JsonObject maintenance)
        {
            if (Take(maintenance, StartedById) is { } by)
            {
                maintenance["startedBy"] = user(UserId.From(by)) ?? phrases.Neutral(culture).UnknownUser;
            }

            if (maintenance[LocationIds] is JsonArray locations)
            {
                maintenance["scope"] = Locations([.. locations.Select(l => LocationId.From(l!.GetValue<Guid>()))], recipient, culture);
                maintenance.Remove(LocationIds);
            }
            else if (maintenance["scope"] is null)
            {
                maintenance["scope"] = model["site"]?["name"]?.GetValue<string>();
            }
        }

        if (model["alarm"] is JsonObject alarm)
        {
            if (Take(alarm, OwnerUserId) is { } owner)
            {
                alarm["owner"] = user(UserId.From(owner)) ?? phrases.Neutral(culture).UnknownUser;
            }

            if (Take(alarm, OwnerGroupId) is { } owners)
            {
                alarm["owner"] = group(UserGroupId.From(owners))?.Resolve(culture) ?? phrases.Neutral(culture).UnknownGroup;
            }
        }
    }

    private static Guid? Take(JsonObject from, string field)
    {
        var value = from[field]?.GetValue<Guid>();
        from.Remove(field);
        return value;
    }

    /// <summary>The locations the recipient may see, each after the ancestors they may see, then one text for all the others.</summary>
    private string Locations(IReadOnlyList<LocationId> ids, ResolvedRecipient recipient, string culture)
    {
        var scope = recipient.User is { } reader ? rights.GetVisibleScope(reader, PermissionCode.FromTrusted(LocationPermission), time.GetUtcNow()) : null;
        bool Sees(LocationId id) => scope is null || scope.ContainsLocation(id);
        var names = new List<string>();
        foreach (var id in ids.Where(Sees))
        {
            var steps = path(id).Where(l => Sees(l.Id)).Select(l => l.Name.Resolve(culture)).ToList();
            if (steps.Count > 0)
            {
                names.Add(string.Join(" / ", steps));
            }
        }

        if (names.Count < ids.Count)
        {
            names.Add(names.Count == 0 ? phrases.Neutral(culture).PartOfTheSite : phrases.Neutral(culture).OtherLocations);
        }

        return string.Join(", ", names);
    }
}
