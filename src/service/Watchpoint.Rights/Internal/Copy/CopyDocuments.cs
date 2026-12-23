using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Internal.Configuration;

namespace Watchpoint.Rights.Internal.Copy;

/// <summary>
/// The user fields and group memberships of a copy as configuration entries (spec RGT §8.1 steps 7 and 8), so that they are published in the same
/// version as the grants and undone with them. Documents are changed field by field: what the copy does not touch keeps its live value.
/// </summary>
/// <param name="types">The object types of the node.</param>
internal sealed class CopyDocuments(IConfigObjectTypeRegistry types)
{
    private const string UserType = "identity.user";

    private static readonly string[] _fields = ["allowedClients", "allowedWorkstations", "sessionPolicy", "language", "mfa"];

    /// <summary>Whether user accounts are published on this node (otherwise their fields are written directly).</summary>
    public bool HasUsers => types.Find(UserType) is not null;

    /// <summary>Whether user groups are published on this node.</summary>
    public bool HasGroups => types.Find(UserGroupObjectType.TypeName) is not null;

    /// <summary>Whether a version holds user fields or groups, and not only grants as those of older copies.</summary>
    /// <param name="version">The entries of the version.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    public static bool Covers(IReadOnlyList<AppliedEntry> version) => version.Any(e => e.Ref.Type is UserType or UserGroupObjectType.TypeName);

    /// <summary>The entry that writes the copied fields of a user.</summary>
    /// <param name="user">The target.</param>
    /// <param name="update">The new values.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The entry, or <see langword="null"/> when the user is gone.</returns>
    public Task<EntryRequest?> UserAsync(UserId user, UserUpdate update, CancellationToken ct) => EditAsync(new ConfigObjectRef(UserType, user.Value), document =>
    {
        if (update.AllowedClients is { } clients)
        {
            document["allowedClients"] = new JsonArray([.. clients.Order().Select(c => (JsonNode?)Name(c))]);
        }

        if (update.AllowedWorkstations is { } workstations)
        {
            document["allowedWorkstations"] = new JsonArray([.. workstations.Select(w => (JsonNode?)w)]);
        }

        if (update.SessionPolicy is { } policy)
        {
            document["sessionPolicy"] = new JsonObject
            {
                ["maxConcurrentSessions"] = policy.MaxConcurrentSessions,
                ["idleLockMinutes"] = policy.IdleLock.TotalMinutes,
                ["maxSessionLengthMinutes"] = policy.MaxSessionLength.TotalMinutes,
            };
        }

        if (update.Language is { } language)
        {
            document["language"] = language;
        }

        if (update.Mfa is { } mfa)
        {
            document["mfa"] = Name(mfa);
        }
    }, ct);

    /// <summary>The entry that changes the members of a group.</summary>
    /// <param name="group">The group.</param>
    /// <param name="join">Who joins.</param>
    /// <param name="leave">Who leaves.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The entry, or <see langword="null"/> when the group is gone or nothing changes.</returns>
    public Task<EntryRequest?> GroupAsync(Guid group, IReadOnlyCollection<Guid> join, IReadOnlyCollection<Guid> leave, CancellationToken ct) =>
        EditAsync(new ConfigObjectRef(UserGroupObjectType.TypeName, group), document =>
        {
            var members = Members(document);
            document["members"] = new JsonArray([.. members.Except(leave).Union(join).Select(m => (JsonNode?)m.ToString("D"))]);
        }, ct);

    /// <summary>The entries that undo what a version of a copy did to the fields and groups of its targets.</summary>
    /// <param name="version">The entries of the version.</param>
    /// <param name="targets">The targets of the copy.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns>The entries, and how many users' copied fields changed since (a conflict).</returns>
    public async Task<(IReadOnlyList<EntryRequest> Entries, int Conflicts)> UndoAsync(IReadOnlyList<AppliedEntry> version, IReadOnlySet<UserId> targets, CancellationToken ct)
    {
        List<EntryRequest> entries = [];
        var conflicts = 0;
        foreach (var applied in version.Where(e => e is { Operation: EntryOperation.Update, Before: not null, After: not null }))
        {
            var (before, after) = (Object(applied.Before!.Value), Object(applied.After!.Value));
            if (applied.Ref.Type == UserType && targets.Contains(UserId.From(applied.Ref.Id)))
            {
                var copied = _fields.Where(f => !JsonNode.DeepEquals(before[f], after[f])).ToList();
                var changed = false;
                var entry = await EditAsync(applied.Ref, document =>
                {
                    changed = copied.Any(f => !JsonNode.DeepEquals(document[f], after[f]));
                    copied.ForEach(f => document[f] = before[f]?.DeepClone());
                }, ct).ConfigureAwait(false);
                if (changed)
                {
                    conflicts++;
                }
                else if (entry is not null)
                {
                    entries.Add(entry);
                }
            }
            else if (applied.Ref.Type == UserGroupObjectType.TypeName)
            {
                var (had, has) = (Members(before), Members(after));
                var ours = targets.Select(t => t.Value).ToHashSet();
                if (await GroupAsync(applied.Ref.Id, [.. had.Except(has).Where(ours.Contains)], [.. has.Except(had).Where(ours.Contains)], ct).ConfigureAwait(false) is { } entry)
                {
                    entries.Add(entry);
                }
            }
        }

        return (entries, conflicts);
    }

    private static HashSet<Guid> Members(JsonObject group) => group["members"] is JsonArray members ? [.. members.Select(m => Guid.Parse(m!.GetValue<string>()))] : [];

    private static JsonObject Object(JsonElement content) => JsonNode.Parse(content.GetRawText())!.AsObject();

    private static string Name<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    /// <summary>An update of the live document, or <see langword="null"/> when it is gone or stays the same.</summary>
    private async Task<EntryRequest?> EditAsync(ConfigObjectRef reference, Action<JsonObject> edit, CancellationToken ct)
    {
        if (types.Find(reference.Type) is not { } type || await type.LoadAsync(reference.Id, ct).ConfigureAwait(false) is not { } live)
        {
            return null;
        }

        var document = Object(live.Content);
        edit(document);
        foreach (var name in document.Where(p => p.Value is null).Select(p => p.Key).ToList())
        {
            document.Remove(name);
        }

        return JsonNode.DeepEquals(document, Object(live.Content)) ? null
            : new EntryRequest(reference, EntryOperation.Update, live.Version, JsonSerializer.SerializeToElement(document));
    }
}
