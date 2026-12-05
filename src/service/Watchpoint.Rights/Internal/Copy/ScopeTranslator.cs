using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;

namespace Watchpoint.Rights.Internal.Copy;

/// <summary>
/// Replaces ids in copied scopes (spec RGT §8.1 step 2). A reference without mapping is kept as is (a warning when the
/// request has mappings); a mapping to an object that does not exist makes the grants using it untranslatable; mapping a
/// location to a location of another kind is allowed with a warning.
/// </summary>
internal sealed class ScopeTranslator
{
    private readonly Dictionary<(ScopeEntityKind, Guid), Guid> _map = [];
    private readonly HashSet<(ScopeEntityKind, Guid)> _broken = [];
    private readonly HashSet<(ScopeEntityKind, Guid)> _untranslated = [];
    private readonly List<Problem> _warnings = [];

    public ScopeTranslator(IReadOnlyList<ScopeMapping> mappings, IRegistryReader registry)
    {
        ArgumentNullException.ThrowIfNull(mappings);
        ArgumentNullException.ThrowIfNull(registry);
        HashSet<Guid>? tags = null;
        foreach (var m in mappings)
        {
            _map[(m.Kind, m.From)] = m.To;
            var exists = m.Kind switch
            {
                ScopeEntityKind.Location => registry.GetLocation(LocationId.From(m.To)).IsSuccess,
                ScopeEntityKind.Server => registry.GetServer(ServerId.From(m.To)).IsSuccess,
                ScopeEntityKind.Device => registry.GetDevice(DeviceId.From(m.To)).IsSuccess,
                _ => (tags ??= [.. registry.GetTags().Select(t => t.Id.Value)]).Contains(m.To),
            };
            if (!exists)
            {
                _broken.Add((m.Kind, m.From));
                continue;
            }

            if (m.Kind == ScopeEntityKind.Location && registry.GetLocation(LocationId.From(m.From)).TryGetValue(out var from, out _)
                && registry.GetLocation(LocationId.From(m.To)).TryGetValue(out var to, out _) && from.Kind != to.Kind)
            {
                _warnings.Add(Warning(RightsErrors.CopyWarningLocationKindCode, ("from", from.Kind.ToString()), ("to", to.Kind.ToString())));
            }
        }
    }

    /// <summary>Gets the warnings collected so far (location kinds, untranslated references).</summary>
    public IReadOnlyList<Problem> Warnings => _warnings;

    /// <summary>Translates a scope.</summary>
    /// <param name="scope">The source scope.</param>
    /// <param name="translated">The translated scope.</param>
    /// <returns><see langword="false"/> when a mapping it needs points to a missing object.</returns>
    public bool TryTranslate(GrantScope scope, out GrantScope translated)
    {
        ArgumentNullException.ThrowIfNull(scope);
        translated = scope;
        if (scope.Everything || _map.Count == 0)
        {
            return true;
        }

        var ok = true;
        translated = scope with
        {
            LocationsSubtree = Map(scope.LocationsSubtree, ScopeEntityKind.Location, x => x.Value, LocationId.From, ref ok),
            Servers = Map(scope.Servers, ScopeEntityKind.Server, x => x.Value, ServerId.From, ref ok),
            Devices = Map(scope.Devices, ScopeEntityKind.Device, x => x.Value, DeviceId.From, ref ok),
            TagsAny = Map(scope.TagsAny, ScopeEntityKind.Tag, x => x.Value, TagId.From, ref ok),
            TagsExclude = Map(scope.TagsExclude, ScopeEntityKind.Tag, x => x.Value, TagId.From, ref ok),
        };
        return ok;
    }

    private static Problem Warning(string code, params (string Key, object? Value)[] args) =>
        new(ProblemSeverity.Warning, code, args.ToDictionary(a => a.Key, a => a.Value), null, null, []);

    private IReadOnlyList<T>? Map<T>(IReadOnlyList<T>? ids, ScopeEntityKind kind, Func<T, Guid> value, Func<Guid, T> make, ref bool ok)
    {
        if (ids is null)
        {
            return null;
        }

        var result = new List<T>(ids.Count);
        foreach (var id in ids)
        {
            var key = (kind, value(id));
            if (_broken.Contains(key))
            {
                ok = false;
                result.Add(id);
            }
            else if (_map.TryGetValue(key, out var to))
            {
                result.Add(make(to));
            }
            else
            {
                if (_untranslated.Add(key))
                {
                    _warnings.Add(Warning(RightsErrors.CopyWarningUntranslatedCode, ("kind", kind.ToString()), ("id", key.Item2.ToString())));
                }

                result.Add(id);
            }
        }

        return [.. result.Distinct()];
    }
}
