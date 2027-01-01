using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>What is kept of the last evaluation, in a file of the node (spec LIC §7).</summary>
internal sealed record StoredStatus(
    LicenceState State,
    List<PersistedStatusIssue> Issues,
    LicenceSummary? Licence,
    UsageQuotas? Quotas,
    List<string> Features,
    DateTimeOffset EvaluatedAt);

/// <summary>An issue of a <see cref="StoredStatus"/>.</summary>
internal sealed record PersistedStatusIssue(LicenceIssueKind Kind, DateTimeOffset Since, DateTimeOffset? GraceUntil, bool Ended = false);
