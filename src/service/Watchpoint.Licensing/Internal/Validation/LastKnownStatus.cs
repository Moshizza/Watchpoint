using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Storage;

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

/// <summary>
/// The last known status, so that a node that starts without the database behaves as it did before. A file that is
/// missing or cannot be read is ignored: the state is then unknown, which restricts nothing.
/// </summary>
internal sealed class LastKnownStatus(string filePath, ILogger logger)
{
    public StoredStatus? Read()
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return null;
            }

            var stored = JsonSerializer.Deserialize(File.ReadAllText(filePath), LicensingJsonContext.Default.StoredStatus);
            return stored is { Issues: not null, Features: not null } && Enum.IsDefined(stored.State) ? stored : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Write(StoredStatus status)
    {
        try
        {
            AtomicFile.Write(filePath, JsonSerializer.Serialize(status, LicensingJsonContext.Default.StoredStatus));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LicensingLog.StateNotStored(logger, ex);
        }
    }
}
