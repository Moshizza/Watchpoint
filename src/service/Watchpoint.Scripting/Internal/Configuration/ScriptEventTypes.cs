using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Validation;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Scripting.Internal.Storage;

namespace Watchpoint.Scripting.Internal.Configuration;

/// <summary>
/// The events that scripts declare in their documents (<c>eventTypes</c>, SCR §7 <c>events</c>). Every node has those of all published scripts in the catalogue of system events,
/// also of a script that is switched off: what names one does not break by that.
/// </summary>
internal sealed partial class ScriptEventTypes(IScriptStore store, IScriptEventCatalogue catalogue) : IDraftEventKinds, IDisposable
{
    /// <summary>The most events a script declares.</summary>
    public const int MaxTypes = 50;

    /// <summary>The most fields of an event.</summary>
    public const int MaxFields = 30;

    private const string Member = "eventTypes";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<Guid, IReadOnlyList<SystemEventDefinition>> _live = [];

    public void Dispose() => _gate.Dispose();

    /// <summary>Takes what is published.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Dictionary<Guid, IReadOnlyList<SystemEventDefinition>> live = [];
            foreach (var row in await store.ListAsync(ct).ConfigureAwait(false))
            {
                live[row.Id] = Stored(row.Document);
            }

            Set(live);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Takes what this node has just published.</summary>
    /// <param name="applied">What was applied.</param>
    /// <returns>A task.</returns>
    public async Task ApplyAsync(IReadOnlyList<AppliedEntry> applied)
    {
        ArgumentNullException.ThrowIfNull(applied);
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var live = new Dictionary<Guid, IReadOnlyList<SystemEventDefinition>>(_live);
            foreach (var entry in applied.Where(e => e.Ref.Type == ScriptDocuments.Type))
            {
                live.Remove(entry.Ref.Id);
                if (entry.After is { } after)
                {
                    live[entry.Ref.Id] = Read(after);
                }
            }

            Set(live);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public JsonElement? Find(string kind, IReadOnlyCollection<DraftEntry> draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var entries = draft.Where(e => e.Ref.Type == ScriptDocuments.Type).ToList();
        return entries.Where(e => e is { Operation: not EntryOperation.Delete, Content: not null }).Select(e => DeclaredIn(e.Content!.Value, kind)).FirstOrDefault(f => f is not null)
            ?? Volatile.Read(ref _live).Where(s => !entries.Exists(e => e.Ref.Id == s.Key)).SelectMany(s => s.Value).FirstOrDefault(d => d.Kind == kind)?.Payload.RawElement;
    }

    /// <summary>The fields of an event that a document declares; it may be one that was not checked yet.</summary>
    private static JsonElement? DeclaredIn(JsonElement content, string kind) =>
        ScriptReader.KeyOf(content) is { } key && Members(content, Member).FirstOrDefault(t => KindOf(key, t.Name) == kind) is { Value.ValueKind: not JsonValueKind.Undefined } type ? Fields(type.Value) : null;

    /// <summary>The JSON schema of the payload of an event.</summary>
    private static JsonElement Fields(JsonElement type)
    {
        var fields = Members(type, "fields").DistinctBy(f => f.Name).ToList();
        return JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = fields.ToDictionary(f => f.Name, f => new { type = ScriptReader.Text(f.Value, "type") }),
            required = fields.Where(f => Is(f.Value, "required")).Select(f => f.Name).ToArray(),
        });
    }

    /// <summary>What is wrong with the events of a document; the schema has checked its form.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The problems.</returns>
    public static IEnumerable<Problem> Check(JsonElement content)
    {
        var types = Members(content, Member);
        if (types.Count > MaxTypes)
        {
            yield return ScriptReader.Error(CommonErrorCodes.ValueOutOfRange.Value, "/" + Member, ("min", 0), ("max", MaxTypes));
        }

        foreach (var twice in Twice(types, "/" + Member))
        {
            yield return twice;
        }

        foreach (var type in types)
        {
            var path = JsonPointer.Append("/" + Member, type.Name);
            if (!Name().IsMatch(type.Name))
            {
                yield return ScriptReader.Error(CommonErrorCodes.ValueInvalidFormat.Value, path, ("expected", "a-z, A-Z, 0-9"));
            }

            var fields = Members(type.Value, "fields");
            if (fields.Count > MaxFields)
            {
                yield return ScriptReader.Error(CommonErrorCodes.ValueOutOfRange.Value, path + "/fields", ("min", 0), ("max", MaxFields));
            }

            foreach (var twice in Twice(fields, path + "/fields"))
            {
                yield return twice;
            }

            foreach (var field in fields.Where(f => !Name().IsMatch(f.Name)))
            {
                yield return ScriptReader.Error(CommonErrorCodes.ValueInvalidFormat.Value, JsonPointer.Append(path + "/fields", field.Name), ("expected", "a-z, A-Z, 0-9"));
            }
        }
    }

    /// <summary>The kinds a document declares; also of one that was not checked yet.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The kinds.</returns>
    public static IReadOnlyList<string> KindsOf(JsonElement content) =>
        ScriptReader.KeyOf(content) is { } key ? [.. Members(content, Member).Select(t => KindOf(key, t.Name))] : [];

    /// <summary>The kind of an event.</summary>
    /// <param name="key">The key of the script.</param>
    /// <param name="name">The name it declares the event with.</param>
    /// <returns>The kind.</returns>
    public static string KindOf(string key, string name) => IScriptEventCatalogue.Prefix + key + "." + name;

    /// <summary>The events of a document that was checked.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The definitions.</returns>
    public static IReadOnlyList<SystemEventDefinition> Read(JsonElement content)
    {
        var key = ScriptReader.KeyOf(content) ?? throw new DataException("The script has no key.");
        return [.. Members(content, Member).Select(t => Definition(KindOf(key, t.Name), t.Value))];
    }

    /// <summary>The events of a stored document. One that cannot be read has none: it does not keep the node from its start, and the runner tells of it (3012).</summary>
    private static IReadOnlyList<SystemEventDefinition> Stored(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return Read(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or DataException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return [];
        }
    }

    private static SystemEventDefinition Definition(string kind, JsonElement type)
    {
        var fields = Members(type, "fields");
        return new SystemEventDefinition(kind, Enum.Parse<Severity>(ScriptReader.Text(type, "severity")!, ignoreCase: true), new ParameterSchema(Fields(type)), IScriptEventCatalogue.TitleKey,
            [.. fields.Where(f => Is(f.Value, "personal")).Select(f => f.Name)], DeviceBound: false)
        {
            Title = ScriptReader.Text(type.GetProperty("title"), "default"),
        };
    }

    /// <summary>JSON allows a name twice; only one of the two would be known.</summary>
    private static IEnumerable<Problem> Twice(IEnumerable<JsonProperty> members, string path) =>
        members.GroupBy(m => m.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => ScriptReader.Error(CommonErrorCodes.ValueDuplicate.Value, JsonPointer.Append(path, g.Key), ("value", g.Key)));

    private static bool Is(JsonElement value, string name) => value.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.True;

    private static List<JsonProperty> Members(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var members) && members.ValueKind == JsonValueKind.Object ? [.. members.EnumerateObject()] : [];

    private void Set(Dictionary<Guid, IReadOnlyList<SystemEventDefinition>> live)
    {
        Volatile.Write(ref _live, live);
        catalogue.Replace([.. live.Values.SelectMany(d => d)]);
    }

    [GeneratedRegex(@"\A[a-z][a-zA-Z0-9]{0,62}\z")]
    private static partial Regex Name();
}
