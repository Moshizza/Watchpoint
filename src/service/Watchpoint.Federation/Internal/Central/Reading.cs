using System.Text;
using System.Text.Json;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Internal.Storage;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Internal.Central;

/// <summary>Reads what a child sent. It is another site, perhaps of another release: what does not fit is left out, and nothing of it ends the link.</summary>
internal static class Reading
{
    private const int MaxText = 200;
    private const int MaxPath = 32;

    /// <summary>The row of an item, or <see langword="null"/> when it cannot be read or is none that is kept in a row.</summary>
    public static ReceivedRow? Row(Item item, string way)
    {
        ReceivedRow? row = item.Kind switch
        {
            ItemKinds.Alarm when IsLog(way) && Document<AlarmDocument>(item) is { TitleKey: not null, TitleArgs: not null, RuleKey: not null, Change: not null } a => new ReceivedAlarm
            {
                Id = a.Id, Personal = a.Personal, Log = way, Open = a.ClosedAt is null, State = (short)a.State, Priority = a.Priority, DeviceId = a.Device, RaisedAt = a.RaisedAt, ChangedAt = At(item) ?? a.RaisedAt,
            },
            ItemKinds.Event when IsLog(way) && At(item) is { } at && Document<EventDocument>(item) is { Kind: not null, TitleKey: not null, TitleArgs: not null, Payload: not null, PersonalFields: not null } e => new ReceivedEvent
            {
                Id = e.Id, Personal = e.PersonalFields.Count > 0 || e.By?.Name is not null, At = at, Kind = Cut(e.Kind), Category = (short)e.Category, Severity = (short)e.Severity,
                DeviceId = e.Source is { IsServer: false } source ? source.Id : null, LocationId = e.Source?.LocationId,
            },
            ItemKinds.State when !IsLog(way) && Document<StateDocument>(item) is { Faults: not null, Properties: not null, PersonalProperties: not null } s => new ReceivedState
            {
                Id = s.Id, Personal = s.PersonalProperties.Count > 0, Overall = (short)s.Overall, UpdatedAt = s.UpdatedAt,
            },
            ItemKinds.Device when !IsLog(way) && Document<DeviceDocument>(item) is { Name: not null, TypeId: not null } d => new ReceivedDevice { Id = d.Id, Name = Cut(d.Name), TypeId = Cut(d.TypeId), LocationId = d.LocationId },
            ItemKinds.Location when !IsLog(way) && Document<LocationDocument>(item) is { Name: not null } l => new ReceivedLocation { Id = l.Id, ParentId = l.ParentId },
            _ => null,
        };
        if (row is not null)
        {
            row.Document = Encoding.UTF8.GetString(item.Document.Span);
        }

        return row;
    }

    /// <summary>The document of an item, or <see langword="null"/> when it is none.</summary>
    public static T? Document<T>(Item item)
        where T : class
    {
        try
        {
            return Documents.Read<T>(item.Document.Span);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException or FormatException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    public static bool IsLog(string way) => way is "log" or "sys";

    /// <summary>The site an item comes from: one of those the child has named, else <see langword="null"/>.</summary>
    public static Guid? SiteOf(Item item, IReadOnlySet<Guid> sites) =>
        item.SitePath.Count is > 0 and <= MaxPath && Guid.TryParse(item.SitePath[0], out var site) && sites.Contains(site) ? site : null;

    /// <summary>When it happened; <see langword="null"/> for a time there is not.</summary>
    public static DateTimeOffset? At(Item item) => item.At is >= 0 and <= 253_402_300_799_999 ? DateTimeOffset.FromUnixTimeMilliseconds(item.At) : null;

    /// <summary>A text for a column: the database takes no null character, and the whole text is in the document.</summary>
    private static string Cut(string text)
    {
        var clean = text.Replace("\0", string.Empty, StringComparison.Ordinal);
        return clean.Length <= MaxText ? clean : clean[..(char.IsHighSurrogate(clean[MaxText - 1]) ? MaxText - 1 : MaxText)];
    }
}
