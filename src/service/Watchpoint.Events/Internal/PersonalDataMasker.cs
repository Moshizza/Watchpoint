using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Events.Internal;

/// <summary>Replaces personal data fields by a mask unless the caller may see them (spec EVT §7.1).</summary>
internal static class PersonalDataMasker
{
    /// <summary>The text that replaces a masked value.</summary>
    public const string MaskText = "•••";

    /// <summary>Masks the personal fields of an event.</summary>
    /// <param name="e">The event.</param>
    /// <param name="canViewPersonalData">Whether the caller holds <c>operate.personalData.view</c> for the event's scope.</param>
    /// <returns>The event itself when nothing is masked, otherwise a copy with <see cref="JournalEvent.Masked"/> set.</returns>
    public static JournalEvent Apply(JournalEvent e, bool canViewPersonalData)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (canViewPersonalData || e.PersonalDataFields.Count == 0)
        {
            return e;
        }

        var payload = new Dictionary<string, WpValue>(e.Payload, StringComparer.Ordinal);
        foreach (var field in e.PersonalDataFields)
        {
            if (payload.ContainsKey(field))
            {
                payload[field] = WpValue.String(MaskText);
            }
        }

        // A title argument named as a personal field would carry the same value.
        var title = e.Title;
        if (e.PersonalDataFields.Any(title.Args.ContainsKey))
        {
            title = Message.Of(title.Key, [.. title.Args.Select(a => (a.Key, e.PersonalDataFields.Contains(a.Key, StringComparer.Ordinal) ? MaskText : a.Value))]);
        }

        return e with { Payload = payload, Title = title, Masked = true };
    }
}
