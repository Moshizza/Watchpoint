using Watchpoint.Api.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>Replaces personal data fields by a mask unless the caller may see them (spec EVT §7.1).</summary>
internal static class PersonalDataMasker
{
    /// <summary>Masks the personal fields of an event.</summary>
    /// <param name="e">The event.</param>
    /// <param name="personalDataOf">The devices whose personal data the caller may see; an event without a device needs the right for the whole site.</param>
    /// <returns>The event itself when nothing is masked, otherwise a copy with <see cref="JournalEvent.Masked"/> set.</returns>
    public static JournalEvent Apply(JournalEvent e, IVisibleScope? personalDataOf)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.PersonalDataFields.Count == 0 || personalDataOf is { IsEverything: true }
            || (e.Source is { IsServer: false } source && personalDataOf?.Devices?.Contains(DeviceId.From(source.EntityId)) == true))
        {
            return e;
        }

        var payload = new Dictionary<string, WpValue>(e.Payload, StringComparer.Ordinal);
        foreach (var field in e.PersonalDataFields)
        {
            if (payload.ContainsKey(field))
            {
                payload[field] = WpValue.String(PersonalData.MaskText);
            }
        }

        // A title argument named as a personal field would carry the same value.
        var title = e.Title;
        if (e.PersonalDataFields.Any(title.Args.ContainsKey))
        {
            title = Message.Of(title.Key, [.. title.Args.Select(a => (a.Key, e.PersonalDataFields.Contains(a.Key, StringComparer.Ordinal) ? PersonalData.MaskText : a.Value))]);
        }

        return e with { Payload = payload, Title = title, Masked = true };
    }
}
