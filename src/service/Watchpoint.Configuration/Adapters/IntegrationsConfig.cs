using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Configuration.Adapters;

/// <summary>
/// The configuration documents of the integration runtime (spec CFG §4, type <c>integrations.connection</c>): live documents read from
/// the connection manager and the mapping of documents back to connection changes. Secrets never appear in a document and keep their value
/// on update; connections are created by their wizard (package, connector and secrets), so configuration updates and deletes them.
/// </summary>
public static class IntegrationsDocuments
{
    /// <summary>The object type.</summary>
    public const string ConnectionType = "integrations.connection";

    /// <summary>The document of a connection.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Document(Connection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var o = new JsonObject
        {
            ["name"] = NameJson(connection.Name),
            ["package"] = $"{connection.PackageId.Value}@{connection.PackageVersion}",
            ["serverType"] = connection.ServerType,
            ["locationId"] = connection.LocationId.Value.ToString("D"),
            ["settings"] = JsonNode.Parse(connection.Settings.GetRawText()),
            ["hostMode"] = char.ToLowerInvariant(connection.HostMode.ToString()[0]) + connection.HostMode.ToString()[1..],
            ["enabled"] = connection.Enabled,
            ["autoImport"] = connection.AutoImport,
            ["describeInterval"] = System.Xml.XmlConvert.ToString(connection.DescribeInterval),
        };
        return new ConfigDocument(new ConfigObjectRef(ConnectionType, connection.Id.Value), connection.Version, Internal.NodeJson.ToElement(o));
    }

    /// <summary>The connection change of a draft entry, or the reason it cannot be applied.</summary>
    /// <param name="connections">The live connections.</param>
    /// <param name="entry">The entry.</param>
    /// <returns>The change.</returns>
    public static Result<ConnectionChange> ToChange(IConnectionManager connections, DraftEntry entry)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(entry);
        var id = ConnectionId.From(entry.Ref.Id);
        switch (entry.Operation)
        {
            case EntryOperation.Delete:
                return connections.Get(id).TryGetValue(out var doomed, out var missing)
                    ? new ConnectionChange.DeleteConnection(id, entry.BaseVersion ?? doomed.Version)
                    : missing;
            case EntryOperation.Update:
                break;
            default:
                return Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", entry.Ref.Type), ("module", "Integrations"),
                    ("operation", entry.Operation.ToString().ToLowerInvariant()));
        }

        if (!connections.Get(id).TryGetValue(out var live, out var error))
        {
            return error;
        }

        try
        {
            var c = JsonNode.Parse(entry.Content!.Value.GetRawText())!.AsObject();
            Same($"{live.PackageId.Value}@{live.PackageVersion}", Text(c, "package"), "package");
            Same(live.ServerType, Text(c, "serverType") ?? live.ServerType, "serverType");
            var update = new ConnectionUpdate(
                Name: Name(c),
                Settings: c["settings"] is { } settings ? Internal.NodeJson.ToElement(settings) : null,
                LocationId: Text(c, "locationId") is { } location ? LocationId.From(Guid.Parse(location)) : null,
                Enabled: c["enabled"]?.GetValue<bool>(),
                AutoImport: c["autoImport"]?.GetValue<bool>(),
                HostMode: Text(c, "hostMode") is { } mode ? Enum.Parse<HostMode>(mode, ignoreCase: true) : null,
                DescribeInterval: Text(c, "describeInterval") is { } interval ? System.Xml.XmlConvert.ToTimeSpan(interval) : null);
            return new ConnectionChange.UpdateConnection(id, update, entry.BaseVersion ?? live.Version);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or NullReferenceException or KeyNotFoundException or JsonException)
        {
            return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "content_invalid"), ("type", entry.Ref.Type), ("id", entry.Ref.Id));
        }
    }

    private static void Same(string live, string? document, string field)
    {
        if (!string.Equals(live, document, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"'{field}' cannot change through configuration.");
        }
    }

    private static string? Text(JsonObject c, string field) => c[field]?.GetValue<string>();

    private static JsonObject NameJson(LocalizedName name)
    {
        var o = new JsonObject { ["default"] = name.Default };
        if (name.Translations.Count > 0)
        {
            o["translations"] = new JsonObject([.. name.Translations.OrderBy(t => t.Key, StringComparer.Ordinal)
                .Select(t => KeyValuePair.Create(t.Key, (JsonNode?)t.Value))]);
        }

        return o;
    }

    private static LocalizedName? Name(JsonObject c)
    {
        if (c["name"] is not JsonObject name || name["default"]?.GetValue<string>() is not { } text)
        {
            return null;
        }

        var translations = name["translations"] is JsonObject t
            ? t.ToDictionary(p => p.Key, p => p.Value?.GetValue<string>() ?? string.Empty, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        return new LocalizedName(text, translations);
    }
}

/// <summary>The live <c>integrations.connection</c> documents for <see cref="DocumentObjectType"/> (spec CFG §4).</summary>
/// <param name="connections">The connection manager.</param>
public sealed class IntegrationsConfigSource(IConnectionManager connections) : IConfigDocumentSource
{
    /// <inheritdoc />
    public Task<ConfigDocument?> LoadAsync(string type, Guid id, CancellationToken ct) =>
        Task.FromResult<ConfigDocument?>(type == IntegrationsDocuments.ConnectionType && connections.Get(ConnectionId.From(id)).TryGetValue(out var c, out _)
            ? IntegrationsDocuments.Document(c) : null);

    /// <inheritdoc />
    public async IAsyncEnumerable<ConfigDocument> ListAsync(string type, [EnumeratorCancellation] CancellationToken ct)
    {
        if (type != IntegrationsDocuments.ConnectionType)
        {
            yield break;
        }

        foreach (var connection in connections.List())
        {
            ct.ThrowIfCancellationRequested();
            yield return IntegrationsDocuments.Document(connection);
            await Task.Yield();
        }
    }
}

/// <summary>
/// Applies the published <c>integrations.connection</c> entries (spec CFG §7.1) in the publish transaction; the connectors are
/// reconfigured (restarted when their settings changed) or removed after the commit.
/// </summary>
/// <param name="connections">The connection manager.</param>
/// <param name="writer">The connections' transactional writer.</param>
public sealed class IntegrationsConfigApplier(IConnectionManager connections, IConnectionTransactionalWriter writer) : IConfigApplier
{
    private readonly Dictionary<ChangeSetId, IPreparedConnectionBatch> _prepared = [];

    /// <inheritdoc />
    public string Module => "Integrations";

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);
        var changes = new List<ConnectionChange>(entries.Count);
        foreach (var entry in entries)
        {
            if (!IntegrationsDocuments.ToChange(connections, entry).TryGetValue(out var change, out var error))
            {
                return error;
            }

            changes.Add(change);
        }

        var before = entries.ToDictionary(e => e.Ref, e => connections.Get(ConnectionId.From(e.Ref.Id)).TryGetValue(out var c, out _) ? IntegrationsDocuments.Document(c) : null);
        var batchContext = new ChangeContext(context.Actor, context.Origin, context.ChangeSet, context.Comment);
        if (!(await writer.PrepareAsync(changes, batchContext, connection, transaction, ct).ConfigureAwait(false)).TryGetValue(out var prepared, out var refused))
        {
            return refused;
        }

        lock (_prepared)
        {
            _prepared[context.ChangeSet] = prepared;
        }

        return entries.Select(e =>
        {
            var after = e.Operation == EntryOperation.Delete || !prepared.After.TryGetValue(ConnectionId.From(e.Ref.Id), out var c) ? null : IntegrationsDocuments.Document(c);
            return new AppliedEntry(e.Ref, e.Operation, after?.Version ?? 0, before[e.Ref]?.Content, after?.Content);
        }).ToList();
    }

    /// <inheritdoc />
    public async ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Take(context.ChangeSet) is { } prepared)
        {
            await prepared.CompleteAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        Take(context.ChangeSet)?.Abort();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct) => ValueTask.CompletedTask;

    private IPreparedConnectionBatch? Take(ChangeSetId changeSet)
    {
        lock (_prepared)
        {
            return _prepared.Remove(changeSet, out var prepared) ? prepared : null;
        }
    }
}
