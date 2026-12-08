using System.Collections.Concurrent;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Evaluation;

namespace Watchpoint.Rights.Internal.Drift;

/// <summary>
/// The drift indicator (spec RGT §9). For a user whose grants include <see cref="GrantSource.CopiedFrom"/> with a template
/// source, the latest such copy is compared with the template now (translated with that copy's mapping) and with the user's
/// grants. Cached per user; dropped when the grants of the user or of its template change, or when a copy is stored.
/// </summary>
internal sealed class DriftService : IDriftService
{
    private readonly ConcurrentDictionary<UserId, DriftInfo> _cache = new();
    private readonly IGrantStore _grants;
    private readonly RightsCopyService _copies;
    private readonly IRegistryReader _registry;

    public DriftService(IGrantStore grants, RightsCopyService copies, IRegistryReader registry)
    {
        _grants = grants;
        _copies = copies;
        _registry = registry;
        _grants.Changed += (sender, e) =>
        {
            var changed = e.Users.ToHashSet();
            foreach (var (user, info) in _cache)
            {
                if (changed.Contains(user) || (info.Template is { } t && changed.Contains(t)))
                {
                    _cache.TryRemove(user, out _);
                }
            }
        };
        _copies.OperationsChanged += (_, _) => _cache.Clear();
    }

    public DriftInfo Get(UserId user) => _cache.GetOrAdd(user, Compute);

    public IReadOnlyDictionary<UserId, DriftInfo> GetMany(IReadOnlyCollection<UserId> users)
    {
        ArgumentNullException.ThrowIfNull(users);
        return users.Distinct().ToDictionary(u => u, Get);
    }

    private DriftInfo Compute(UserId user)
    {
        var mine = _grants.GetGrants(user);
        var latest = mine.Select(g => g.Source).OfType<GrantSource.CopiedFrom>().Where(c => c.SourceWasTemplate).MaxBy(c => c.At);
        if (latest is null)
        {
            return DriftInfo.None;
        }

        var stored = _copies.FindOperation(latest.CopyOperationId);
        var userIds = mine.Select(GrantIdentity.Canonical).ToHashSet(StringComparer.Ordinal);
        var given = (stored?.Given ?? [.. mine.Where(g => g.Source is GrantSource.CopiedFrom c && c.CopyOperationId == latest.CopyOperationId).Select(GrantIdentity.Canonical)])
            .ToHashSet(StringComparer.Ordinal);
        var skippedAtCopy = (stored?.Operation.Applied.FirstOrDefault(t => t.Status == TargetStatus.Included)?.SkippedGrants ?? [])
            .Select(s => GrantIdentity.Canonical(s.Grant)).ToHashSet(StringComparer.Ordinal);

        var translator = new ScopeTranslator(stored?.Operation.Request.ScopeTranslation ?? [], _registry);
        var templateNow = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in _grants.GetGrants(latest.SourceUser))
        {
            if (translator.TryTranslate(g.Scope, out var scope))
            {
                templateNow.Add(GrantIdentity.Canonical(g with { Scope = scope }));
            }
        }

        var templateAtCopy = given.Union(skippedAtCopy).ToHashSet(StringComparer.Ordinal);
        var templateChanged = !templateNow.SetEquals(templateAtCopy);
        var missing = templateNow.Count(t => !userIds.Contains(t) && !skippedAtCopy.Contains(t));
        var changed = given.Count(g => !userIds.Contains(g));
        var manual = mine.Count(g => g.Source is GrantSource.Manual && g.CreatedAt > latest.At && !templateAtCopy.Contains(GrantIdentity.Canonical(g)));
        var modified = changed > 0 || manual > 0;
        var status = (templateChanged, modified) switch
        {
            (true, true) => DriftStatus.TemplateChangedAndModified,
            (true, false) => DriftStatus.TemplateChanged,
            (false, true) => DriftStatus.ModifiedManually,
            _ => DriftStatus.InSync,
        };
        return new DriftInfo(status, latest.SourceUser, latest.CopyOperationId, manual, missing, changed);
    }
}
