using Watchpoint.Kernel.Ids;

namespace Watchpoint.Notifications.Contracts;

/// <summary>The calendars of quiet hours (SCH; wired by the host).</summary>
public interface IQuietHoursCalendar
{
    /// <summary>Whether the calendar is active (quiet) at the instant; unknown calendars are never active.</summary>
    /// <param name="calendarKey">The calendar key.</param>
    /// <param name="instant">The instant.</param>
    /// <returns>Whether it is active.</returns>
    bool IsActive(string calendarKey, DateTimeOffset instant);

    /// <summary>The next change of the calendar after the instant (the end of the quiet period when it is active).</summary>
    /// <param name="calendarKey">The calendar key.</param>
    /// <param name="after">The instant.</param>
    /// <returns>The next transition, or <see langword="null"/> when none is known.</returns>
    DateTimeOffset? NextTransition(string calendarKey, DateTimeOffset after);
}

/// <summary>An e-mail attachment's content.</summary>
/// <param name="FileName">The file name.</param>
/// <param name="ContentType">The media type.</param>
/// <param name="Content">The bytes.</param>
public sealed record AttachmentContent(string FileName, string ContentType, ReadOnlyMemory<byte> Content);

/// <summary>Reads the files attached to e-mails (FIL; wired by the host).</summary>
public interface IAttachmentSource
{
    /// <summary>Reads a file.</summary>
    /// <param name="file">The file.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The content, or <see langword="null"/> when it does not exist.</returns>
    Task<AttachmentContent?> ReadAsync(FileId file, CancellationToken ct);
}
