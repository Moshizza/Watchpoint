using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Publish;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Internal.Versions;

/// <summary>Names from the live documents, and those of deleted objects from the last version that touched them (spec CFG §7.5).</summary>
internal sealed class ConfigObjectNames(IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer, IPublishStore? versions = null) : IConfigObjectNames
{
    public async Task<IReadOnlyDictionary<ConfigObjectRef, ConfigObjectName>> ResolveAsync(
        UserId reader, string language, IReadOnlyCollection<ConfigObjectRef> objects, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(objects);
        var named = objects.Distinct().ToDictionary(o => o, o => types.Find(o.Type)?.NamedBy(o.Id) ?? o);
        var names = new Dictionary<ConfigObjectRef, ConfigObjectName>();
        var gone = new List<ConfigObjectRef>();
        foreach (var ofType in named.Values.Distinct().GroupBy(o => o.Type))
        {
            // Nothing is read for a reader who may not view the type anywhere.
            if (types.Find(ofType.Key) is not { } type
                || !await authorizer.IsAllowedAsync(reader, type.PermissionFor(ConfigAccess.View), null, ct).ConfigureAwait(false))
            {
                continue;
            }

            var found = (await type.LoadManyAsync([.. ofType.Select(o => o.Id)], ct).ConfigureAwait(false)).ToDictionary(d => d.Ref.Id);
            foreach (var target in ofType)
            {
                // The same check as for reading the object itself; what is not there counts for the whole site.
                var live = found.GetValueOrDefault(target.Id);
                if (!await authorizer.IsAllowedAsync(reader, type.PermissionFor(ConfigAccess.View), target, live, ct).ConfigureAwait(false))
                {
                    continue;
                }

                if (live is null)
                {
                    if (!type.IsPerson)
                    {
                        gone.Add(target);
                    }
                }
                else if (type.NameOf(live.Content) is { } name)
                {
                    names[target] = new ConfigObjectName(name.Resolve(language), Deleted: false);
                }
            }
        }

        if (gone.Count > 0 && versions is not null)
        {
            foreach (var last in await versions.LastAsync(gone, ct).ConfigureAwait(false))
            {
                if ((last.After ?? last.Before) is { } document && types.Find(last.Ref.Type)?.NameOf(document) is { } name)
                {
                    names[last.Ref] = new ConfigObjectName(name.Resolve(language), Deleted: true);
                }
            }
        }

        return named.Where(n => names.ContainsKey(n.Value)).ToDictionary(n => n.Key, n => names[n.Value]);
    }
}
