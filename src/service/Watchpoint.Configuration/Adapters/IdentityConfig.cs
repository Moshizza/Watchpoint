using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Configuration.Internal.Validation;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Configuration.Adapters;

/// <summary>
/// The documents of <c>identity.user</c> and <c>identity.provider</c> (spec CFG §4). A user document holds the account without anything about its
/// password, second factor or sign-ins; a provider document says whether there is a secret, never which.
/// </summary>
public static class IdentityDocuments
{
    /// <summary>The user type.</summary>
    public const string UserType = "identity.user";

    /// <summary>The provider type.</summary>
    public const string ProviderType = "identity.provider";

    /// <summary>The module.</summary>
    public const string Module = "Identity";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly Dictionary<string, JsonElement> _schemas = ModuleObjectTypes.Identity.ToDictionary(d => d.Type, d => JsonDocument.Parse(d.SchemaJson).RootElement.Clone(), StringComparer.Ordinal);

    /// <summary>The document of a user.</summary>
    /// <param name="user">The user.</param>
    /// <param name="version">Its version (<see cref="IIdentityConfiguration.VersionOf"/>).</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Document(User user, long version)
    {
        ArgumentNullException.ThrowIfNull(user);
        var o = new JsonObject
        {
            ["login"] = user.Login,
            ["displayName"] = user.DisplayName,
            ["email"] = user.Email,
            ["phone"] = user.Phone,
            ["language"] = user.Language,
            ["timeZone"] = user.TimeZone,
            ["kind"] = Name(user.Kind),
            ["enabled"] = user.Enabled,
            ["administrator"] = user.Administrator,
            ["authSource"] = Name(user.AuthSource),
            ["externalId"] = user.ExternalId,
            ["externalProvider"] = user.ExternalProvider,
            ["validFrom"] = user.ValidFrom?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["validUntil"] = user.ValidUntil?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["allowedClients"] = new JsonArray([.. user.AllowedClients.Order().Select(c => (JsonNode?)Name(c))]),
            ["allowedWorkstations"] = new JsonArray([.. user.AllowedWorkstations.Select(w => (JsonNode?)w)]),
            ["sessionPolicy"] = new JsonObject
            {
                ["maxConcurrentSessions"] = user.SessionPolicy.MaxConcurrentSessions,
                ["idleLockMinutes"] = Minutes(user.SessionPolicy.IdleLock),
                ["maxSessionLengthMinutes"] = Minutes(user.SessionPolicy.MaxSessionLength),
            },
            ["mfa"] = Name(user.Mfa),
            ["notes"] = user.Notes,
        };
        return new ConfigDocument(new ConfigObjectRef(UserType, user.Id.Value), version, NodeJson.ToElement(WithoutNulls(o)));
    }

    /// <summary>The document of a provider.</summary>
    /// <param name="provider">The provider.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Document(IdentityProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var draft = new IdentityProviderDraft(provider.Name, provider.Kind, provider.Enabled, provider.Order, provider.Provisioning, provider.Mappings, provider.Ldap, provider.Oidc);
        var o = JsonSerializer.SerializeToNode(draft, _json)!.AsObject();

        // The records' computed defaults are not settings.
        (o["ldap"] as JsonObject)?.Remove("effectiveAttributes");
        (o["oidc"] as JsonObject)?.Remove("effectiveScopes");
        (o["oidc"] as JsonObject)?.Remove("effectiveClaims");
        o["hasSecret"] = provider.HasSecret;
        return new ConfigDocument(new ConfigObjectRef(ProviderType, provider.Id), provider.Version, NodeJson.ToElement(o));
    }

    /// <summary>The identity change of an entry, or the problems the document schema does not find. An entry its schema refuses has neither.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="problems">What cannot be read.</param>
    /// <returns>The change, or <see langword="null"/>.</returns>
    internal static IdentityChange? ToChange(DraftEntry entry, List<Problem> problems)
    {
        // An update without a base version cannot come from an editor; version 0 never matches.
        long? expected = entry.Operation == EntryOperation.Create ? null : entry.BaseVersion ?? 0;
        if (entry.Operation == EntryOperation.Delete)
        {
            return entry.Ref.Type == UserType ? new IdentityChange.DeleteUser(UserId.From(entry.Ref.Id), expected) : new IdentityChange.DeleteProvider(entry.Ref.Id, expected);
        }

        if (entry.Content is not { ValueKind: JsonValueKind.Object } content || DocumentSchemaValidator.Validate(_schemas[entry.Ref.Type], content, entry.Ref).Count > 0)
        {
            return null;
        }

        var count = problems.Count;
        IdentityChange change = entry.Ref.Type == UserType
            ? new IdentityChange.SaveUser(UserId.From(entry.Ref.Id), ReadUser(content, entry.Ref, problems), expected)
            : new IdentityChange.SaveProvider(entry.Ref.Id, ReadProvider(content), BringsSecret(content, entry.Ref, problems), expected);
        return problems.Count == count ? change : null;
    }

    /// <summary>The draft secret a provider document names, if any.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The vault secret of the draft.</returns>
    internal static SecretId? DraftSecret(JsonElement content) => content.TryGetProperty("secret", out var secret) && secret.ValueKind == JsonValueKind.Object
        && secret.TryGetProperty("$secretRef", out var reference) && reference.ValueKind == JsonValueKind.String && SecretId.TryParse(reference.GetString(), out var id) ? id : null;

    private static bool BringsSecret(JsonElement content, ConfigObjectRef reference, List<Problem> problems)
    {
        if (!content.TryGetProperty("secret", out var secret))
        {
            return false;
        }

        // An import's placeholder is reported by CFG (config.secret.required).
        if (DraftSecret(content) is null && !secret.TryGetProperty("$secretRequired", out _))
        {
            problems.Add(Invalid(reference, "/secret", "secret"));
        }

        return true;
    }

    private static IdentityProviderDraft ReadProvider(JsonElement content)
    {
        var draft = content.Deserialize<IdentityProviderDraft>(_json)!;
        return draft with { Mappings = [.. (draft.Mappings ?? []).Select(m => m with { UserGroupIds = m.UserGroupIds ?? [] })] };
    }

    private static NewUser ReadUser(JsonElement c, ConfigObjectRef reference, List<Problem> problems)
    {
        string? Text(string field) => c.TryGetProperty(field, out var value) ? value.GetString() : null;
        bool Flag(string field, bool missing) => c.TryGetProperty(field, out var value) ? value.GetBoolean() : missing;
        T Value<T>(string field, T missing)
            where T : struct, Enum => Text(field) is { } text ? Enum.Parse<T>(text, ignoreCase: true) : missing;
        IReadOnlyList<string> Texts(string field) => c.TryGetProperty(field, out var value) ? [.. value.EnumerateArray().Select(i => i.GetString()!)] : [];
        DateTimeOffset? Instant(string field)
        {
            if (Text(field) is not { } text)
            {
                return null;
            }

            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant))
            {
                return instant;
            }

            problems.Add(Invalid(reference, "/" + field, "date-time"));
            return null;
        }

        SessionPolicy? policy = null;
        if (c.TryGetProperty("sessionPolicy", out var p))
        {
            policy = new SessionPolicy(p.GetProperty("maxConcurrentSessions").GetInt32(), TimeSpan.FromMinutes(p.GetProperty("idleLockMinutes").GetDouble()),
                TimeSpan.FromMinutes(p.GetProperty("maxSessionLengthMinutes").GetDouble()));
        }

        var kind = Value("kind", UserKind.Person);
        return new NewUser(Text("login")!, Text("displayName")!, Text("email"), Text("phone"), Text("language") ?? "en", Text("timeZone"), kind, Flag("enabled", true),
            Flag("administrator", false), Value("authSource", AuthSource.Local), Text("externalId"), Text("externalProvider"), Instant("validFrom"), Instant("validUntil"),
            Texts("allowedClients").Select(t => Enum.Parse<ClientKind>(t, ignoreCase: true)).ToHashSet(), Texts("allowedWorkstations"), policy, Value("mfa", MfaPolicy.Inherit), Notes: Text("notes"));
    }

    private static Problem Invalid(ConfigObjectRef reference, string path, string expected) =>
        new(ProblemSeverity.Error, CommonErrorCodes.ValueInvalidFormat.Value, new Dictionary<string, object?> { ["expected"] = expected }, reference, path, []);

    private static string Name<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static JsonValue Minutes(TimeSpan length) => length.Ticks % TimeSpan.TicksPerMinute == 0 ? JsonValue.Create(length.Ticks / TimeSpan.TicksPerMinute) : JsonValue.Create(length.TotalMinutes);

    private static JsonObject WithoutNulls(JsonObject o)
    {
        foreach (var name in o.Where(p => p.Value is null).Select(p => p.Key).ToList())
        {
            o.Remove(name);
        }

        return o;
    }
}

/// <summary>
/// The live users and providers and their rules (spec CFG §4, IDN §4.1). The rules look at all the identity entries of the draft together and at
/// who edits or publishes it.
/// </summary>
/// <param name="identity">Users as configuration.</param>
/// <param name="providers">The providers.</param>
public sealed class IdentityConfigDocuments(IIdentityConfiguration identity, IIdentityProviderStore providers) : IConfigModuleDocuments
{
    private readonly ConditionalWeakTable<IDraftView, Task<Checked>> _checked = [];

    /// <inheritdoc />
    public string Module => IdentityDocuments.Module;

    /// <inheritdoc />
    public async Task<ConfigDocument?> LoadAsync(string type, Guid id, CancellationToken ct) => type switch
    {
        IdentityDocuments.UserType => await identity.FindUserAsync(UserId.From(id), ct).ConfigureAwait(false) is { } user ? IdentityDocuments.Document(user, identity.VersionOf(user)) : null,
        IdentityDocuments.ProviderType => (await providers.GetAsync(id, ct).ConfigureAwait(false)).TryGetValue(out var provider, out _) ? IdentityDocuments.Document(provider) : null,
        _ => null,
    };

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConfigDocument>> LoadManyAsync(string type, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToHashSet();
        return await ListAsync(type, ct).Where(d => wanted.Contains(d.Ref.Id)).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ConfigDocument> ListAsync(string type, [EnumeratorCancellation] CancellationToken ct)
    {
        if (type == IdentityDocuments.UserType)
        {
            foreach (var user in await identity.ListUsersAsync(ct).ConfigureAwait(false))
            {
                yield return IdentityDocuments.Document(user, identity.VersionOf(user));
            }
        }
        else if (type == IdentityDocuments.ProviderType)
        {
            foreach (var provider in await providers.ListAsync(ct).ConfigureAwait(false))
            {
                yield return IdentityDocuments.Document(provider);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(draft);
        var all = await CheckAsync(draft, ct).ConfigureAwait(false);
        return [.. all.Unreadable.Where(p => p.Object == entry.Ref), .. all.Findings.Where(f => f.Entry == entry.Ref && !SeenByCfg(f.Finding)).Select(f => Problem(f.Finding, entry.Ref))];
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<Problem>> ValidateDraftAsync(IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return [.. (await CheckAsync(draft, ct).ConfigureAwait(false)).Findings.Where(f => f.Entry is null).Select(f => Problem(f.Finding, null))];
    }

    /// <summary>The error CFG answers for a rule identity found broken: the break-glass account is not published at all (spec IDN §11).</summary>
    /// <param name="error">The error.</param>
    /// <param name="type">The object type.</param>
    /// <returns>The error to answer.</returns>
    internal static Error Translate(Error error, string type) => error.Code.Value == "identity.breakglass.invalid" && error.FieldErrors.Count == 0
        ? Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", type), ("module", IdentityDocuments.Module))
        : error;

    /// <summary>CFG checks itself that an object exists, or not yet, and its version.</summary>
    private static bool SeenByCfg(IdentityFinding finding) =>
        finding.Path is null && finding.Error.Code.Value is "common.version.conflict" or "identity.user.not_found" || finding is { Path: null, Error.Code.Value: "identity.provider.not_found" };

    private static Problem Problem(IdentityFinding finding, ConfigObjectRef? entry)
    {
        var error = Translate(finding.Error, entry?.Type ?? IdentityDocuments.UserType);
        return new Problem(finding.Warning ? ProblemSeverity.Warning : ProblemSeverity.Error, error.Code.Value, error.Args.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal), entry, finding.Path, []);
    }

    /// <summary>One check of the whole draft per validation: the view lives as long as one.</summary>
    private Task<Checked> CheckAsync(IDraftView draft, CancellationToken ct) => _checked.GetValue(draft, d => RunAsync(d, ct));

    private async Task<Checked> RunAsync(IDraftView draft, CancellationToken ct)
    {
        List<Problem> unreadable = [];
        List<(IdentityChange Change, ConfigObjectRef Entry)> changes = [];
        foreach (var entry in draft.Entries.Where(e => e.Ref.Type is IdentityDocuments.UserType or IdentityDocuments.ProviderType))
        {
            if (IdentityDocuments.ToChange(entry, unreadable) is { } change)
            {
                changes.Add((change, entry.Ref));
            }
        }

        // Nobody known is nobody with rights, not the system.
        var findings = await identity.CheckAsync([.. changes.Select(c => c.Change)], draft.Actor ?? default(UserId), ct).ConfigureAwait(false);
        return new Checked(unreadable, [.. findings.Select(f => (f, f.Change is { } broken ? changes.First(c => ReferenceEquals(c.Change, broken)).Entry : (ConfigObjectRef?)null))]);
    }

    private sealed record Checked(IReadOnlyList<Problem> Unreadable, IReadOnlyList<(IdentityFinding Finding, ConfigObjectRef? Entry)> Findings);
}

/// <summary>Applies the published <c>identity.*</c> entries (spec CFG §7.1) in the publish transaction; sessions end and other nodes' reads follow after the commit.</summary>
/// <param name="identity">Users and providers as configuration.</param>
/// <param name="documents">The live documents.</param>
/// <param name="vault">The vault, for the secrets of drafts.</param>
public sealed class IdentityConfigApplier(IIdentityConfiguration identity, IdentityConfigDocuments documents, ISecretVault? vault = null) : IConfigApplier
{
    private readonly ConcurrentDictionary<ChangeSetId, IPreparedIdentityBatch> _prepared = new();

    /// <inheritdoc />
    public string Module => IdentityDocuments.Module;

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);
        List<IdentityChange> changes = [];
        Dictionary<ConfigObjectRef, ConfigDocument?> before = [];
        foreach (var entry in entries)
        {
            if (entry.Ref.Type is not (IdentityDocuments.UserType or IdentityDocuments.ProviderType))
            {
                return Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", entry.Ref.Type), ("module", Module));
            }

            if (IdentityDocuments.ToChange(entry, []) is not { } change)
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "content_invalid"), ("type", entry.Ref.Type), ("id", entry.Ref.Id));
            }

            changes.Add(change);
            before[entry.Ref] = await documents.LoadAsync(entry.Ref.Type, entry.Ref.Id, ct).ConfigureAwait(false);
        }

        var secrets = entries.Where(e => e.Ref.Type == IdentityDocuments.ProviderType && e.Content is not null)
            .ToDictionary(e => e.Ref.Id, e => IdentityDocuments.DraftSecret(e.Content!.Value));
        var result = await identity.PrepareAsync(changes, new ChangeContext(context.Actor, "publish:" + context.ChangeSet.Value.ToString("D"), context.Comment),
            (id, token) => ReadSecretAsync(secrets.GetValueOrDefault(id), context.Draft, token), connection, transaction, ct).ConfigureAwait(false);
        if (!result.TryGetValue(out var batch, out var refused))
        {
            return IdentityConfigDocuments.Translate(refused, IdentityDocuments.UserType);
        }

        try
        {
            var applied = entries.Select(e =>
            {
                var after = e.Operation == EntryOperation.Delete ? null
                    : e.Ref.Type == IdentityDocuments.UserType ? UserDocument(batch.Users[UserId.From(e.Ref.Id)])
                    : IdentityDocuments.Document(batch.Providers[e.Ref.Id]);
                return new AppliedEntry(e.Ref, e.Operation, after?.Version ?? 0, before[e.Ref]?.Content, after?.Content);
            }).ToList();
            _prepared[context.ChangeSet] = batch;
            return applied;
        }
        catch
        {
            // Only a prepare that returned is aborted by CFG: nothing may keep the users locked.
            await batch.AbortAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_prepared.TryRemove(context.ChangeSet, out var batch))
        {
            await batch.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_prepared.TryRemove(context.ChangeSet, out var batch))
        {
            await batch.AbortAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(objects);

        // Providers are read from the database at each use.
        List<UserId> users = [.. objects.Where(o => o.Type == IdentityDocuments.UserType).Select(o => UserId.From(o.Id))];
        if (users.Count > 0)
        {
            await identity.ReloadAsync(users, ct).ConfigureAwait(false);
        }
    }

    private ConfigDocument UserDocument(User user) => IdentityDocuments.Document(user, identity.VersionOf(user));

    /// <summary>The value of a draft secret; the vault only gives the secrets of this draft, whatever id the document names.</summary>
    private async Task<Result<string>> ReadSecretAsync(SecretId? secret, DraftId draft, CancellationToken ct)
    {
        if (secret is { } id && vault is not null
            && (await vault.ReadAsync(id, new SecretOwner(DraftSecrets.Module, draft.Value), "publish of an identity provider", ct).ConfigureAwait(false)).TryGetValue(out var value, out _))
        {
            using (value)
            {
                return value.UseAsString(s => s);
            }
        }

        return Error.Unavailable("identity.provider.secret_unavailable");
    }
}
