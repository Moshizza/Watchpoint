using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>Titles with the texts of today: a package can bring new ones at any time.</summary>
internal sealed class TitleTexts(ITypeResources? types = null) : ITitleTexts
{
    public IReadOnlyList<string> Render(IReadOnlyList<Message> titles, string language)
    {
        ArgumentNullException.ThrowIfNull(titles);
        if (titles.Count == 0)
        {
            return [];
        }

        using var texts = new EventTitles(types, language);
        return [.. titles.Select(t => texts.Of(t, new Dictionary<string, WpValue>()))];
    }
}
