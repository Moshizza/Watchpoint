using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Notifications.Internal.Routing;

/// <summary>Answers with the rules of the router, so that what is shown is what would happen.</summary>
internal sealed class NotificationReach(RecipientResolver recipients, NotificationConfigStore config, VerifiedAddresses verified, OutboxStore outbox, TimeProvider time,
    IUserGroupService? groups = null) : INotificationReach
{
    public async Task<IReadOnlyList<ReachablePerson>> PeopleAsync(IReadOnlyList<RecipientRef> who, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(who);
        var snapshot = await config.GetAsync(ct).ConfigureAwait(false);
        var addresses = await verified.GetAsync(recipients.Users(who), skip: false, ct).ConfigureAwait(false);
        var people = new Dictionary<RecipientRef, ReachablePerson>();
        foreach (var one in who)
        {
            string? problem = null;
            var found = recipients.Resolve([one], NotificationKind.LicenceWarning, snapshot, addresses, time.GetUtcNow(), (_, why) => problem = why == "unknown" ? why : "disabled");
            foreach (var person in found)
            {
                RecipientRef key = person.User is { } user ? new RecipientRef.User(user) : new RecipientRef.Contact(new ContactId(person.Id ?? Guid.Empty));
                people.TryAdd(key, new ReachablePerson(key, person.Label, null, State(person.Email, person.EmailVerified), State(person.Phone, person.PhoneVerified)));
            }

            if (found.Count == 0)
            {
                people.TryAdd(one, new ReachablePerson(one, NameOf(one), one is RecipientRef.Group && problem != "unknown" ? "empty" : problem, AddressState.Missing, AddressState.Missing));
            }
        }

        return [.. people.Values];
    }

    public async Task<IReadOnlyList<string>> NamesAsync(IReadOnlyList<RecipientRef> who, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(who);
        var contacts = (await config.GetAsync(ct).ConfigureAwait(false)).Contacts;
        return [.. who.Select(w => w is RecipientRef.Contact c ? contacts.GetValueOrDefault(c.Id)?.Name ?? string.Empty : NameOf(w))];
    }

    public async Task<IReadOnlyList<ReadyChannel>> ChannelsAsync(CancellationToken ct)
    {
        var snapshot = await config.GetAsync(ct).ConfigureAwait(false);
        StoredChannel?[] single = [MessageFactory.Instance(snapshot, ChannelKind.Email, string.Empty), MessageFactory.Instance(snapshot, ChannelKind.Sms, string.Empty)];
        return [.. single.OfType<StoredChannel>().Concat(snapshot.Channels.Values.Where(c => c.Document is { Kind: ChannelKind.Webhook, Enabled: true })
            .OrderBy(c => c.Document.InstanceId, StringComparer.Ordinal)).Select(c => new ReadyChannel(c.Document.Kind, c.Document.InstanceId, QuotaLimits.Of(c.Document).LicenceFits))];
    }

    public async Task<IReadOnlyList<NotificationMessageDto>> MessagesAsync(IReadOnlyCollection<Guid> requests, CancellationToken ct) =>
        [.. (await outbox.OfRequestsAsync(requests, ct).ConfigureAwait(false)).Select(NotificationRouter.ToDto)];

    private static AddressState State(string? address, bool verified) =>
        string.IsNullOrEmpty(address) ? AddressState.Missing : verified ? AddressState.Usable : AddressState.NotVerified;

    private string NameOf(RecipientRef one) => one switch
    {
        RecipientRef.User u => recipients.NameOf(u.Id) ?? string.Empty,
        RecipientRef.Group g when groups?.Get(g.Id).TryGetValue(out var group, out _) == true => group.Name.Default,
        _ => string.Empty,
    };
}
