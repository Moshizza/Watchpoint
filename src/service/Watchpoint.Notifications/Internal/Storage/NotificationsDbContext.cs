using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Notifications.Internal.Storage;

/// <summary>The <c>wp_notifications</c> schema (spec NOT §12).</summary>
/// <param name="options">The EF options.</param>
/// <param name="info">Module name, naming and clock.</param>
internal class NotificationsDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Notifications";

    public const string SchemaName = "wp_notifications";

    public DbSet<RequestRecord> Requests => Set<RequestRecord>();

    public DbSet<MessageRecord> Messages => Set<MessageRecord>();

    public DbSet<ChannelRecord> Channels => Set<ChannelRecord>();

    public DbSet<TemplateRecord> Templates => Set<TemplateRecord>();

    public DbSet<ContactRecord> Contacts => Set<ContactRecord>();

    public DbSet<RosterRecord> Rosters => Set<RosterRecord>();

    public DbSet<RosterCallRecord> RosterCalls => Set<RosterCallRecord>();

    public DbSet<QuotaCounterRecord> QuotaCounters => Set<QuotaCounterRecord>();

    public DbSet<ModemRecord> Modems => Set<ModemRecord>();

    public DbSet<PushSiteRecord> PushSites => Set<PushSiteRecord>();

    public DbSet<PushPhoneRecord> PushPhones => Set<PushPhoneRecord>();

    public DbSet<PushRepeatRecord> PushRepeats => Set<PushRepeatRecord>();

    public DbSet<PushRemovalRecord> PushRemovals => Set<PushRemovalRecord>();

    public DbSet<SubscriptionRecord> Subscriptions => Set<SubscriptionRecord>();

    public DbSet<VerificationRecord> Verifications => Set<VerificationRecord>();

    public DbSet<UserSettingsRecord> UserSettings => Set<UserSettingsRecord>();

    public bool IsPostgres => Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(SchemaName);
        var postgres = IsPostgres;
        var json = postgres ? "jsonb" : null;

        modelBuilder.Entity<RequestRecord>(b =>
        {
            b.ToTable("requests");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Kind).HasColumnName("kind").IsRequired();
            b.Property(e => e.TemplateKey).HasColumnName("template_key");
            b.Property(e => e.Model).HasColumnName("model").HasColumnType(json).IsRequired();
            b.Property(e => e.Priority).HasColumnName("priority");
            b.Property(e => e.Context).HasColumnName("context").HasColumnType(json).IsRequired();
            b.Property(e => e.DedupKey).HasColumnName("dedup_key");
            b.Property(e => e.CreatedAt).HasColumnName("created_at");
            b.Property(e => e.Unreached).HasColumnName("unreached");
            b.HasIndex(e => e.CreatedAt, "ix_requests_unreached").HasDatabaseName("ix_requests_unreached").HasFilter("unreached IS NOT NULL");
            b.HasIndex(e => new { e.DedupKey, e.CreatedAt }).HasFilter("dedup_key IS NOT NULL");
            b.HasIndex(e => e.CreatedAt);
        });

        modelBuilder.Entity<MessageRecord>(b =>
        {
            b.ToTable("messages");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.RequestId).HasColumnName("request_id");
            b.Property(e => e.Kind).HasColumnName("kind").IsRequired();
            b.Property(e => e.RecipientKind).HasColumnName("recipient_kind").IsRequired();
            b.Property(e => e.RecipientId).HasColumnName("recipient_id");
            b.Property(e => e.RecipientLabel).HasColumnName("recipient_label").IsRequired();
            b.Property(e => e.Address).HasColumnName("address").IsRequired();
            b.Property(e => e.Channel).HasColumnName("channel");
            b.Property(e => e.ChannelInstance).HasColumnName("channel_instance");
            b.Property(e => e.Culture).HasColumnName("culture").IsRequired();
            b.Property(e => e.TimeZone).HasColumnName("time_zone").IsRequired();
            b.Property(e => e.Subject).HasColumnName("subject");
            b.Property(e => e.Body).HasColumnName("body").IsRequired();
            b.Property(e => e.TextBody).HasColumnName("text_body");
            b.Property(e => e.Priority).HasColumnName("priority");
            b.Property(e => e.Status).HasColumnName("status");
            b.Property(e => e.Attempts).HasColumnName("attempts");
            b.Property(e => e.NextAttemptAt).HasColumnName("next_attempt_at");
            b.Property(e => e.ClaimedUntil).HasColumnName("claimed_until");
            b.Property(e => e.ProviderMessageId).HasColumnName("provider_message_id");
            b.Property(e => e.Error).HasColumnName("error");
            b.Property(e => e.AlarmId).HasColumnName("alarm_id");
            b.Property(e => e.DeviceId).HasColumnName("device_id");
            b.Property(e => e.AlarmPartition).HasColumnName("alarm_partition");
            b.Property(e => e.FallbackChannels).HasColumnName("fallback_channels");
            b.Property(e => e.Attachments).HasColumnName("attachments");
            b.Property(e => e.AdmittedAt).HasColumnName("admitted_at");
            b.Property(e => e.SummaryId).HasColumnName("summary_id");
            b.Property(e => e.OnDuty).HasColumnName("on_duty");
            b.Property(e => e.QuietCalendar).HasColumnName("quiet_calendar");
            b.Property(e => e.CreatedAt).HasColumnName("created_at");
            b.Property(e => e.UpdatedAt).HasColumnName("updated_at");
            b.HasIndex(e => new { e.ChannelInstance, e.Status, e.Priority, e.NextAttemptAt });
            b.HasIndex(e => e.RequestId);
            b.HasIndex(e => e.AlarmId).HasFilter("alarm_id IS NOT NULL");
            b.HasIndex(e => e.CreatedAt);
            b.HasIndex(e => e.SummaryId).HasFilter("summary_id IS NOT NULL");
            b.HasIndex(e => e.ProviderMessageId).HasFilter("provider_message_id IS NOT NULL");
        });

        modelBuilder.Entity<ChannelRecord>(b =>
        {
            b.ToTable("channels");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.InstanceId).HasColumnName("instance_id").IsRequired();
            b.Property(e => e.Kind).HasColumnName("kind");
            b.Property(e => e.Document).HasColumnName("document").HasColumnType(json).IsRequired();
            b.Property(e => e.RowVersion).HasColumnName("row_version");
            b.HasIndex(e => e.InstanceId).IsUnique();
        });

        modelBuilder.Entity<TemplateRecord>(b =>
        {
            b.ToTable("templates");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Key).HasColumnName("key").IsRequired();
            b.Property(e => e.Kind).HasColumnName("kind").IsRequired();
            b.Property(e => e.Channel).HasColumnName("channel");
            b.Property(e => e.Culture).HasColumnName("culture").IsRequired();
            b.Property(e => e.Subject).HasColumnName("subject");
            b.Property(e => e.Body).HasColumnName("body").IsRequired();
            b.Property(e => e.Format).HasColumnName("format");
            b.Property(e => e.RowVersion).HasColumnName("row_version");
            b.HasIndex(e => new { e.Key, e.Channel, e.Culture }).IsUnique();
        });

        modelBuilder.Entity<ContactRecord>(b =>
        {
            b.ToTable("contacts");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Document).HasColumnName("document").HasColumnType(json).IsRequired();
            b.Property(e => e.RowVersion).HasColumnName("row_version");
        });

        modelBuilder.Entity<RosterRecord>(b =>
        {
            b.ToTable("rosters");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Document).HasColumnName("document").HasColumnType(json).IsRequired();
            b.Property(e => e.RowVersion).HasColumnName("row_version");
        });

        modelBuilder.Entity<RosterCallRecord>(b =>
        {
            b.ToTable("roster_calls");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.RequestId).HasColumnName("request_id");
            b.Property(e => e.AlarmId).HasColumnName("alarm_id");
            b.Property(e => e.AfterId).HasColumnName("after_id");
            b.Property(e => e.DueAt).HasColumnName("due_at");
            b.Property(e => e.Settled).HasColumnName("settled");
            b.Property(e => e.StepSeconds).HasColumnName("step_seconds");
            b.Property(e => e.Channels).HasColumnName("channels").HasColumnType(json);
            b.Property(e => e.People).HasColumnName("people").HasColumnType(json).IsRequired();
            b.Property(e => e.Turns).HasColumnName("turns").HasColumnType(json).IsRequired();
            b.HasIndex(e => e.DueAt);
            b.HasIndex(e => e.AfterId);
        });

        modelBuilder.Entity<QuotaCounterRecord>(b =>
        {
            b.ToTable("quota_counters");
            b.HasKey(e => new { e.Scope, e.WindowStart });
            b.Property(e => e.Scope).HasColumnName("scope");
            b.Property(e => e.WindowStart).HasColumnName("window_start");
            b.Property(e => e.Count).HasColumnName("count");
        });

        modelBuilder.Entity<ModemRecord>(b =>
        {
            b.ToTable("modems");
            b.HasKey(e => e.Instance);
            b.Property(e => e.Instance).HasColumnName("instance");
            b.Property(e => e.Holder).HasColumnName("holder");
            b.Property(e => e.HeldUntil).HasColumnName("held_until");
            b.Property(e => e.Status).HasColumnName("status");
            b.Property(e => e.Signal).HasColumnName("signal");
            b.Property(e => e.TriedPin).HasColumnName("tried_pin");
        });

        modelBuilder.Entity<PushSiteRecord>(b =>
        {
            b.ToTable("push_site");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(e => e.SiteId).HasColumnName("site_id").IsRequired();
            b.Property(e => e.Relays).HasColumnName("relays").HasColumnType(json).IsRequired();
            b.Property(e => e.RegisteredAt).HasColumnName("registered_at");
            b.Property(e => e.Problem).HasColumnName("problem");
            b.Property(e => e.ProblemSince).HasColumnName("problem_since");
            b.Property(e => e.ThrottledAt).HasColumnName("throttled_at");
        });
        modelBuilder.Entity<PushPhoneRecord>(b =>
        {
            b.ToTable("push_phones");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.UserId).HasColumnName("user_id");
            b.Property(e => e.Platform).HasColumnName("platform");
            b.Property(e => e.AppBundle).HasColumnName("app_bundle").IsRequired();
            b.Property(e => e.Language).HasColumnName("language").IsRequired();
            b.Property(e => e.DeviceHash).HasColumnName("device_hash").IsRequired();
            b.Property(e => e.SecretId).HasColumnName("secret_id");
            b.Property(e => e.RelayToken).HasColumnName("relay_token");
            b.Property(e => e.RegisteredAt).HasColumnName("registered_at");
            b.Property(e => e.RenewedAt).HasColumnName("renewed_at");
            b.Property(e => e.Attempts).HasColumnName("attempts");
            b.Property(e => e.NextAttemptAt).HasColumnName("next_attempt_at");
            b.Property(e => e.Problem).HasColumnName("problem");
            b.HasIndex(e => e.UserId);
            b.HasIndex(e => e.DeviceHash).IsUnique();
        });
        modelBuilder.Entity<PushRepeatRecord>(b =>
        {
            b.ToTable("push_repeats");
            b.HasKey(e => new { e.MessageId, e.PhoneId });
            b.Property(e => e.MessageId).HasColumnName("message_id");
            b.Property(e => e.PhoneId).HasColumnName("phone_id");
            b.Property(e => e.Until).HasColumnName("until");
            b.Property(e => e.NextAt).HasColumnName("next_at");
            b.Property(e => e.Attempts).HasColumnName("attempts");
            b.Property(e => e.Detailed).HasColumnName("detailed");
            b.HasIndex(e => e.NextAt);
        });
        modelBuilder.Entity<PushRemovalRecord>(b =>
        {
            b.ToTable("push_removals");
            b.HasKey(e => e.RelayToken);
            b.Property(e => e.RelayToken).HasColumnName("relay_token");
            b.Property(e => e.RemovedAt).HasColumnName("removed_at");
        });
        modelBuilder.Entity<SubscriptionRecord>(b =>
        {
            b.ToTable("subscriptions");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.UserId).HasColumnName("user_id");
            b.Property(e => e.Document).HasColumnName("document").HasColumnType(json).IsRequired();
            b.Property(e => e.Enabled).HasColumnName("enabled");
            b.Property(e => e.RowVersion).HasColumnName("row_version");
            b.HasIndex(e => e.UserId);
        });

        modelBuilder.Entity<VerificationRecord>(b =>
        {
            b.ToTable("verifications");
            b.HasKey(e => new { e.UserId, e.Channel });
            b.Property(e => e.UserId).HasColumnName("user_id");
            b.Property(e => e.Channel).HasColumnName("channel");
            b.Property(e => e.Address).HasColumnName("address").IsRequired();
            b.Property(e => e.CodeHash).HasColumnName("code_hash");
            b.Property(e => e.ExpiresAt).HasColumnName("expires_at");
            b.Property(e => e.Attempts).HasColumnName("attempts");
            b.Property(e => e.VerifiedAt).HasColumnName("verified_at");
        });

        modelBuilder.Entity<UserSettingsRecord>(b =>
        {
            b.ToTable("user_settings");
            b.HasKey(e => e.UserId);
            b.Property(e => e.UserId).HasColumnName("user_id");
            b.Property(e => e.Document).HasColumnName("document").HasColumnType(json).IsRequired();
        });

        if (!postgres)
        {
            // SQLite (unit tests) neither compares nor orders DateTimeOffset: store UTC ticks, which keep the order.
            foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(t => t.GetProperties())
                         .Where(p => p.ClrType == typeof(DateTimeOffset) || p.ClrType == typeof(DateTimeOffset?)))
            {
                property.SetValueConverter(new DateTimeOffsetToBinaryConverter());
            }
        }
    }
}

/// <summary>The PostgreSQL context (migrations).</summary>
/// <param name="options">The EF options.</param>
/// <param name="info">Module name, naming and clock.</param>
internal sealed class NotificationsPostgresDbContext(DbContextOptions options, StorageContextInfo info) : NotificationsDbContext(options, info);

internal sealed class RequestRecord
{
    public Guid Id { get; set; }

    public string Kind { get; set; } = string.Empty;

    public string? TemplateKey { get; set; }

    public string Model { get; set; } = "{}";

    public short Priority { get; set; }

    public string Context { get; set; } = "{}";

    public string? DedupKey { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Gets or sets why a message about an alarm reached nobody; <see langword="null"/> when it did, or still may.</summary>
    public string? Unreached { get; set; }
}

internal sealed class MessageRecord
{
    public Guid Id { get; set; }

    public Guid RequestId { get; set; }

    public string Kind { get; set; } = string.Empty;

    public string RecipientKind { get; set; } = string.Empty;

    public Guid? RecipientId { get; set; }

    public string RecipientLabel { get; set; } = string.Empty;

    public string Address { get; set; } = string.Empty;

    public short Channel { get; set; }

    public string? ChannelInstance { get; set; }

    public string Culture { get; set; } = "en";

    public string TimeZone { get; set; } = "UTC";

    public string? Subject { get; set; }

    public string Body { get; set; } = string.Empty;

    public string? TextBody { get; set; }

    public short Priority { get; set; }

    public short Status { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset? NextAttemptAt { get; set; }

    public DateTimeOffset? ClaimedUntil { get; set; }

    public string? ProviderMessageId { get; set; }

    public string? Error { get; set; }

    public Guid? AlarmId { get; set; }

    public Guid? DeviceId { get; set; }

    public int? AlarmPartition { get; set; }

    public string? FallbackChannels { get; set; }

    /// <summary>Gets or sets when it was counted against the quota: once, however often it is tried.</summary>
    public DateTimeOffset? AdmittedAt { get; set; }

    /// <summary>Gets or sets the summary that stands for it.</summary>
    public Guid? SummaryId { get; set; }

    /// <summary>Gets or sets whether a roster called this person: the message does not wait for room in a quota (spec NOT §11).</summary>
    public bool OnDuty { get; set; }

    /// <summary>Gets or sets the quiet hours that a repeat by push keeps to (spec PSH §4.5); <see langword="null"/>: none.</summary>
    public string? QuietCalendar { get; set; }

    public string? Attachments { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class ChannelRecord
{
    public Guid Id { get; set; }

    public string InstanceId { get; set; } = string.Empty;

    public short Kind { get; set; }

    public string Document { get; set; } = "{}";

    public long RowVersion { get; set; }
}

internal sealed class TemplateRecord
{
    public Guid Id { get; set; }

    public string Key { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    public short Channel { get; set; }

    public string Culture { get; set; } = "en";

    public string? Subject { get; set; }

    public string Body { get; set; } = string.Empty;

    public short Format { get; set; }

    public long RowVersion { get; set; }
}

internal sealed class ContactRecord
{
    public Guid Id { get; set; }

    public string Document { get; set; } = "{}";

    public long RowVersion { get; set; }
}

internal sealed class RosterRecord
{
    public Guid Id { get; set; }

    public string Document { get; set; } = "{}";

    public long RowVersion { get; set; }
}

/// <summary>The next call of a roster (spec NOT §10), stored with the messages of the call before it.</summary>
internal sealed class RosterCallRecord
{
    /// <summary>Gets or sets the id, which becomes the id of the request of the call: two nodes make it once.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the first request, which has the content.</summary>
    public Guid RequestId { get; set; }

    /// <summary>Gets or sets the request of the call before this one: when its messages to <see cref="People"/> all fail, this call is made at once.</summary>
    public Guid AfterId { get; set; }

    public Guid AlarmId { get; set; }

    /// <summary>Gets or sets when the call is made; <see langword="null"/>: only when nobody of the call before is reached.</summary>
    public DateTimeOffset? DueAt { get; set; }

    /// <summary>Gets or sets whether somebody of the call before was reached: then only the time counts.</summary>
    public bool Settled { get; set; }

    public int StepSeconds { get; set; }

    public string? Channels { get; set; }

    /// <summary>Gets or sets who was called before (<see cref="Routing.NotificationRouter.RecipientKey(string, Guid?, short, string)"/>).</summary>
    public string People { get; set; } = "[]";

    /// <summary>Gets or sets who is called, turn by turn; the last one is the fallback.</summary>
    public string Turns { get; set; } = "[]";
}

/// <summary>The messages counted in one window, for a channel instance or one address of it.</summary>
internal sealed class QuotaCounterRecord
{
    public string Scope { get; set; } = string.Empty;

    public DateTimeOffset WindowStart { get; set; }

    public int Count { get; set; }
}

/// <summary>A GSM modem: which node uses it, and how it is.</summary>
internal sealed class ModemRecord
{
    public string Instance { get; set; } = string.Empty;

    /// <summary>Gets or sets the process that uses it.</summary>
    public Guid? Holder { get; set; }

    public DateTimeOffset HeldUntil { get; set; }

    public string? Status { get; set; }

    public int? Signal { get; set; }

    /// <summary>Gets or sets the PIN (its secret) that was tried and not accepted yet.</summary>
    public Guid? TriedPin { get; set; }
}

/// <summary>The site as the push relay knows it (spec PSH §4.2): one row.</summary>
internal sealed class PushSiteRecord
{
    public const int Only = 1;

    public int Id { get; set; }

    public string SiteId { get; set; } = string.Empty;

    /// <summary>Gets or sets the addresses of the relay, the best one first.</summary>
    public string Relays { get; set; } = "[]";

    public DateTimeOffset RegisteredAt { get; set; }

    public string? Problem { get; set; }

    public DateTimeOffset? ProblemSince { get; set; }

    public DateTimeOffset? ThrottledAt { get; set; }
}

/// <summary>A phone that gets messages (spec PSH §4.3).</summary>
internal sealed class PushPhoneRecord
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public short Platform { get; set; }

    public string AppBundle { get; set; } = string.Empty;

    public string Language { get; set; } = "en";

    /// <summary>Gets or sets the SHA-256 of the token of Apple or Google: a phone is there once.</summary>
    public string DeviceHash { get; set; } = string.Empty;

    /// <summary>Gets or sets the secret with the key of the phone and its token of Apple or Google.</summary>
    public Guid SecretId { get; set; }

    /// <summary>Gets or sets the token under which the relay knows it; <see langword="null"/>: push is pending.</summary>
    public string? RelayToken { get; set; }

    public DateTimeOffset RegisteredAt { get; set; }

    public DateTimeOffset RenewedAt { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public string? Problem { get; set; }
}

/// <summary>A message that one phone did not get yet (spec PSH §4.5).</summary>
internal sealed class PushRepeatRecord
{
    public Guid MessageId { get; set; }

    public Guid PhoneId { get; set; }

    /// <summary>Gets or sets until when it is of use.</summary>
    public DateTimeOffset Until { get; set; }

    public DateTimeOffset NextAt { get; set; }

    public int Attempts { get; set; }

    public bool Detailed { get; set; }
}

/// <summary>A phone that is gone here and may still be at the relay.</summary>
internal sealed class PushRemovalRecord
{
    public string RelayToken { get; set; } = string.Empty;

    public DateTimeOffset RemovedAt { get; set; }
}

internal sealed class SubscriptionRecord
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string Document { get; set; } = "{}";

    public bool Enabled { get; set; }

    public long RowVersion { get; set; }
}

internal sealed class VerificationRecord
{
    public Guid UserId { get; set; }

    public short Channel { get; set; }

    public string Address { get; set; } = string.Empty;

    public string? CodeHash { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset? VerifiedAt { get; set; }
}

internal sealed class UserSettingsRecord
{
    public Guid UserId { get; set; }

    public string Document { get; set; } = "{}";
}
