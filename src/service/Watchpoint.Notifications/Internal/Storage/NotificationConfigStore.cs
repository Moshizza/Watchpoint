using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Contacts;
using Watchpoint.Notifications.Contracts.Subscriptions;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal.Rosters;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Notifications.Internal.Storage;

/// <summary>
/// Channels, template overrides, contacts, subscriptions and user settings (spec NOT §5, §6, §12), cached in memory: the router reads them
/// for every request. Writes go to the database and refresh the cache. What the site shares is checked and written in one transaction, against
/// what every node wrote (STO §7.4); the settings of a user are theirs alone.
/// </summary>
/// <param name="factory">The context factory.</param>
/// <param name="direct">The direct writes of the storage module; <see langword="null"/> in a test without it.</param>
internal sealed class NotificationConfigStore(IDbContextFactory<NotificationsDbContext> factory, IConfigurationWriter? direct = null) : IDisposable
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

    public Task<Result> SaveChannelAsync(Guid id, ChannelDocument document, CancellationToken ct) => SaveChannelAsync(id, document, null, ct);

    /// <summary>Creates or replaces a channel, unless <paramref name="check"/> refuses it.</summary>
    public Task<Result> SaveChannelAsync(Guid id, ChannelDocument document, Func<Snapshot, Error?>? check, CancellationToken ct) => WriteAsync(check, async (db, token) =>
    {
        var row = await db.Channels.AsTracking().FirstOrDefaultAsync(c => c.Id == id, token).ConfigureAwait(false);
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

        return null;
    }, ct);

    /// <summary>Deletes a channel, or answers <c>notifications.channel.not_found</c>.</summary>
    public Task<Result> DeleteChannelAsync(Guid id, CancellationToken ct) => WriteAsync(null, async (db, token) =>
        await db.Channels.Where(c => c.Id == id).ExecuteDeleteAsync(token).ConfigureAwait(false) == 0
            ? Error.NotFound(NotificationErrors.ChannelNotFound, ("id", id))
            : null, ct);

    public Task<Result> SaveTemplateAsync(Guid id, NotificationTemplate template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        return WriteAsync(null, async (db, token) =>
        {
            var row = await db.Templates.AsTracking().FirstOrDefaultAsync(t => t.Id == id, token).ConfigureAwait(false);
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
            return null;
        }, ct);
    }

    public Task<Result> DeleteTemplateAsync(Guid id, CancellationToken ct) => WriteAsync(null, async (db, token) =>
    {
        await db.Templates.Where(t => t.Id == id).ExecuteDeleteAsync(token).ConfigureAwait(false);
        return null;
    }, ct);

    /// <summary>Creates or updates a contact; <paramref name="expectedVersion"/> (when given) must match the stored one.</summary>
    /// <returns>The new version (1: created), <c>common.version.conflict</c>, or <c>notifications.contact.not_found</c> when a version of none is expected.</returns>
    public async Task<Result<long>> SaveContactAsync(ContactId id, ContactDocument document, long? expectedVersion, CancellationToken ct)
    {
        var version = 0L;
        var done = await WriteAsync(null, async (db, token) =>
        {
            var row = await db.Contacts.AsTracking().FirstOrDefaultAsync(c => c.Id == id.Value, token).ConfigureAwait(false);
            if (row is null)
            {
                if (expectedVersion is > 0)
                {
                    return Error.NotFound(NotificationErrors.ContactNotFound, ("id", id.Value));
                }

                row = new ContactRecord { Id = id.Value, RowVersion = 0 };
                db.Contacts.Add(row);
            }
            else if (expectedVersion is { } expected && expected != row.RowVersion)
            {
                return Stale(expected, row.RowVersion);
            }

            row.Document = NotificationsJson.Serialize(document);
            row.RowVersion++;
            version = row.RowVersion;
            return null;
        }, ct).ConfigureAwait(false);
        return done.IsSuccess ? version : done.Error;
    }

    /// <summary>Deletes a contact, or answers <c>notifications.contact.not_found</c>.</summary>
    public Task<Result> DeleteContactAsync(ContactId id, CancellationToken ct) => DeleteContactAsync(id, null, ct);

    /// <summary>Deletes a contact, unless <paramref name="check"/> refuses it.</summary>
    public Task<Result> DeleteContactAsync(ContactId id, Func<Snapshot, Error?>? check, CancellationToken ct) => WriteAsync(check, async (db, token) =>
        await db.Contacts.Where(c => c.Id == id.Value).ExecuteDeleteAsync(token).ConfigureAwait(false) == 0
            ? Error.NotFound(NotificationErrors.ContactNotFound, ("id", id.Value))
            : null, ct);

    /// <summary>Creates or updates a roster, unless <paramref name="check"/> refuses it; <paramref name="expectedVersion"/> (when given; 0: a new one) must match the stored one.</summary>
    /// <returns>The new version (1: created), <c>common.version.conflict</c>, or <c>notifications.roster.not_found</c> when a version of none is expected.</returns>
    public async Task<Result<long>> SaveRosterAsync(RosterId id, RosterDocument document, long? expectedVersion, Func<Snapshot, Error?>? check, CancellationToken ct)
    {
        var version = 0L;
        var done = await WriteAsync(check, async (db, token) =>
        {
            var row = await db.Rosters.AsTracking().FirstOrDefaultAsync(r => r.Id == id.Value, token).ConfigureAwait(false);
            if (expectedVersion is { } expected && expected != (row?.RowVersion ?? 0))
            {
                return row is null ? Error.NotFound(NotificationErrors.RosterNotFound, ("id", id.Value)) : Stale(expected, row.RowVersion);
            }

            if (row is null)
            {
                row = new RosterRecord { Id = id.Value };
                db.Rosters.Add(row);
            }

            row.Document = NotificationsJson.Serialize(document);
            version = ++row.RowVersion;
            return null;
        }, ct).ConfigureAwait(false);
        return done.IsSuccess ? version : done.Error;
    }

    /// <summary>Deletes a roster, or answers <c>notifications.roster.not_found</c>.</summary>
    public Task<Result> DeleteRosterAsync(RosterId id, CancellationToken ct) => WriteAsync(null, async (db, token) =>
        await db.Rosters.Where(r => r.Id == id.Value).ExecuteDeleteAsync(token).ConfigureAwait(false) == 0
            ? Error.NotFound(NotificationErrors.RosterNotFound, ("id", id.Value))
            : null, ct);

    public Task<Result> SaveSubscriptionAsync(Subscription subscription, CancellationToken ct) => SaveSubscriptionAsync(subscription, null, ct);

    /// <summary>Creates or replaces a subscription, unless <paramref name="check"/> refuses it.</summary>
    public Task<Result> SaveSubscriptionAsync(Subscription subscription, Func<Snapshot, Error?>? check, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var document = new SubscriptionDocument([.. subscription.Kinds.Select(k => k.Value)],
            new SubscriptionFilterDocument(subscription.Filter.MinPriority, [.. subscription.Filter.Locations.Select(l => l.Value)], subscription.Filter.Categories, subscription.Filter.DeviceTypes),
            subscription.Channels, subscription.QuietCalendar);
        return WriteAsync(check, async (db, token) =>
        {
            var row = await db.Subscriptions.AsTracking().FirstOrDefaultAsync(s => s.Id == subscription.Id.Value, token).ConfigureAwait(false);
            if (row is null)
            {
                row = new SubscriptionRecord { Id = subscription.Id.Value, RowVersion = 0 };
                db.Subscriptions.Add(row);
            }

            row.UserId = subscription.User.Value;
            row.Document = NotificationsJson.Serialize(document);
            row.Enabled = subscription.Enabled;
            row.RowVersion++;
            return null;
        }, ct);
    }

    /// <summary>Deletes a subscription of a user, or answers <c>notifications.subscription.not_found</c>.</summary>
    public Task<Result> DeleteSubscriptionAsync(SubscriptionId id, UserId owner, CancellationToken ct) => WriteAsync(null, async (db, token) =>
        await db.Subscriptions.Where(s => s.Id == id.Value && s.UserId == owner.Value).ExecuteDeleteAsync(token).ConfigureAwait(false) == 0
            ? Error.NotFound(NotificationErrors.SubscriptionNotFound, ("id", id.Value))
            : null, ct);

    /// <summary><c>common.version.conflict</c> with both versions.</summary>
    public static Error Stale(long expected, long current) =>
        CommonErrors.VersionConflict(expected.ToString(CultureInfo.InvariantCulture), current.ToString(CultureInfo.InvariantCulture));

    public async Task SaveUserSettingsAsync(UserId user, UserNotificationSettings settings, CancellationToken ct)
    {
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var row = await db.UserSettings.AsTracking().FirstOrDefaultAsync(s => s.UserId == user.Value, ct).ConfigureAwait(false);
            if (row is null)
            {
                row = new UserSettingsRecord { UserId = user.Value };
                db.UserSettings.Add(row);
            }

            row.Document = NotificationsJson.Serialize(settings);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await ReloadAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks against what is in force and writes, in one transaction; a refusal of either writes nothing. May run more than once, when another node wrote
    /// meanwhile (<see cref="IConfigurationWriter"/>).
    /// </summary>
    private async Task<Result> WriteAsync(Func<Snapshot, Error?>? check, Func<NotificationsDbContext, CancellationToken, Task<Error?>> write, CancellationToken ct)
    {
        var done = await (direct is null
            ? AttemptAsync(null, check, write, ct)
            : direct.WriteAsync(ConfigurationParts.Notifications, (attempt, token) => AttemptAsync(attempt, check, write, token), ct)).ConfigureAwait(false);
        return done.IsSuccess ? Result.Success() : done.Error;
    }

    private async Task<Result<bool>> AttemptAsync(IConfigurationWrite? attempt, Func<Snapshot, Error?>? check, Func<NotificationsDbContext, CancellationToken, Task<Error?>> write,
        CancellationToken ct)
    {
        if (check?.Invoke(await GetAsync(ct).ConfigureAwait(false)) is { } refused)
        {
            return refused;
        }

        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            if (attempt is not null)
            {
                db.Database.SetDbConnection(attempt.Connection, contextOwnsConnection: false);
                await db.Database.UseTransactionAsync(attempt.Transaction, ct).ConfigureAwait(false);
            }

            if (await write(db, ct).ConfigureAwait(false) is { } error)
            {
                return error;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (attempt is not null)
            {
                await attempt.CommitAsync(ct).ConfigureAwait(false);
            }
        }

        // It is written: whoever asked may leave, the node still has to know it.
        await ReloadAsync(CancellationToken.None).ConfigureAwait(false);
        return true;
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
