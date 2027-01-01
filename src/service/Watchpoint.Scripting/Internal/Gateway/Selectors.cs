using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>Reads a <c>DeviceSelector</c> of the script API into a query that finds only what the identity sees.</summary>
internal sealed class Selectors(SiteNames names, ITypeCatalog types)
{
    /// <summary>Reads a selector that fits its schema.</summary>
    /// <param name="selector">The selector.</param>
    /// <param name="sight">What the identity sees.</param>
    /// <returns>The query; an error for a name the site does not have, and for a selector that names nothing.</returns>
    public Result<DeviceQuery> Read(JsonElement selector, IVisibleScope sight)
    {
        ArgumentNullException.ThrowIfNull(sight);
        if (!selector.EnumerateObject().Any())
        {
            return Error.Validation(Contracts.ScriptErrors.ApiInvalidArguments, [CommonErrors.RequiredAt("/0")]);
        }

        Error? error = null;
        var query = new DeviceQuery(
            LocationsSubtree: List("locations", e => names.Location(e.GetString()!, sight)),
            Types: List("types", e => Type(e.GetString()!)),
            Categories: List("categories", e => Enum.TryParse<Category>(e.GetString(), ignoreCase: true, out var category) ? category : (Result<Category>)SiteNames.NotFound(e.GetString()!)),
            TagsAll: List("tagsAll", e => names.Tag(e.GetString()!)),
            TagsAny: List("tagsAny", e => names.Tag(e.GetString()!)),
            Text: selector.TryGetProperty("text", out var text) ? text.GetString() : null,
            Within: sight.IsEverything ? null : sight.Devices,
            Ids: List("devices", e => names.Device(e, sight).Map(d => d.Id)));
        return error is null ? query : error;

        List<T>? List<T>(string member, Func<JsonElement, Result<T>> read)
        {
            if (error is not null || !selector.TryGetProperty(member, out var entries))
            {
                return null;
            }

            if (entries.GetArrayLength() == 0)
            {
                // To the registry an empty list is no condition: it would find everything.
                error = Error.Validation(Contracts.ScriptErrors.ApiInvalidArguments, [CommonErrors.RequiredAt("/0/" + member)]);
                return null;
            }

            List<T> all = [];
            foreach (var entry in entries.EnumerateArray())
            {
                if (!read(entry).TryGetValue(out var one, out error))
                {
                    return null;
                }

                all.Add(one);
            }

            return all;
        }
    }

    private Result<TypeId> Type(string text) =>
        TypeId.Parse(text).TryGetValue(out var type, out _) && types.List(new TypeQuery()).Any(t => t.IsA(type)) ? type : SiteNames.NotFound(text);
}
