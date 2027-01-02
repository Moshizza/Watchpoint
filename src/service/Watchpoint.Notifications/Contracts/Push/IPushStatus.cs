namespace Watchpoint.Notifications.Contracts.Push;

/// <summary>How mobile push stands (spec PSH §4.6).</summary>
public interface IPushStatus
{
    /// <summary>Reads it.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>How it stands; <see langword="null"/> when the site does not use it.</returns>
    Task<PushHealth?> PushAsync(CancellationToken ct);
}

/// <summary>How mobile push stands.</summary>
/// <param name="Problem">What keeps the site from sending, a code of <c>notifications.push.*</c>, or <see langword="null"/>.</param>
/// <param name="Since">Since when, where it is known.</param>
/// <param name="ThrottledAt">When a message was last refused because there were too many.</param>
/// <param name="Pending">The phones that the relay does not know for more than an hour.</param>
public sealed record PushHealth(string? Problem, DateTimeOffset? Since, DateTimeOffset? ThrottledAt, int Pending);
