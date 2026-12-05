using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Configuration;

namespace Watchpoint.Rights.Internal.Copy;

/// <summary>An operation as stored: the public record plus the identities of the grants the copy gave (drift, RGT §9).</summary>
/// <param name="Operation">The operation.</param>
/// <param name="Given">The canonical identities of the translated source grants that were not skipped.</param>
internal sealed record StoredOperation(CopyOperation Operation, IReadOnlyList<string> Given);

/// <summary>JSON of the stored copy operations (<c>wp_rights.copy_operations</c>: <c>request</c> and <c>applied</c>).</summary>
internal static class CopyJson
{
    public static string Request(CopyRequest r) => JsonSerializer.Serialize(new RequestDto(r.Source.Value, [.. r.TargetUsers.Select(u => u.Value)],
        [.. r.TargetGroups.Select(g => g.Value)], (int)r.What, r.Mode.ToString(), [.. r.ScopeTranslation.Select(m => new MappingDto(m.Kind.ToString(), m.From, m.To))],
        r.Exclusions.SkipAdministrators, r.Exclusions.SkipDisabled, r.Exclusions.KeepManualGrantsFor?.Select(p => p.Value).ToList(), r.Reason), CopyJsonContext.Default.RequestDto);

    public static CopyRequest Request(string json)
    {
        var d = JsonSerializer.Deserialize(json, CopyJsonContext.Default.RequestDto)!;
        return new CopyRequest(UserId.From(d.Source), [.. d.TargetUsers.Select(UserId.From)], [.. d.TargetGroups.Select(UserGroupId.From)], (CopyWhat)d.What,
            Enum.Parse<CopyMode>(d.Mode), [.. d.ScopeTranslation.Select(m => new ScopeMapping(Enum.Parse<ScopeEntityKind>(m.Kind), m.From, m.To))],
            new CopyExclusions(d.SkipAdministrators, d.SkipDisabled, d.KeepManualGrantsFor?.Select(PermissionCode.FromTrusted).ToList()), d.Reason);
    }

    public static string Applied(StoredOperation s) => JsonSerializer.Serialize(new AppliedDto([.. s.Operation.Applied.Select(Target)], [.. s.Given],
        s.Operation.FieldFailures is { Count: > 0 } f ? [.. f] : null), CopyJsonContext.Default.AppliedDto);

    public static (IReadOnlyList<TargetPreview> Applied, IReadOnlyList<string> Given, IReadOnlyList<FieldWriteFailure>? FieldFailures) Applied(string json)
    {
        var d = JsonSerializer.Deserialize(json, CopyJsonContext.Default.AppliedDto)!;
        return ([.. d.Targets.Select(Target)], d.Given, d.FieldFailures);
    }

    private static TargetDto Target(TargetPreview t) => new(t.User.Value, t.DisplayName, t.Status.ToString(), t.SkipReason,
        [.. t.Grants.Select(g => new GrantDiffDto(g.Kind.ToString(), g.Before is null ? null : GrantDto.Of(g.Before), g.After is null ? null : GrantDto.Of(g.After)))],
        [.. t.Fields], [.. t.SkippedGrants.Select(s => new SkippedDto(GrantDto.Of(s.Grant), s.ReasonCode))]);

    private static TargetPreview Target(TargetDto t)
    {
        var user = UserId.From(t.User);
        return new TargetPreview(user, t.DisplayName, Enum.Parse<TargetStatus>(t.Status), t.SkipReason,
            [.. t.Grants.Select(g => new GrantDiff(Enum.Parse<DiffKind>(g.Kind), g.Before?.ToGrant(user), g.After?.ToGrant(user)))],
            [.. t.Fields], [.. t.Skipped.Select(s => new SkippedGrant(s.Grant.ToGrant(user), s.ReasonCode))]);
    }
}

internal sealed record RequestDto(Guid Source, List<Guid> TargetUsers, List<Guid> TargetGroups, int What, string Mode, List<MappingDto> ScopeTranslation,
    bool SkipAdministrators, bool SkipDisabled, List<string>? KeepManualGrantsFor, string? Reason);

internal sealed record MappingDto(string Kind, Guid From, Guid To);

internal sealed record AppliedDto(List<TargetDto> Targets, List<string> Given, List<FieldWriteFailure>? FieldFailures = null);

internal sealed record TargetDto(Guid User, string DisplayName, string Status, string? SkipReason, List<GrantDiffDto> Grants, List<FieldDiff> Fields, List<SkippedDto> Skipped);

internal sealed record GrantDiffDto(string Kind, GrantDto? Before, GrantDto? After);

internal sealed record SkippedDto(GrantDto Grant, string ReasonCode);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RequestDto))]
[JsonSerializable(typeof(AppliedDto))]
internal sealed partial class CopyJsonContext : JsonSerializerContext;
