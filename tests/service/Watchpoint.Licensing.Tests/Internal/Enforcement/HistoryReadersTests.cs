using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Enforcement;

public sealed partial class HistoryReadersTests
{
    // Who reads history without asking the window itself, and why that is right. Audit, personal data requests, health and
    // backups do not read through these two interfaces and are never cut.
    private static readonly Dictionary<string, string> _allowed = new(StringComparer.Ordinal)
    {
        ["Watchpoint.Alarms/Contracts/AlarmHistoryEndpoints.cs"] = "the timeline, after the reader (which asks) found the alarm",
        ["Watchpoint.Alarms/Contracts/AlarmEndpoints.cs"] = "the timeline of an open or just closed alarm",
        ["Watchpoint.Alarms/AlarmsModule.cs"] = "registration",
        ["Watchpoint.Alarms/Internal/Service/AlarmAttachments.cs"] = "the raise time of an alarm, for the reader (which asks) that then decides whether its file opens; and which files comments name",
        ["Watchpoint.Alarms/Internal/Service/AlarmAttachmentCleaner.cs"] = "the daily round, which shows nothing: files go when the history no longer has their alarm, not when it is not shown",
        ["Watchpoint.Events/Contracts/IEventJournal.cs"] = "the interface",
        ["Watchpoint.Events/Internal/EventJournal.cs"] = "its implementation, below everyone who asks",
        ["Watchpoint.Events/Internal/Export/EventExporter.cs"] = "the job of an export that its endpoint admitted",
        ["Watchpoint.Events/EventsModule.cs"] = "registration",
        ["Watchpoint.History/Contracts/IHistoryQueries.cs"] = "the interface",
        ["Watchpoint.History/HistoryModule.cs"] = "registration",
        ["Watchpoint.History/Internal/Queries/HistoryQueries.cs"] = "its implementation, below everyone who asks",
    };

    [Fact]
    public void LIC_U_128_Every_reader_of_history_asks_the_window_or_is_named_with_its_reason()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Directory.Packages.props")))
        {
            root = root.Parent!;
        }

        var sources = Path.Combine(root.FullName, "src", "service");
        var silent = Directory.EnumerateFiles(sources, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Where(file =>
            {
                var code = string.Join('\n', File.ReadLines(file)
                    .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && !line.StartsWith("using ", StringComparison.Ordinal)));
                return Readers().IsMatch(code) && !code.Contains("IHistoryWindow", StringComparison.Ordinal);
            })
            .Select(file => Path.GetRelativePath(sources, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);

        silent.ShouldBe(_allowed.Keys.Order(StringComparer.Ordinal));
    }

    [GeneratedRegex(@"\b(IHistoryQueries|IEventJournal)\b")]
    private static partial Regex Readers();
}
