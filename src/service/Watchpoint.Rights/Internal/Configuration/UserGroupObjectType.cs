using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Internal.Groups;

namespace Watchpoint.Rights.Internal.Configuration;

/// <summary>
/// The configuration object type <c>rights.userGroup</c> (spec CFG §4, RGT §7): <c>{ name, description?, members, managers }</c>. Groups hold
/// no rights, so publishing one never gives any; its members and managers are references to users.
/// </summary>
/// <param name="groups">The groups.</param>
/// <param name="users">The users, checked here while the node has no <c>identity.user</c> documents for CFG to check the references against.</param>
/// <param name="types">The object types of the node.</param>
internal sealed class UserGroupObjectType(UserGroupService groups, IRightsUserLookup users, IConfigObjectTypeRegistry? types = null) : IConfigurableObjectType
{
    public const string TypeName = "rights.userGroup";

    private const string UserType = "identity.user";

    private static readonly JsonElement _schema = JsonDocument.Parse("""
        {"type":"object","required":["name"],"additionalProperties":false,"properties":{
          "name":{"type":"object","required":["default"],"properties":{"default":{"type":"string","minLength":1,"maxLength":200}}},
          "description":{"type":"string","maxLength":1000},
          "members":{"type":"array","items":{"type":"string","format":"uuid"}},
          "managers":{"type":"array","items":{"type":"string","format":"uuid"}}}}
        """).RootElement.Clone();

    private bool UsersAreDocuments => types?.Find(UserType) is not null;

    public string Type => TypeName;

    public string Module => "Rights";

    public bool SupportsSoftLock => false;

    public bool Tabular => false;

    public JsonElement? Schema => _schema;

    public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted(access switch
    {
        ConfigAccess.View => "config.users.view",
        ConfigAccess.Edit => "config.users.edit",
        _ => "config.publish",
    });

    public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(groups.Get(UserGroupId.From(id)).TryGetValue(out var group, out _) ? Document(group) : null);

    public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (var group in groups.List().OrderBy(g => g.Id.Value).Take(query?.Take ?? int.MaxValue))
        {
            ct.ThrowIfCancellationRequested();
            yield return Document(group);
        }
    }

    public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Operation == EntryOperation.Delete || entry.Content is not { } content)
        {
            return ValueTask.FromResult<IReadOnlyList<Problem>>([]);
        }

        if (Read(entry.Ref.Id, 0, content) is { } group)
        {
            return ValueTask.FromResult<IReadOnlyList<Problem>>(UsersAreDocuments ? [] : [.. group.Members.Concat(group.Managers).Distinct().Where(u => users.Find(u) is null)
                .Select(u => new Problem(ProblemSeverity.Error, ConfigurationErrors.ReferenceMissing,
                    new Dictionary<string, object?> { ["type"] = UserType, ["id"] = u.Value, ["deletedInDraft"] = false }, entry.Ref, null, []))]);
        }

        // What the schema does not say: the translations of the name.
        return ValueTask.FromResult<IReadOnlyList<Problem>>([new Problem(ProblemSeverity.Error, CommonErrorCodes.ValueInvalidFormat.Value,
            new Dictionary<string, object?> { ["expected"] = "user group" }, entry.Ref, string.Empty, [])]);
    }

    public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) =>
        UsersAreDocuments ? [.. Users(content, "members"), .. Users(content, "managers")] : [];

    /// <summary>The document of a group.</summary>
    /// <param name="group">The group.</param>
    /// <returns>The document.</returns>
    internal static ConfigDocument Document(UserGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var translations = group.Name.Translations.Count == 0 ? null : new SortedDictionary<string, string>(group.Name.Translations.ToDictionary(t => t.Key, t => t.Value), StringComparer.Ordinal);
        var dto = new UserGroupDocument(new UserGroupName(group.Name.Default, translations), group.Description, [.. group.Members.Select(m => m.Value)], [.. group.Managers.Select(m => m.Value)]);
        return new ConfigDocument(new ConfigObjectRef(TypeName, group.Id.Value), group.Version, JsonSerializer.SerializeToElement(dto, UserGroupDocumentContext.Default.UserGroupDocument));
    }

    /// <summary>Reads a document.</summary>
    /// <param name="id">The group.</param>
    /// <param name="version">The version to give it.</param>
    /// <param name="content">The document.</param>
    /// <returns>The group, or <see langword="null"/> when the document is not one.</returns>
    internal static UserGroup? Read(Guid id, long version, JsonElement content)
    {
        try
        {
            return content.Deserialize(UserGroupDocumentContext.Default.UserGroupDocument) is { Name.Default: { Length: > 0 } name } dto
                ? new UserGroup(UserGroupId.From(id), new LocalizedName(name, dto.Name.Translations ?? new SortedDictionary<string, string>()), dto.Description,
                    [.. (dto.Members ?? []).Distinct().Select(UserId.From)], [.. (dto.Managers ?? []).Distinct().Select(UserId.From)], version)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static IEnumerable<ConfigObjectRef> Users(JsonElement content, string field) =>
        content.ValueKind == JsonValueKind.Object && content.TryGetProperty(field, out var users) && users.ValueKind == JsonValueKind.Array
            ? users.EnumerateArray().Where(u => u.ValueKind == JsonValueKind.String && Guid.TryParse(u.GetString(), out _)).Select(u => new ConfigObjectRef(UserType, Guid.Parse(u.GetString()!)))
            : [];
}

/// <summary>The JSON document of a group.</summary>
internal sealed record UserGroupDocument(UserGroupName Name, string? Description, List<Guid>? Members, List<Guid>? Managers);

/// <summary>The name in JSON, as in the other configuration documents.</summary>
internal sealed record UserGroupName(string Default, SortedDictionary<string, string>? Translations);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UserGroupDocument))]
internal sealed partial class UserGroupDocumentContext : JsonSerializerContext;
