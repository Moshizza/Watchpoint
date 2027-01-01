using Watchpoint.Kernel.Text;

namespace Watchpoint.Events.Contracts;

/// <summary>The titles of events and alarms as text, where no interface makes it: with the translations of the types and of the app (spec EVT §9).</summary>
public interface ITitleTexts
{
    /// <summary>The titles in a language; English where it lacks one, else the key. A value that is missing is "…".</summary>
    /// <param name="titles">The titles.</param>
    /// <param name="language">The language.</param>
    /// <returns>The texts, in the same order.</returns>
    IReadOnlyList<string> Render(IReadOnlyList<Message> titles, string language);
}
