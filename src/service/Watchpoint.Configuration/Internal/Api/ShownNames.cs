using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Watchpoint.Api.Contracts;
using Watchpoint.Configuration.Contracts;

namespace Watchpoint.Configuration.Internal.Api;

/// <summary>The name of an object an answer holds the id of; <c>deleted</c> when it is gone (spec CFG §7.5).</summary>
internal sealed record ObjectNameDto(string Name, bool Deleted);

/// <summary>The names that go with documents shown to somebody: those of the documents themselves and of the objects they refer to.</summary>
internal static class ShownNames
{
    /// <summary>Finds the names, by object id. What the reader may not see is absent.</summary>
    /// <param name="http">The request of the reader.</param>
    /// <param name="types">The object types.</param>
    /// <param name="names">The names of what is not among the documents.</param>
    /// <param name="documents">The documents the reader is shown; of several states of one object the first gives its name.</param>
    /// <returns>The names.</returns>
    public static async Task<IReadOnlyDictionary<Guid, ObjectNameDto>> OfAsync(
        HttpContext http, IConfigObjectTypeRegistry types, IConfigObjectNames names, IEnumerable<(ConfigObjectRef Ref, JsonElement? Content)> documents)
    {
        var language = http.CurrentUser().Language;
        var known = new Dictionary<Guid, ObjectNameDto>();
        var others = new HashSet<ConfigObjectRef>();
        foreach (var (reference, content) in documents)
        {
            if (types.Find(reference.Type) is not { } type)
            {
                continue;
            }

            others.Add(reference);
            if (content is { ValueKind: JsonValueKind.Object } document)
            {
                others.UnionWith(type.GetReferences(document));
                others.UnionWith(type.GetSoftReferences(document));
                if (type.NameOf(document) is { } name)
                {
                    known.TryAdd(reference.Id, new ObjectNameDto(name.Resolve(language), Deleted: false));
                }
            }
        }

        others.RemoveWhere(o => known.ContainsKey(o.Id));
        foreach (var (reference, name) in await names.ResolveAsync(http.CurrentUser().UserId, language, others, http.RequestAborted).ConfigureAwait(false))
        {
            known.TryAdd(reference.Id, new ObjectNameDto(name.Name, name.Deleted));
        }

        return known;
    }
}
