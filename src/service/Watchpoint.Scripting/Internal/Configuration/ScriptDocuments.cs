using System.Runtime.CompilerServices;
using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Scripting.Internal.Configuration;

/// <summary>The live <c>scripts.script</c> and <c>scripts.httpEndpoint</c> documents and their rules (spec CFG §4, SCR §6, §9).</summary>
internal sealed class ScriptDocuments(IScriptStore store, IUserDirectory users, IRightsDelegation delegation, EndpointSecrets secrets, TimeProvider time, IScriptingLicence? licence = null, IEnumerable<IEventKindUses>? uses = null)
    : IConfigModuleDocuments
{
    /// <summary>The module in the catalogue of object types, and the part of the configuration (STO §7.4).</summary>
    public const string ModuleName = ConfigurationParts.Scripts;

    /// <summary>The object type.</summary>
    public const string Type = "scripts.script";

    /// <inheritdoc />
    public string Module => ModuleName;

    /// <summary>The document of a stored script or HTTP entry.</summary>
    public static ConfigDocument Of(PublishedRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var json = JsonDocument.Parse(record.Document);
        return new ConfigDocument(new ConfigObjectRef(record is EndpointRecord ? HttpEndpoint.Type : Type, record.Id), record.Version, json.RootElement.Clone());
    }

    /// <inheritdoc />
    public async Task<ConfigDocument?> LoadAsync(string type, Guid id, CancellationToken ct) =>
        (type == HttpEndpoint.Type ? await EndpointAsync(id, ct).ConfigureAwait(false) : type == Type ? await store.FindAsync(id, ct).ConfigureAwait(false) : (PublishedRecord?)null) is { } record
            ? Of(record) : null;

    /// <inheritdoc />
    public async IAsyncEnumerable<ConfigDocument> ListAsync(string type, [EnumeratorCancellation] CancellationToken ct)
    {
        IReadOnlyList<PublishedRecord> records = type == HttpEndpoint.Type ? await store.ListEndpointsAsync(ct).ConfigureAwait(false) : type == Type ? await store.ListAsync(ct).ConfigureAwait(false) : [];
        foreach (var record in records)
        {
            yield return Of(record);
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(draft);
        var gone = entry.Ref.Type == Type ? await EventsInUseAsync(entry, draft, ct).ConfigureAwait(false) : null;
        if (entry.Operation == EntryOperation.Delete || entry.Content is not { ValueKind: JsonValueKind.Object } content)
        {
            return gone is null ? [] : [gone];
        }

        if (entry.Ref.Type == HttpEndpoint.Type)
        {
            return await CheckEndpointAsync(entry.Ref.Id, content, draft, ct).ConfigureAwait(false);
        }

        List<Problem> problems = [.. ScriptReader.Check(content), .. ScriptEventTypes.Check(content)];
        if (gone is not null)
        {
            problems.Add(gone);
        }

        if (ScriptReader.KeyOf(content) is { } key && await KeyTakenAsync(entry.Ref.Id, key, draft, ct).ConfigureAwait(false))
        {
            problems.Add(ScriptReader.Error(ScriptErrors.KeyDuplicate, "/key", ("key", key)));
        }

        // A script that is off does nothing: switching one off must never fail for want of a right or a licence.
        var severity = ScriptReader.Enabled(content) ? ProblemSeverity.Error : ProblemSeverity.Warning;
        if (licence is not { IsScriptingLicensed: true })
        {
            problems.Add(ScriptReader.Error(ScriptErrors.LicenceMissing, null) with { Severity = severity });
        }

        if (ScriptReader.IdentityOf(content) is { } identity && identity != default && IdentityProblem(identity, draft.Actor) is { } refused)
        {
            problems.Add(refused with { Severity = severity });
        }

        return problems;
    }

    /// <summary>
    /// Always for a script that runs: it can do everything its identity may do, later and when nobody watches, and its code does not say beforehand
    /// what that will be. For an HTTP entry when what changes decides where requests and secrets go.
    /// </summary>
    public async ValueTask<bool> RequiresStepUpAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry is { Operation: not EntryOperation.Delete, Content: { } content }
            && (entry.Ref.Type == HttpEndpoint.Type ? HttpEndpoint.IsMaterial(await EndpointAsync(entry.Ref.Id, ct).ConfigureAwait(false), content) : ScriptReader.Enabled(content));
    }

    private async Task<IReadOnlyList<Problem>> CheckEndpointAsync(Guid id, JsonElement content, IDraftView draft, CancellationToken ct)
    {
        var live = await store.ListEndpointsAsync(ct).ConfigureAwait(false);
        List<Problem> problems = [.. HttpEndpoint.Check(content), .. await secrets.CheckAsync(live.FirstOrDefault(e => e.Id == id), content, ct).ConfigureAwait(false)];
        var entries = draft.Entries.Where(e => e.Ref.Type == HttpEndpoint.Type).ToList();
        if (ScriptReader.KeyOf(content) is { } key
            && (entries.Exists(e => e.Ref.Id != id && e.Operation != EntryOperation.Delete && ScriptReader.KeyOf(e.Content) == key)
                || live.Any(e => e.Key == key && e.Id != id && !entries.Exists(x => x.Ref.Id == e.Id))))
        {
            problems.Add(ScriptReader.Error(ScriptErrors.KeyDuplicate, "/key", ("key", key)));
        }

        return problems;
    }

    private async Task<EndpointRecord?> EndpointAsync(Guid id, CancellationToken ct) => (await store.ListEndpointsAsync(ct).ConfigureAwait(false)).FirstOrDefault(e => e.Id == id);

    /// <summary>
    /// The events that the script declares now and no more afterwards, if something names them. Another script that declares an event of the same name does not count: what
    /// names it means the one of this script.
    /// </summary>
    private async Task<Problem?> EventsInUseAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        if (uses is null || await store.FindAsync(entry.Ref.Id, ct).ConfigureAwait(false) is not { } live)
        {
            return null;
        }

        using var before = JsonDocument.Parse(live.Document);
        var gone = ScriptEventTypes.KindsOf(before.RootElement).Except(entry is { Operation: not EntryOperation.Delete, Content: { } after } ? ScriptEventTypes.KindsOf(after) : [])
            .Where(k => UsersOf(new HashSet<string>(StringComparer.Ordinal) { k }).Count > 0).ToHashSet(StringComparer.Ordinal);
        return gone.Count == 0 ? null
            : ObjectsInUse.Problem(ScriptErrors.EventInUse, entry.Operation == EntryOperation.Delete ? null : "/eventTypes", UsersOf(gone), ("events", string.Join(", ", gone.Order(StringComparer.Ordinal))));

        List<ObjectUse> UsersOf(IReadOnlySet<string> kinds) => [.. uses.SelectMany(u => u.UsersOf(kinds, draft.Entries))];
    }

    /// <summary>The same rule as for automations (AUT §5): a script user that people made, whom the publisher may let act.</summary>
    private Problem? IdentityProblem(UserId identity, UserId? publisher)
    {
        var reason = !users.Get(identity).TryGetValue(out var user, out _) ? "not_found"
            : user.Kind != UserKind.Script ? "not_script"
            : BuiltInUsers.Contains(user) ? "reserved"
            : !ScriptIdentity.IsUsable(user, time.GetUtcNow()) ? "disabled"
            : null;
        if (reason is not null)
        {
            return ScriptReader.Error(ScriptErrors.IdentityUnusable, "/identity", ("reason", reason));
        }

        var refusal = publisher is { } who ? delegation.Check(who, identity) : new DelegationRefusal(null, "actor_unknown");
        return refusal is null ? null
            : ScriptReader.Error(ScriptErrors.IdentityDelegation, "/identity", ("identity", user!.DisplayName), ("permission", refusal.Permission?.Value), ("reason", refusal.Reason));
    }

    /// <summary>Whether another live script keeps the key, or another one of the draft takes it.</summary>
    private async ValueTask<bool> KeyTakenAsync(Guid id, string key, IDraftView draft, CancellationToken ct)
    {
        var entries = draft.Entries.Where(e => e.Ref.Type == Type).ToList();
        return entries.Exists(e => e.Ref.Id != id && e.Operation != EntryOperation.Delete && ScriptReader.KeyOf(e.Content) == key)
            || await store.HasKeyAsync(key, [id, .. entries.Select(e => e.Ref.Id)], ct).ConfigureAwait(false);
    }
}
