namespace Watchpoint.Notifications.Internal;

/// <summary>Settings of the module (section <c>Notifications</c>, spec NOT §13).</summary>
internal sealed class NotificationsOptions
{
    public const string Section = "Notifications";

    /// <summary>Gets or sets the deduplication window.</summary>
    public TimeSpan DedupWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets or sets when many alarm messages become one.</summary>
    public FloodOptions Flood { get; set; } = new();

    /// <summary>Gets or sets the push relay.</summary>
    public PushOptions Push { get; set; } = new();

    /// <summary>Gets or sets the retry delays of transient failures; the message is dead-lettered after the last one.</summary>
    public IList<TimeSpan> RetryDelays { get; set; } =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)];

    /// <summary>Gets or sets after how many failures a Critical message falls back to the recipient's next channel.</summary>
    public int CriticalFallbackAfter { get; set; } = 3;

    /// <summary>Gets or sets how long messages are kept.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(90);

    /// <summary>Gets or sets the public URL of the web client (deep links), e.g. <c>https://watchpoint.example.com</c>.</summary>
    public string? PublicWebUrl { get; set; }

    /// <summary>Gets or sets the scheme of mobile app links.</summary>
    public string MobileLinkScheme { get; set; } = "watchpoint://";

    /// <summary>Gets or sets the messages a worker claims at once.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>Gets or sets how long a claimed message stays reserved for its worker.</summary>
    public TimeSpan ClaimLease { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets or sets the poll interval of idle workers (they also wake on new messages).</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets the lifetime of a contact verification code.</summary>
    public TimeSpan VerificationCodeLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Gets or sets the wrong codes allowed per verification.</summary>
    public int VerificationMaxAttempts { get; set; } = 5;

    /// <summary>Gets or sets the size limit of rendered bodies (larger ones are truncated).</summary>
    public int MaxBodyBytes { get; set; } = 64 * 1024;

    /// <summary>Gets or sets the total size limit of e-mail attachments.</summary>
    public long MaxAttachmentBytes { get; set; } = 20 * 1024 * 1024;
}

/// <summary>The push relay (spec PSH §4).</summary>
internal sealed class PushOptions
{
    /// <summary>Gets or sets its address (<c>https</c>); without one there is no push.</summary>
    public string? RelayUrl { get; set; }
}

/// <summary>When many alarm messages to one address become one (spec NOT §11).</summary>
internal sealed class FloodOptions
{
    /// <summary>Gets or sets the alarm messages sent one by one in a window; 0 = never a summary.</summary>
    public int Threshold { get; set; } = 5;

    /// <summary>Gets or sets the window.</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(2);
}
