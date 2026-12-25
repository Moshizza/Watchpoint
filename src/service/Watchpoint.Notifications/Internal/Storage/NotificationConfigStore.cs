using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Contacts;
using Watchpoint.Notifications.Contracts.Subscriptions;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal.Rosters;

namespace Watchpoint.Notifications.Internal.Storage;

/// <summary>
/// Channels, template overrides, contacts, subscriptions and user settings (spec NOT §5, §6, §12), cached in memory: the router reads them
/// for every request. Writes go to the database and refresh the cache.
/// </summary>
/// <param name="factory">The context factory.</param>
internal sealed class NotificationConfigStore(IDbContextFactory<NotificationsDbContext> factory) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Snapshot? _snapshot;

    /// <summary>Raised after a change was written, here or by another node (cache refreshed).</summary>
    public event Action? Changed;

    public void Dispose() => _gate.Dispose();

    public async Task<Snapshot> GetAsync(CancellationToken ct) => _snapshot ?? await LoadAsync(ct).ConfigureAwait(false);

    /// <summary>Reloads the cache from the database.</summary>
    public async Task<Snapshot> LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var channels = await db.Channels.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
            var templates = await db.Templates.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
            var contacts = await db.Contacts.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
            var rosters = await db.Rosters.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
            var subscriptions = await db.Subscriptions.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
            var settings = await db.UserSettings.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
            var snapshot = new Snapshot(
                channels.Select(c => (c.Id, c.RowVersion, Document: NotificationsJson.Deserialize<ChannelDocument>(c.Document)!)).ToDictionary(c => c.Document.InstanceId, c => new StoredChannel(c.Id, c.Document, c.RowVersion), StringComparer.Ordinal),
                templates.Select(ToTemplate).ToDictionary(t => (t.Template.Key, t.Template.Channel, t.Template.Culture)),
                contacts.ToDictionary(c => new ContactId(c.Id), c => ToContact(new ContactId(c.Id), NotificationsJson.Deserialize<ContactDocument>(c.Document)!, c.RowVersion)),
                subscriptions.Select(ToSubscription).ToList(),
                settings.ToDictionary(s => UserId.From(s.UserId), s => NotificationsJson.Deserialize<UserNotificationSettings>(s.Document) ?? UserNotificationSettings.Default),
                rosters.ToDictionary(r => new RosterId(r.Id), r => new StoredRoster(new RosterId(r.Id), NotificationsJson.Deserialize<RosterDocument>(r.Document)!, r.RowVersion)));
            _snapshot = snapshot;
            return snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Loads what was written by a publish or by another node, and tells it.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task ReloadAsync(CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        Changed?.Invoke();
    }

    public async Task SaveChannelAsync(Guid id, ChannelDocument document, CancellationToken ct)
    {
        await WriteAsync(async db =>
        {
            var row = await db.Channels.AsTracking().FirstOrDefaultAsync(c => c.Id == id, ct).ConfigureAwait(false);
            if (row is null)
            {
                db.Channels.Add(new ChannelRecord { Id = id, InstanceId = document.InstanceId, Kind = (short)document.Kind, Document = NotificationsJson.Serialize(document), RowVersion = 1 });
            }
            else
            {
                row.InstanceId = document.InstanceId;
                row.Kind = (short)document.Kind;
                row.Document = NotificationsJson.Serialize(document);
                row.RowVersion++;
            }
        }, ct).ConfigureAwait(false);
    }

    public Task DeleteChannelAsync(Guid id, CancellationToken ct) =>
        WriteAsync(db => db.Channels.Where(c => c.Id == id).ExecuteDeleteAsync(ct), ct);

    public async Task SaveTemplateAsync(Guid id, NotificationTemplate template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        await WriteAsync(async db =>
        {
            var row = await db.Templates.AsTracking().FirstOrDefaultAsync(t => t.Id == id, ct).ConfigureAwait(false);
            if (row is null)
            {
                row = new TemplateRecord { Id = id, RowVersion = 0 };
                db.Templates.Add(row);
            }

            row.Key = template.Key;
            row.Kind = template.Kind.Value;
            row.Channel = (short)template.Channel;
            row.Culture = template.Culture;
            row.Subject = template.Subject;
            row.Body = template.Body;
            row.Format = (short)template.Format;
            row.RowVersion++;
        }, ct).ConfigureAwait(false);
    }

    public Task DeleteTemplateAsync(Guid id, CancellationToken ct) =>
        WriteAsync(db => db.Templates.Where(t => t.Id == id).ExecuteDeleteAsync(ct), ct);

    /// <summary>Creates or updates a contact; <paramref name="expectedVersion"/> (when given) must match the stored one.</summary>
    /// <returns>The new version, or <see langword="null"/> on a version conflict.</returns>
    public async Task<long?> SaveContactAsync(ContactId id, ContactDocument document, long? expectedVersion, CancellationToken ct)
    {
        long? version = null;
        await WriteAsync(async db =>
        {
            var row = await db.Contacts.AsTracking().FirstOrDefaultAsync(c => c.Id == id.Value, ct).ConfigureAwait(false);
            if (row is null)
            {
                if (expectedVersion is > 0)
                {
                    return;
                }

                row = new ContactRecord { Id = id.Value, RowVersion = 0 };
                db.Contacts.Add(row);
            }
            else if (expectedVersion is { } expected && expected != row.RowVersion)
            {
                return;
            }

            row.Document = NotificationsJson.Serialize(document);
            row.RowVersion++;
            version = row.RowVersion;
        }, ct).ConfigureAwait(false);
        return version;
    }

    public async Task<bool> DeleteContactAsync(ContactId id, CancellationToken ct)
    {
        var deleted = 0;
        await WriteAsync(async db => deleted = await db.Contacts.Where(c => c.Id == id.Value).ExecuteDeleteAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return deleted > 0;
    }

    /// <summary>Creates or updates a roster; <paramref name="expectedVersion"/> (when given) must match the stored one.</summary>
    /// <returns>The new version, or <see langword="null"/> on a version conflict.</returns>
    public async Task<long?> SaveRosterAsync(RosterId id, RosterDocument document, long? expectedVersion, CancellationToken ct)
    {
        long? version = null;
        await WriteAsync(async db =>
        {
            var row = await db.Rosters.AsTracking().FirstOrDefaultAsync(r => r.Id == id.Value, ct).ConfigureAwait(false);
            if (expectedVersion is { } expected && expected != (row?.RowVersion ?? 0))
            {
                return;
            }

            if (row is null)
            {
                row = new RosterRecord { Id = id.Value };
                db.Rosters.Add(row);
            }

            row.Document = NotificationsJson.Serialize(document);
            version = ++row.RowVersion;
        }, ct).ConfigureAwait(false);
        return version;
    }

    public async Task<bool> DeleteRosterAsync(RosterId id, CancellationToken ct)
    {
        var deleted = 0;
        await WriteAsync(async db => deleted = await db.Rosters.Where(r => r.Id == id.Value).ExecuteDeleteAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return deleted > 0;
    }

    public async Task SaveSubscriptionAsync(Subscription subscription, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var document = new SubscriptionDocument([.. subscription.Kinds.Select(k => k.Value)],
            new SubscriptionFilterDocument(subscription.Filter.MinPriority, [.. subscription.Filter.Locations.Select(l => l.Value)], subscription.Filter.Categories, subscription.Filter.DeviceTypes),
            subscription.Channels, subscription.QuietCalendar);
        await WriteAsync(async db =>
        {
            var row = await db.Subscriptions.AsTracking().FirstOrDefaultAsync(s => s.Id == subscription.Id.Value, ct).ConfigureAwait(false);
            if (row is null)
            {
                row = new SubscriptionRecord { Id = subscription.Id.Value, RowVersion = 0 };
                db.Subscriptions.Add(row);
            }

            row.UserId = subscription.User.Value;
            row.Document = NotificationsJson.Serialize(document);
            row.Enabled = subscription.Enabled;
            row.RowVersion++;
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteSubscriptionAsync(SubscriptionId id, CancellationToken ct)
    {
        var deleted = 0;
        await WriteAsync(async db => deleted = await db.Subscriptions.Where(s => s.Id == id.Value).ExecuteDeleteAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return deleted > 0;
    }

    public async Task SaveUserSettingsAsync(UserId user, UserNotificationSettings settings, CancellationToken ct)
    {
        await WriteAsync(async db =>
        {
            var row = await db.UserSettings.AsTracking().FirstOrDefaultAsync(s => s.UserId == user.Value, ct).ConfigureAwait(false);
            if (row is null)
            {
                row = new UserSettingsRecord { UserId = user.Value };
                db.UserSettings.Add(row);
            }

            row.Document = NotificationsJson.Serialize(settings);
        }, ct).ConfigureAwait(false);
    }

    private async Task WriteAsync(Func<NotificationsDbContext, Task> write, CancellationToken ct)
    {
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            await write(db).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await ReloadAsync(ct).ConfigureAwait(false);
    }

    private static StoredTemplate ToTemplate(TemplateRecord r) =>
        new(r.Id, new NotificationTemplate(r.Key, new NotificationKind(r.Kind), (ChannelKind)r.Channel, r.Culture, r.Subject, r.Body, (TemplateFormat)r.Format, r.RowVersion));

    internal static ExternalContact ToContact(ContactId id, ContactDocument d, long version) =>
        new(id, d.Name, d.Email, d.Phone, d.Language ?? "en", d.TimeZone, d.PreferredChannels ?? [ChannelKind.Email], d.Notes, version);

    private static Subscription ToSubscription(SubscriptionRecord r)
    {
        var d = NotificationsJson.Deserialize<SubscriptionDocument>(r.Document)!;
        var f = d.Filter ?? new SubscriptionFilterDocument();
        return new Subscription(new SubscriptionId(r.Id), UserId.From(r.UserId), [.. d.Kinds.Select(k => new NotificationKind(k))],
            new SubscriptionFilter(f.MinPriority, [.. (f.Locations ?? []).Select(LocationId.From)], f.Categories ?? [], f.DeviceTypes ?? []),
            d.Channels ?? [ChannelKind.Email], d.QuietCalendar, r.Enabled);
    }
}

/// <summary>A cached view of the configuration.</summary>
internal sealed record Snapshot(
    IReadOnlyDictionary<string, StoredChannel> Channels,
    IReadOnlyDictionary<(string Key, ChannelKind Channel, string Culture), StoredTemplate> Templates,
    IReadOnlyDictionary<ContactId, ExternalContact> Contacts,
    IReadOnlyList<Subscription> Subscriptions,
    IReadOnlyDictionary<UserId, UserNotificationSettings> UserSettings,
    IReadOnlyDictionary<RosterId, StoredRoster> Rosters)
{
    public UserNotificationSettings SettingsOf(UserId user) => UserSettings.GetValueOrDefault(user) ?? UserNotificationSettings.Default;
}

internal sealed record StoredChannel(Guid Id, ChannelDocument Document, long Version);

internal sealed record StoredTemplate(Guid Id, NotificationTemplate Template);
