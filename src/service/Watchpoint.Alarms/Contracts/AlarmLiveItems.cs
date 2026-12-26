using MessagePack;

namespace Watchpoint.Alarms.Contracts;

/// <summary>An alarm on the live wire (spec ALM §8, topic <c>alarms</c>): a snapshot item, or a delta after a transition. <paramref name="Removed"/> tells the client the alarm no longer matches its filter (closed, or out of the filter).</summary>
/// <param name="Id">The alarm.</param>
/// <param name="RuleId">The rule.</param>
/// <param name="RuleKey">The rule key.</param>
/// <param name="Device">The source device; <see langword="null"/> for a system alarm.</param>
/// <param name="State">The state, camel case.</param>
/// <param name="Priority">The priority.</param>
/// <param name="Band">The priority band name.</param>
/// <param name="TitleKey">The translation key of the title.</param>
/// <param name="TitleArgs">The arguments of the title.</param>
/// <param name="RaisedAt">When it was raised.</param>
/// <param name="LastOccurrenceAt">The latest occurrence.</param>
/// <param name="Count">The number of occurrences.</param>
/// <param name="ConditionActive">Whether the source is still abnormal.</param>
/// <param name="AcknowledgedAt">When acknowledged.</param>
/// <param name="AcknowledgedBy">Who acknowledged.</param>
/// <param name="OwnerUser">The owning user.</param>
/// <param name="OwnerGroup">The owning group.</param>
/// <param name="ShelvedUntil">When the shelving ends.</param>
/// <param name="ProcedureId">The procedure.</param>
/// <param name="EscalationLevel">The escalation level.</param>
/// <param name="Removed">The alarm leaves the subscription.</param>
/// <param name="LouderSound">An escalation step asked for a louder sound (ALM §11).</param>
/// <param name="AcknowledgedByName">The display name of who acknowledged; <see langword="null"/> when unknown or deleted.</param>
/// <param name="OwnerUserName">The display name of the owning user; <see langword="null"/> when unknown or deleted.</param>
/// <param name="OwnerGroupName">The name of the owning group in the reader's language; <see langword="null"/> when unknown or deleted.</param>
/// <param name="MayAcknowledge">Whether the reader holds the right to acknowledge it (ALM §7.3).</param>
[MessagePackObject]
public sealed record AlarmDto(
    [property: Key(0)] Guid Id,
    [property: Key(1)] Guid RuleId,
    [property: Key(2)] string RuleKey,
    [property: Key(3)] Guid? Device,
    [property: Key(4)] string State,
    [property: Key(5)] int Priority,
    [property: Key(6)] string Band,
    [property: Key(7)] string TitleKey,
    [property: Key(8)] IReadOnlyDictionary<string, string> TitleArgs,
    [property: Key(9)] DateTimeOffset RaisedAt,
    [property: Key(10)] DateTimeOffset LastOccurrenceAt,
    [property: Key(11)] int Count,
    [property: Key(12)] bool ConditionActive,
    [property: Key(13)] DateTimeOffset? AcknowledgedAt,
    [property: Key(14)] Guid? AcknowledgedBy,
    [property: Key(15)] Guid? OwnerUser,
    [property: Key(16)] Guid? OwnerGroup,
    [property: Key(17)] DateTimeOffset? ShelvedUntil,
    [property: Key(18)] Guid? ProcedureId,
    [property: Key(19)] int EscalationLevel,
    [property: Key(20)] bool Removed = false,
    [property: Key(21)] bool LouderSound = false,
    [property: Key(22)] string? AcknowledgedByName = null,
    [property: Key(23)] string? OwnerUserName = null,
    [property: Key(24)] string? OwnerGroupName = null,
    [property: Key(25)] bool MayAcknowledge = false);
