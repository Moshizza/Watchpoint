using System.Runtime.CompilerServices;
using System.Text.Json;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Automations.Internal.Configuration;

/// <summary>The live <c>automations.automation</c> documents and their rules (spec CFG §4, AUT §5).</summary>
/// <param name="store">The published automations.</param>
/// <param name="compiler">Checks the flow.</param>
/// <param name="identities">Checks the rights.</param>
/// <param name="calendars">Which calendars exist.</param>
/// <param name="starters">Who starts automations from other modules.</param>
/// <param name="scriptEvents">The events that scripts declare; <see langword="null"/> without scripts: then there are none.</param>
internal sealed class AutomationDocuments(IAutomationStore store, FlowCompiler compiler, IdentityCheck identities, ICalendarUsage calendars, IAutomationStarters? starters = null,
    IDraftEventKinds? scriptEvents = null)
    : IConfigModuleDocuments
{
    /// <summary>The module.</summary>
    public const string ModuleName = "Automations";

    /// <summary>The object type.</summary>
    public const string Type = "automations.automation";

    /// <inheritdoc />
    public string Module => ModuleName;

    /// <summary>The document of a stored automation.</summary>
    /// <param name="record">The row.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Of(AutomationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var json = JsonDocument.Parse(record.Document);
        return new ConfigDocument(new ConfigObjectRef(Type, record.Id), record.Version, json.RootElement.Clone());
    }

    /// <inheritdoc />
    public async Task<ConfigDocument?> LoadAsync(string type, Guid id, CancellationToken ct) =>
        type == Type && await store.FindAsync(id, ct).ConfigureAwait(false) is { } record ? Of(record) : null;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConfigDocument>> LoadManyAsync(string type, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        type == Type ? [.. (await store.FindManyAsync(ids, ct).ConfigureAwait(false)).Select(Of)] : [];

    /// <inheritdoc />
    public async IAsyncEnumerable<ConfigDocument> ListAsync(string type, [EnumeratorCancellation] CancellationToken ct)
    {
        if (type != Type)
        {
            yield break;
        }

        foreach (var record in await store.ListAsync(ct).ConfigureAwait(false))
        {
            yield return Of(record);
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(draft);
        if (entry.Operation == EntryOperation.Delete || entry.Content is not { } content)
        {
            return [];
        }

        var live = draft.IsRollback ? null : await store.FindAsync(entry.Ref.Id, ct).ConfigureAwait(false);
        var published = live is null ? null : compiler.Compile(live.Id, Of(live).Content, _ => true, FlowCompiler.Stored);
        var compilation = Compile(entry.Ref.Id, content, draft, draft.IsRollback ? FlowCompiler.Stored : published is null ? null : published.Unchecked.Contains);
        List<Problem> problems = [.. compilation.Problems];
        if (AutomationReader.KeyOf(content) is { } key && await KeyTakenAsync(entry.Ref.Id, key, draft, ct).ConfigureAwait(false))
        {
            problems.Add(KeyDuplicate(key));
        }

        if (compilation.Automation is { } automation)
        {
            var others = await OthersAsync(automation, draft, ct).ConfigureAwait(false);
            problems.AddRange(identities.Check(automation, draft.Actor).Problems);
            if (!draft.IsRollback && identities.Reserved(automation, published?.Automation?.Identity) is { } reserved)
            {
                problems.Add(reserved);
            }

            problems.AddRange(AutomationCalls.Check(compilation, others.Find));
            problems.AddRange(identities.CheckCalls(automation, others.Find));
            if (others.NamedBy(automation.Id).Where(c => others.Find(AutomationId.From(c.Id))!.Enabled && !AutomationCalls.Fits(Compile(c.Id, c.Content, draft, FlowCompiler.Stored), automation)).ToList() is { Count: > 0 } broken)
            {
                problems.Add(Fields.Error(AutomationErrors.CallBreaksCaller, "/trigger",
                    ("automations", string.Join(", ", broken.Select(c => others.Find(AutomationId.From(c.Id))!.Name.Default).Order(StringComparer.Ordinal)))));
            }

            // A warning: whoever publishes may not be allowed to change the rules. Silence would show only when the alarm is there and nothing starts.
            if (starters?.StartersOf(automation.Id, draft).Where(s => !AutomationCalls.Starts(automation, s.Parameters, s.ByHand)).Select(s => s.By).Distinct().ToList() is { Count: > 0 } lost)
            {
                problems.Add(ObjectsInUse.Problem(AutomationErrors.CallBreaksAlarms, automation.Enabled ? "/trigger" : "/enabled", lost) with { Severity = ProblemSeverity.Warning });
            }
        }

        return problems;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RequiresStepUpAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(draft);
        if (entry.Operation == EntryOperation.Delete || entry.Content is not { } content || Compile(entry.Ref.Id, content, draft).Automation is not { Enabled: true } automation)
        {
            return false;
        }

        // What it starts counts as what it does itself, also over several automations: else the proof could be gone around.
        var others = await OthersAsync(automation, draft, ct).ConfigureAwait(false);
        return AutomationCalls.WithCalled(automation, others.Find).Any(a => identities.Check(a, draft.Actor).StepUp);
    }

    /// <summary>Compiles a document.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="content">The document.</param>
    /// <param name="draft">The draft it belongs to, for the calendars it creates or deletes.</param>
    /// <param name="mayGoOn">Which expressions go on with their attributes unchecked (<see cref="FlowCompiler"/>).</param>
    /// <returns>The compilation.</returns>
    public Compilation Compile(Guid id, JsonElement content, IDraftView draft, Func<string, bool>? mayGoOn = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return compiler.Compile(id, content, key => calendars.Exists(key, draft.Entries), mayGoOn, kind => scriptEvents?.Find(kind, draft.Entries));
    }

    /// <summary>The refusal of a second automation with a key.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The problem.</returns>
    public static Problem KeyDuplicate(string key) => Fields.Error(AutomationErrors.KeyDuplicate, "/key", ("key", key));

    /// <summary>The automations as they will be after the draft.</summary>
    private async Task<Others> OthersAsync(Automation own, IDraftView draft, CancellationToken ct)
    {
        Dictionary<Guid, JsonElement> documents = [];
        foreach (var record in await store.ListAsync(ct).ConfigureAwait(false))
        {
            documents[record.Id] = Of(record).Content;
        }

        foreach (var entry in draft.Entries.Where(e => e.Ref.Type == Type))
        {
            documents.Remove(entry.Ref.Id);
            if (entry.Operation != EntryOperation.Delete && entry.Content is { } content)
            {
                documents[entry.Ref.Id] = content;
            }
        }

        return new Others(own, documents);
    }

    /// <summary>The other automations, each read when it is needed.</summary>
    private sealed class Others(Automation own, Dictionary<Guid, JsonElement> documents)
    {
        private readonly Dictionary<Guid, Automation?> _read = new() { [own.Id.Value] = own };

        public Automation? Find(AutomationId id)
        {
            if (!_read.TryGetValue(id.Value, out var automation))
            {
                _read[id.Value] = automation = documents.TryGetValue(id.Value, out var content) ? AutomationReader.Read(id.Value, content).Automation : null;
            }

            return automation;
        }

        /// <summary>Those that start an automation; most documents do not even hold its id.</summary>
        public IEnumerable<(Guid Id, JsonElement Content)> NamedBy(AutomationId id) => documents
            .Where(d => d.Key != id.Value && d.Value.GetRawText().Contains(id.Value.ToString("D"), StringComparison.OrdinalIgnoreCase)
                && Find(AutomationId.From(d.Key)) is { } caller && AutomationCalls.CalledBy(caller).Contains(id))
            .Select(d => (d.Key, d.Value));
    }

    /// <summary>Whether another live automation keeps the key, or another one of the draft takes it.</summary>
    private async ValueTask<bool> KeyTakenAsync(Guid id, string key, IDraftView draft, CancellationToken ct)
    {
        if (draft.Entries.Any(e => e.Ref.Type == Type && e.Ref.Id != id && e.Operation != EntryOperation.Delete && AutomationReader.KeyOf(e.Content) == key))
        {
            return true;
        }

        var touched = draft.Entries.Where(e => e.Ref.Type == Type).Select(e => e.Ref.Id).ToHashSet();
        return (await store.ListAsync(ct).ConfigureAwait(false)).Any(r => r.Id != id && r.Key == key && !touched.Contains(r.Id));
    }
}

/// <summary>The events of scripts that start automations (SCR §7): a script does not lose one unnoticed.</summary>
/// <param name="catalog">The automations in force.</param>
internal sealed class AutomationEventKinds(AutomationCatalog catalog) : IEventKindUses
{
    /// <inheritdoc />
    public IReadOnlyList<ObjectUse> UsersOf(IReadOnlySet<string> kinds, IReadOnlyCollection<DraftEntry> draft)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        ArgumentNullException.ThrowIfNull(draft);
        var touched = draft.Where(e => e.Ref.Type == AutomationDocuments.Type).Select(e => e.Ref.Id).ToHashSet();
        return [.. catalog.All.Values.Where(a => !touched.Contains(a.Id.Value) && a.Automation?.Trigger is Trigger.ScriptEvent t && t.Kinds.Any(kinds.Contains))
            .Select(a => new ObjectUse(AutomationDocuments.Type, a.Id.Value, a.Automation!.Name.Default, AutomationCalendars.ViewPermission)).OrderBy(u => u.Name, StringComparer.Ordinal)];
    }
}

/// <summary>The calendars the automations use (SCH §7): one that a published automation names is neither deleted nor renamed unnoticed.</summary>
/// <param name="store">The published automations.</param>
/// <param name="compiler">Finds the calendars of a flow.</param>
internal sealed class AutomationCalendars(IAutomationStore store, FlowCompiler compiler) : ICalendarReferenceProvider
{
    /// <summary>Who may see which automation uses a calendar.</summary>
    public const string ViewPermission = "config.automations.view";

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<CalendarReference>> GetReferencesAsync(CancellationToken ct) =>
        [.. (await store.ListAsync(ct).ConfigureAwait(false)).SelectMany(r => Of(r.Id, AutomationDocuments.Of(r).Content))];

    /// <inheritdoc />
    public IReadOnlyList<CalendarReference> ReferencesIn(DraftEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Ref.Type == AutomationDocuments.Type && entry.Content is { } content ? Of(entry.Ref.Id, content) : [];
    }

    /// <summary>The calendars of a document.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="content">The document.</param>
    /// <returns>The references.</returns>
    public IReadOnlyList<CalendarReference> Of(Guid id, JsonElement content)
    {
        var compilation = compiler.Compile(id, content, _ => true, FlowCompiler.Stored);
        return compilation.Automation is { } automation
            ? [.. compilation.Calendars.Select(c => new CalendarReference(c, AutomationDocuments.Type, id, automation.Name.Default, ViewPermission))]
            : [];
    }
}
