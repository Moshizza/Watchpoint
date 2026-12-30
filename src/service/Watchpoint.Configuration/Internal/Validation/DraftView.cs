using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Internal.Validation;

/// <summary>
/// A draft as its validators see it: entries over the live configuration. Live reads are cached for the life of the view (one
/// validation pass), so a pass sees one consistent live state and asks each module once per object.
/// </summary>
internal sealed class DraftView(IConfigObjectTypeRegistry types, IReadOnlyList<DraftEntry> entries, UserId? actor = null, Draft? of = null) : IDraftView
{
    private readonly Dictionary<ConfigObjectRef, DraftEntry> _entries = entries.ToDictionary(e => e.Ref);
    private readonly Dictionary<ConfigObjectRef, ConfigDocument?> _live = [];
    private Dictionary<ConfigObjectRef, List<ObjectUse>>? _liveReferrers;

    public UserId? Actor => actor;

    public bool IsRollback => of?.Rollback is not null;

    public long? UndoesVersion => of?.Rollback is { Restore: false } undo ? undo.Version : null;

    public IReadOnlyCollection<UserId> Editors => of is null
        ? (actor is { } alone ? [alone] : [])
        : [.. _entries.Values.Select(e => e.UpdatedBy ?? of.Owner).Append(of.Owner).Distinct()];

    public ValueTask<ConfigDocument?> GetLiveAsync(ConfigObjectRef reference, CancellationToken ct) => LiveAsync(reference, ct);

    public IReadOnlyCollection<DraftEntry> Entries => _entries.Values;

    public bool TryGetEntry(ConfigObjectRef reference, out DraftEntry? entry) => _entries.TryGetValue(reference, out entry);

    public async ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct)
    {
        var live = await LiveAsync(reference, ct).ConfigureAwait(false);
        if (_entries.TryGetValue(reference, out var entry))
        {
            return entry.Operation switch
            {
                EntryOperation.Delete => new DraftObjectState(DraftObjectSource.Deleted, null, live?.Version),
                _ => new DraftObjectState(
                    DraftObjectSource.Draft,
                    entry.Content is { } content ? new ConfigDocument(reference, (live?.Version ?? 0) + 1, content) : null,
                    live?.Version),
            };
        }

        return live is null
            ? new DraftObjectState(DraftObjectSource.Missing, null, null)
            : new DraftObjectState(DraftObjectSource.Live, live, live.Version);
    }

    public async ValueTask<ConfigDocument?> LiveAsync(ConfigObjectRef reference, CancellationToken ct)
    {
        if (_live.TryGetValue(reference, out var cached))
        {
            return cached;
        }

        var type = types.Find(reference.Type);
        var document = type is null ? null : await type.LoadAsync(reference.Id, ct).ConfigureAwait(false);
        _live[reference] = document;
        return document;
    }

    /// <summary>The live objects the draft does not touch that refer to <paramref name="target"/>.</summary>
    public async ValueTask<IReadOnlyList<ObjectUse>> LiveReferrersAsync(ConfigObjectRef target, CancellationToken ct)
    {
        if (_liveReferrers is null)
        {
            // By target, once for all the deletions of the draft: going through every object for each of them takes minutes on a large site.
            Dictionary<ConfigObjectRef, List<ObjectUse>> all = [];
            foreach (var type in types.All)
            {
                var permission = type.PermissionFor(ConfigAccess.View).Value;
                await foreach (var document in type.ListAsync(new ConfigListQuery(), ct).ConfigureAwait(false))
                {
                    if (_entries.ContainsKey(document.Ref) || type.GetReferences(document.Content) is not { Count: > 0 } references)
                    {
                        continue;
                    }

                    var use = new ObjectUse(type.Type, document.Ref.Id, NameOf(document), permission);
                    foreach (var reference in references.Distinct())
                    {
                        if (!all.TryGetValue(reference, out var uses))
                        {
                            all[reference] = uses = [];
                        }

                        uses.Add(use);
                    }
                }
            }

            _liveReferrers = all;
        }

        return _liveReferrers.TryGetValue(target, out var found) ? [.. found.OrderBy(r => r.Kind, StringComparer.Ordinal).ThenBy(r => r.Id)] : [];
    }

    /// <summary>The name a document gives its object, else its key, else its id.</summary>
    internal static string NameOf(ConfigDocument document)
    {
        foreach (var field in new[] { "name", "displayName", "key" })
        {
            if (document.Content.ValueKind == JsonValueKind.Object && document.Content.TryGetProperty(field, out var value))
            {
                var text = value.ValueKind == JsonValueKind.Object && value.TryGetProperty("default", out var named) ? named : value;
                if (text.ValueKind == JsonValueKind.String && text.GetString() is { Length: > 0 } name)
                {
                    return name;
                }
            }
        }

        return document.Ref.Id.ToString("D");
    }
}
