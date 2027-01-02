using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Protocol;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.State.Contracts;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>What this site knows, as <see cref="Outgoing"/> reads it.</summary>
internal sealed record SiteData(
    ILogRecordTypeRegistry Records, IEventProjector Events, ISystemEventCatalogue SystemEvents, IAlarmQuery Alarms, IAlarmHistoryReader AlarmRules, IAlarmVisibility AlarmVisibility,
    PersonalData Personal, ITypeCatalog Types, IUserDirectory Users, IRightsEvaluator Rights, LocalSite Site);

/// <summary>
/// The only place where something of this site becomes an item for another one (spec FED §6, §7): the filter of the link and the rights of its identity decide whether, and
/// personal data goes along only when both allow it. What no rule names stays here.
/// </summary>
internal sealed class Outgoing(SiteData data, FederationFilter filter, Sight sight, ErasedBefore erased, DateTimeOffset? personalFrom = null)
{
    private const int MaxText = 2_000;

    public FederationFilter Filter => filter;

    public Sight Sight => sight;

    /// <summary>The item of a record of the log, or <see langword="null"/> when it does not leave the site.</summary>
    public Item? Of(LogRecord record)
    {
        var kind = record.Envelope.Kind;
        return kind.StartsWith("alarm.", StringComparison.Ordinal)
            ? HistoryRecordKinds.AlarmKinds.Contains(kind) ? Alarm(record) : null
            : kind is RecordKinds.Event or HistoryRecordKinds.SysEvent or HistoryRecordKinds.OperatorNote ? Event(record) : null;
    }

    public bool Lets(Alarm alarm) =>
        FilterRules.Lets(filter.Alarms, alarm.RuleId.Value, alarm.Priority) && sight.Alarm(alarm.Id.Value, alarm.RuleId.Value, alarm.Source.Device?.Value, alarm.Priority);

    /// <summary>An alarm as it is open now.</summary>
    public Item? Of(Alarm alarm)
    {
        var device = alarm.Source.Device?.Value;
        if (!Lets(alarm))
        {
            return null;
        }

        var (key, args) = Title(alarm.Title, alarm.RuleKey, device, alarm.RaisedAt);
        return Make(ItemKinds.Alarm, alarm.Id.Value, alarm.LastOccurrenceAt, new AlarmDocument(
            alarm.Id.Value, "open", alarm.RuleId.Value, alarm.RuleKey, data.AlarmRules.RuleName(alarm.RuleKey), Enum.Parse<AlarmHistoryState>(alarm.State.ToString()), alarm.Priority, alarm.Count, key, args,
            device, alarm.RaisedAt, alarm.LastOccurrenceAt, alarm.AcknowledgedAt, Operator(alarm.AcknowledgedBy?.Value, device, alarm.RaisedAt), alarm.ResolvedAt, alarm.ClosedAt, Operator(alarm.ClosedBy?.Value, device, alarm.RaisedAt),
            null, null, alarm.EscalationLevel, SeesPersonal(device, alarm.RaisedAt)));
    }

    /// <summary>The state of a device.</summary>
    public Item? Of(DeviceState state)
    {
        if (filter.States is null || state.Kind != EntityKind.Device || !sight.Device(DeviceId.From(state.EntityId)))
        {
            return null;
        }

        var properties = new Dictionary<string, PropertyDocument>(StringComparer.Ordinal);
        List<string> personal = [];
        var (sees, known) = (SeesPersonal(state.EntityId, DateTimeOffset.MaxValue), state.Type is { } type && data.Types.Get(type).IsSuccess);
        foreach (var (path, property) in state.Properties.Where(p => FilterRules.Lets(filter.States, p.Key.Value)))
        {
            var value = property.Value;
            var clear = value is { } v ? data.Personal.Clear(state.Type, path, v) : value;
            if (sees && (!known || clear != value || data.Personal.In(state.Type, path)))
            {
                personal.Add(path.Value);
            }

            var at = property.SourceTime ?? property.ReceivedTime;
            var gone = value is { } old && erased.People.Any(e => at <= e.Before && PersonalData.RefersTo(path, old, e.Person!));
            properties[path.Value] = new PropertyDocument(sees && !gone ? value : clear, state.ServerUnavailable ? Quality.Stale : property.Quality, property.SourceTime ?? property.ReceivedTime);
        }

        return Make(ItemKinds.State, state.EntityId, state.UpdatedAt, new StateDocument(
            state.EntityId, state.Summary.State, state.Summary.UnderlyingState, state.Health.Connectivity, state.Health.Faults, state.ServerUnavailable, properties, personal, state.UpdatedAt));
    }

    /// <summary>A device with its place: without the notes, addresses and fields that people wrote.</summary>
    public Item? Of(Device device, DateTimeOffset at) => !sight.Device(device.Id) ? null : Make(ItemKinds.Device, device.Id.Value, at, new DeviceDocument(
        device.Id.Value, device.DisplayName?.Default ?? device.VendorName, device.Type.Id.Value, device.Type.Version.ToString(), device.LocationId.Value, device.Enabled, device.Maintenance));

    public Item? Of(Location location, DateTimeOffset at) => !sight.Location(location.Id) ? null : Make(ItemKinds.Location, location.Id.Value, at, new LocationDocument(
        location.Id.Value, location.ParentId?.Value, location.Name, JsonNamingPolicy.CamelCase.ConvertName(location.Kind.ToString()), location.SortOrder));

    public Item Make<T>(string kind, Guid id, DateTimeOffset at, T document) => Make(data.Site, kind, id, at, document);

    public static Item Make<T>(LocalSite site, string kind, Guid id, DateTimeOffset at, T document)
    {
        var item = new Item { Kind = kind, Id = id.ToString("D"), At = at.ToUnixTimeMilliseconds(), Document = ByteString.CopyFrom(Documents.Write(document)) };
        item.SitePath.Add(site.Id.Value.ToString("D"));
        return item;
    }

    private Item? Alarm(LogRecord record)
    {
        var e = record.Envelope;
        var body = record.BodyAs<AlarmTransitionBody>(data.Records);
        if (!FilterRules.Lets(filter.Alarms, body.RuleId, body.Priority) || !sight.Alarm(body.Id, body.RuleId, body.SourceId, body.Priority))
        {
            return null;
        }

        // The title of an alarm that is over is not in its records: the name of its rule stands for it.
        var title = data.Alarms.Get(AlarmId.From(body.Id)).TryGetValue(out var alarm, out _) ? alarm.Title : null;
        var (key, args) = Title(title, body.RuleKey, body.SourceId, body.RaisedAt);
        var text = SeesPersonal(body.SourceId, body.RaisedAt) ? body.Report ?? Detail(body, "text") ?? Detail(body, "reason") : null;
        return Make(ItemKinds.Alarm, e.Id, e.Ts, new AlarmDocument(
            body.Id, e.Kind["alarm.".Length..], body.RuleId, body.RuleKey, data.AlarmRules.RuleName(body.RuleKey), body.EffectiveState, body.Priority, body.Count, key, args, body.SourceId, body.RaisedAt,
            body.LastOccurrenceAt, body.AcknowledgedAt, Operator(body.AcknowledgedBy, body.SourceId, body.RaisedAt), body.ResolvedAt, body.ClosedAt, Operator(body.ClosedBy, body.SourceId, body.RaisedAt),
            Operator(body.Actor?.User, body.SourceId, body.RaisedAt), Cut(text), body.EscalationLevel, SeesPersonal(body.SourceId, body.RaisedAt)));
    }

    private Item? Event(LogRecord record)
    {
        if (data.Events.Project(record) is not { } e || !FilterRules.Lets(filter.Events, e.Kind, e.Severity) || !sight.Event(e.Source))
        {
            return null;
        }

        var device = e.Source is { IsServer: false } source ? source.EntityId : (Guid?)null;
        var (clear, sees) = (Clear(e), SeesPersonal(device, record.Envelope.Ts));
        string[] personal = [.. e.Payload.Keys.Where(k => !clear.TryGetValue(k, out var left) || left != e.Payload[k])];
        var payload = sees ? e.Payload : clear;

        // An argument is a text made of a field: it goes along as long as nothing was taken out of that field. The name of the device is none.
        var ofDevice = device is not null && Equals(e.Title.Args.GetValueOrDefault("device"), e.Source!.DisplayName);
        var args = sees ? e.Title.Args : e.Title.Args.Where(a => (a.Key == "device" && ofDevice) || (e.Payload.ContainsKey(a.Key) && !personal.Contains(a.Key))).ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);
        return Make(ItemKinds.Event, e.Id, e.ReceivedTime, new EventDocument(
            e.Id, e.Kind, e.Category, e.Severity, e.SourceTime, e.ReceivedTime,
            e.Source is { } s ? new SourceDocument(s.EntityId, s.IsServer, s.DisplayName, s.TypeId, s.LocationId?.Value, s.LocationNames) : null,
            e.Origin is { Type: RecordOriginType.User, Id: var user } ? Operator(user, device, record.Envelope.Ts) : null, e.Title.Key, Texts(args), payload, sees ? personal : []));
    }

    /// <summary>
    /// The payload without what is personal: the fields declared so, references to people at any depth, and of a system event the fields that say whom it is about. A note is free
    /// text, and of a system event that nobody here knows (an older record, a package that is gone, a script) nobody can say what is in it: both have nothing left.
    /// </summary>
    private Dictionary<string, WpValue> Clear(JournalEvent e)
    {
        var definition = data.SystemEvents.Find(e.Kind);
        if (e.Category == EventCategory.Operator || (e.Category == EventCategory.System && definition is null))
        {
            return [];
        }

        HashSet<string> hidden = [.. e.PersonalDataFields, .. PersonalData.References, .. definition?.PersonalDataFields ?? [], .. definition?.SubjectFields ?? []];
        return e.Payload.Where(p => !hidden.Contains(p.Key)).ToDictionary(p => p.Key, p => PersonalData.WithoutReferences(p.Value), StringComparer.Ordinal);
    }

    /// <summary>
    /// Whether personal data of a device, or without a device of the site, goes along. Nothing of up to the last erase does, whoever it was: a record that came late or a log read again cannot say of every text whether that person is
    /// in it. Nor does what is past the limit of this site.
    /// </summary>
    public bool SeesPersonal(Guid? device, DateTimeOffset at) => filter.PersonalData && !(at <= erased.Before) && !(at <= personalFrom) && sight.Personal(device);

    private OperatorDocument? Operator(Guid? user, Guid? device, DateTimeOffset at) => user is not { } id ? null
        : new OperatorDocument(SeesPersonal(device, at) && data.Users.Get(UserId.From(id)).TryGetValue(out var known, out _) ? known.DisplayName : null);

    /// <summary>The title an alarm is shown with. The name can be a text that an automation made of an event, and the other arguments come from the event itself.</summary>
    private (string Key, IReadOnlyDictionary<string, string> Args) Title(Message? title, string rule, Guid? device, DateTimeOffset at) => title is not null && SeesPersonal(device, at)
        ? (title.Key, Texts(title.Args))
        : ("alarms.title", new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = data.AlarmRules.RuleName(rule)?.Default ?? rule });

    private static Dictionary<string, string> Texts(IReadOnlyDictionary<string, object?> args) => args.Where(a => a.Value is not null)
        .ToDictionary(a => a.Key, a => Cut(Convert.ToString(a.Value, CultureInfo.InvariantCulture))!, StringComparer.Ordinal);

    private static string? Detail(AlarmTransitionBody body, string name) =>
        body.Detail is { ValueKind: JsonValueKind.Object } detail && detail.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Cut(string? text) => text is { Length: > MaxText } ? text[..MaxText] : text;
}
