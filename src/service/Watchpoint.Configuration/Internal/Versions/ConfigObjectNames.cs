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
        foreach (var target in named.Values.Distinct())
        {
            // The same check as for reading the object itself; what is not there counts for the whole site.
            if (types.Find(target.Type) is not { } type
                || !await authorizer.IsAllowedAsync(reader, type.PermissionFor(ConfigAccess.View), target, ct).ConfigureAwait(false))
            {
                continue;
            }

            if (await type.LoadAsync(target.Id, ct).ConfigureAwait(false) is not { } live)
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
