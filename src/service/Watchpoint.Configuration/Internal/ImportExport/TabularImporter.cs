using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Configuration.Internal.Publish;
using Watchpoint.Configuration.Internal.Validation;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Configuration.Internal.ImportExport;

/// <summary>
/// CSV/XLSX import and export of <see cref="IConfigurableObjectType.Tabular"/> types (spec CFG §10.2). Row 1 holds the headers in the
/// user's language, row 2 the field keys (hidden in XLSX; the import finds the columns by these keys, so headers may be translated or
/// edited), then one row per object. An empty or unknown <c>id</c> creates an object; a live one is updated from its live document, so
/// fields without a column are kept. An empty cell removes the field.
/// </summary>
internal sealed class TabularImporter(DraftService drafts, IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer, ILogger logger, IConfigAudit? audit = null)
{
    public const string IdKey = "id";

    /// <summary>The row of the field keys (1-based).</summary>
    public const int KeyRow = 2;

    private static readonly LocalizedName _idHeader = new(
        "Id", new Dictionary<string, string> { ["en"] = "Id", ["fr"] = "Identifiant", ["ar"] = "المعرّف" }.ToDictionary(StringComparer.Ordinal));

    public async Task<Result<byte[]>> ExportAsync(string typeName, TableFormat format, string culture, UserId actor, CancellationToken ct)
    {
        if (!Tabular(typeName, out var type, out var mapping, out var error))
        {
            return error;
        }

        var permission = type.PermissionFor(ConfigAccess.View);
        if (!await authorizer.IsAllowedAsync(actor, permission, null, ct).ConfigureAwait(false))
        {
            return ConfigurationErrors.Forbidden(permission.Value);
        }

        List<IReadOnlyList<string>> rows =
        [
            [_idHeader.Resolve(culture), .. mapping.Columns.Select(c => c.Header.Resolve(culture))],
            [IdKey, .. mapping.Columns.Select(c => c.Field)],
        ];
        List<ConfigObjectRef> exported = [];
        await foreach (var document in type.ListAsync(new ConfigListQuery(), ct).ConfigureAwait(false))
        {
            if (await authorizer.IsAllowedAsync(actor, permission, document.Ref, ct).ConfigureAwait(false))
            {
                var content = JsonPointers.StripSecrets(document.Content);
                exported.Add(document.Ref);
                rows.Add([document.Ref.Id.ToString("D"), .. mapping.Columns.Select(c => Cell(content, c))]);
            }
        }

        // Before the data leaves: without its trace there is no export.
        if (audit is not null)
        {
            await audit.ExportedAsync(actor, FormatName(format), exported, CancellationToken.None).ConfigureAwait(false);
        }

        return TableFiles.Write(format, typeName, rows, KeyRow);
    }

    public async Task<Result<TableImportResult>> ImportAsync(string typeName, TableFormat format, ReadOnlyMemory<byte> content, bool dryRun, UserId actor, CancellationToken ct)
    {
        if (!Tabular(typeName, out var type, out var mapping, out var error))
        {
            return error;
        }

        var permission = type.PermissionFor(ConfigAccess.Edit);
        if (!await authorizer.IsAllowedAsync(actor, permission, null, ct).ConfigureAwait(false))
        {
            return ConfigurationErrors.Forbidden(permission.Value);
        }

        if (TableFiles.Read(format, content) is not { } rows)
        {
            return Invalid("unreadable");
        }

        // The key row: the first row of "id" and JSON pointers (normally row 2, under the headers).
        var keyIndex = rows.FindIndex(r => r.Length > 0 && r[0].Trim() == IdKey && r.Skip(1).All(c => c.Trim() is "" || c.Trim().StartsWith('/')));
        if (keyIndex < 0)
        {
            return Invalid("no_key_row");
        }

        var columns = new Dictionary<int, TabularColumn>();
        var keys = rows[keyIndex];
        for (var c = 1; c < keys.Length; c++)
        {
            var key = keys[c].Trim();
            if (key.Length == 0)
            {
                continue;
            }

            if (mapping.Columns.FirstOrDefault(m => m.Field == key) is not { } column)
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.ImportInvalidTable, ("reason", "unknown_column"), ("column", key),
                    ("allowed", mapping.Columns.Select(m => m.Field).ToList()));
            }

            columns[c] = column;
        }

        List<RowProblem> problems = [];
        List<EntryRequest> entries = [];
        var rowOf = new Dictionary<ConfigObjectRef, int>();
        int creates = 0, updates = 0, dataRows = 0;
        for (var r = keyIndex + 1; r < rows.Count; r++)
        {
            var row = rows[r];
            var number = r + 1;
            if (row.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            dataRows++;
            var idText = row[0].Trim();
            Guid id;
            if (idText.Length == 0)
            {
                id = Guid.CreateVersion7();
            }
            else if (!Guid.TryParse(idText, out id))
            {
                problems.Add(new RowProblem(number, Problem(CommonErrorCodes.ValueInvalidFormat.Value, null, "/id", ("expected", "uuid"))));
                continue;
            }

            var reference = new ConfigObjectRef(type.Type, id);
            if (!rowOf.TryAdd(reference, number))
            {
                problems.Add(new RowProblem(number, Problem(CommonErrorCodes.ValueDuplicate.Value, reference, "/id", ("row", rowOf[reference]))));
                continue;
            }

            var live = idText.Length == 0 ? null : await type.LoadAsync(id, ct).ConfigureAwait(false);
            var document = live is null ? [] : (JsonObject)JsonNode.Parse(live.Content.GetRawText())!;
            var readable = true;
            foreach (var (index, column) in columns)
            {
                var text = index < row.Length ? row[index].Trim() : string.Empty;
                if (text.Length == 0)
                {
                    // An empty cell removes the field, unless it was empty already (an empty list stays an empty list).
                    if (live is null || Cell(live.Content, column).Length > 0)
                    {
                        JsonPointers.Remove(document, column.Field);
                    }
                }
                else if (Parse(text, column.Kind) is { } value)
                {
                    JsonPointers.Set(document, column.Field, value);
                }
                else
                {
                    readable = false;
                    problems.Add(new RowProblem(number, Problem(CommonErrorCodes.ValueInvalidFormat.Value, reference, column.Field, ("expected", column.Kind.ToString().ToLowerInvariant()))));
                }
            }

            if (!readable)
            {
                continue;
            }

            var element = NodeJson.ToElement(document);
            if (live is null)
            {
                creates++;
                entries.Add(new EntryRequest(reference, EntryOperation.Create, null, element));
            }
            else if (!JsonElement.DeepEquals(live.Content, element))
            {
                updates++;
                entries.Add(new EntryRequest(reference, EntryOperation.Update, live.Version, element));
            }

            if (drafts.TooMany(entries.Count) is { } tooLarge)
            {
                return tooLarge;
            }
        }

        // Validation of the rows that could be read, as the draft will see them; problems go back to their rows.
        var draftEntries = entries.Select(e => new DraftEntry(Guid.CreateVersion7(), e.Ref, e.Operation, e.BaseVersion, e.Content, default)).ToList();
        var found = await drafts.ValidateAllAsync(draftEntries, actor, null, ct).ConfigureAwait(false);
        problems.AddRange(found.Select(p => new RowProblem(p.Object is { } o && rowOf.TryGetValue(o, out var n) ? n : 0, p)));
        var sorted = problems.OrderBy(p => p.Row).ThenBy(p => p.Problem.Path, StringComparer.Ordinal).ThenBy(p => p.Problem.Code, StringComparer.Ordinal).ToList();

        if (dryRun || sorted.Any(p => p.Problem.Code == CommonErrorCodes.ValueInvalidFormat.Value || p.Problem.Code == CommonErrorCodes.ValueDuplicate.Value))
        {
            return new TableImportResult(dataRows, creates, updates, sorted, null);
        }

        var created = await drafts.CreateCoreAsync(LocalizedName.Of("Import " + type.Type), actor, hidden: false, ct).ConfigureAwait(false);
        if (!created.TryGetValue(out var draft, out var createError))
        {
            return createError;
        }

        if (!(await drafts.AddEntriesAsync(draft.Id, actor, draft.Version, entries, validate: false, ct).ConfigureAwait(false)).TryGetValue(out var filled, out var addError))
        {
            await drafts.DiscardAsync(draft.Id, actor, ct).ConfigureAwait(false);
            return addError;
        }

        await drafts.StoreProblemsAsync(filled, found, ct).ConfigureAwait(false);
        ConfigurationLog.Imported(logger, draft.Id.Value, actor.Value, creates, updates);
        await audit.RecordAsync(logger, "config.imported", draft.Id.Value, a => a.ImportedAsync(draft.Id, actor, FormatName(format), [.. entries.Select(e => e.Ref)], null, CancellationToken.None))
            .ConfigureAwait(false);
        return new TableImportResult(dataRows, creates, updates, sorted, draft.Id);
    }

    private static string FormatName(TableFormat format) => format.ToString().ToLowerInvariant();

    /// <summary>The text of a field: strings as they are, booleans <c>true</c>/<c>false</c>, numbers invariant, lists joined by <c>, </c>.</summary>
    private static string Cell(JsonElement content, TabularColumn column)
    {
        if (!JsonPointers.TryGet(content, column.Field, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(i => i.ValueKind == JsonValueKind.String ? i.GetString() : i.GetRawText())),
            _ => value.GetRawText(),
        };
    }

    private static JsonNode? Parse(string text, TabularValueKind kind) => kind switch
    {
        TabularValueKind.Text => JsonValue.Create(text),
        TabularValueKind.Boolean => text.ToUpperInvariant() switch
        {
            "TRUE" or "1" or "YES" or "Y" or "VRAI" or "OUI" => JsonValue.Create(true),
            "FALSE" or "0" or "NO" or "N" or "FAUX" or "NON" => JsonValue.Create(false),
            _ => null,
        },
        TabularValueKind.Number => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? JsonValue.Create(number) : null,
        TabularValueKind.List => new JsonArray([.. text.Split([',', ';', '|'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(i => (JsonNode)JsonValue.Create(i))]),
        _ => null,
    };

    private static Problem Problem(string code, ConfigObjectRef? obj, string path, params (string Name, object? Value)[] args) =>
        new(ProblemSeverity.Error, code, Args.Of(args), obj, path, []);

    private static Error Invalid(string reason) => Error.Create(ErrorKind.Validation, ConfigurationErrors.ImportInvalidTable, ("reason", reason));

    private bool Tabular(string typeName, out IConfigurableObjectType type, out TabularMapping mapping, out Error error)
    {
        type = types.Find(typeName)!;
        mapping = type?.TabularMapping!;
        if (type is null)
        {
            error = Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "unknown_type"), ("type", typeName));
            return false;
        }

        if (!type.Tabular || mapping is null)
        {
            error = Error.Create(ErrorKind.Validation, ConfigurationErrors.ImportInvalidTable, ("reason", "not_tabular"), ("type", typeName));
            return false;
        }

        error = null!;
        return true;
    }
}
