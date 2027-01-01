using System.Text;
using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal.Backgrounds;
using Watchpoint.Synoptics.Internal.Reading;

namespace Watchpoint.Synoptics.Internal;

/// <summary>
/// The rules of a synoptic document (spec SYN §5): limits, schema, structure, bindings and warnings. A reference that the
/// published version of the plan holds already, or that a rollback brings back, is a warning when its target is gone; a new
/// one is an error. The result depends on the document, the draft view and the node's registry, types and files only.
/// </summary>
internal sealed class DocumentValidator(
    SynopticsSettings settings,
    DocumentMigrator migrator,
    IRegistryReader registry,
    ITypeCatalog types,
    IValueValidator values,
    IExpressionCompiler expressions,
    IFileStore files,
    IFileReferences references,
    ISights sights,
    PlanFileAccess access)
{
    private const int MaxWarnings = 100;
    private const double SymbolSize = 32;
    private const string LocationType = "registry.location";
    private const string DeviceType = "registry.device";

    private static readonly string[] _languages = ["en", "fr", "ar"];

    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        var content = entry.Content!.Value;
        var bytes = Encoding.UTF8.GetByteCount(content.GetRawText());
        if (bytes > settings.MaxDocumentBytes)
        {
            return [Limit("bytes", settings.MaxDocumentBytes, bytes, string.Empty)];
        }

        var count = Bindings.Items(content, "elements").Count();
        if (count > settings.MaxElements)
        {
            return [Limit("elements", settings.MaxElements, count, "/elements")];
        }

        if (!migrator.Migrate(content).TryGetValue(out var document, out var unsupported))
        {
            return [Error(unsupported.Code.Value, "/" + DocumentMigrator.VersionProperty, [.. unsupported.Args.Select(a => (a.Key, a.Value))])];
        }

        var violations = SynopticSchema.ValidateDocument(document);
        if (violations.Count > 0)
        {
            return [.. violations.Select(v => Invalid("schema", v.Path, ("keyword", v.Keyword)))];
        }

        var context = new Context(draft, await LiveAsync(draft, entry.Ref, ct).ConfigureAwait(false), [.. draft.Editors.Select(e => sights.Of(e))]);
        if (Guid.Parse(Bindings.Text(document, "id")!) != entry.Ref.Id)
        {
            context.Problems.Add(Invalid("id_mismatch", "/id"));
        }

        Structure(document, context);
        await BindingsAsync(document, context, ct).ConfigureAwait(false);
        Elements(document, context);
        Warnings(document, context);
        await SlotsAsync(document, context, ct).ConfigureAwait(false);
        return context.Problems;
    }

    private async Task<Live> LiveAsync(IDraftView draft, ConfigObjectRef reference, CancellationToken ct)
    {
        if (await draft.GetLiveAsync(reference, ct).ConfigureAwait(false) is not { } live || !migrator.Migrate(live.Content).TryGetValue(out var document, out _))
        {
            return new Live([], []);
        }

        return new Live(
            [.. Bindings.Of(document).Select(b => (b.Kind, b.Id))],
            [.. Bindings.Items(document, "elements").SelectMany(Uses)]);
    }

    /// <summary>Properties, commands and expressions an element uses, as keys: what the published version used already stays a warning.</summary>
    private static IEnumerable<string> Uses(JsonElement element)
    {
        if (Bindings.Text(element, "command") is { } command)
        {
            yield return "command:" + Bindings.Text(element, "device") + Bindings.Object(element, "group")?.GetRawText() + ":" + command;
        }

        if (Bindings.Text(element, "device") is { } device && Bindings.Text(element, "property") is { } property)
        {
            yield return "property:" + device + ":" + property;
        }

        foreach (var condition in Bindings.Items(element, "appearance").Select(a => Bindings.Object(a, "when")).Append(Bindings.Object(element, "visibleWhen")))
        {
            if (condition is { } when && Bindings.Text(when, "expression") is { } expression)
            {
                yield return ExpressionUse(Bindings.Text(element, "device"), expression);
            }
        }
    }

    private static string ExpressionUse(string? device, string source) => "expression:" + device + ":" + source;

    private static void Structure(JsonElement document, Context context)
    {
        var layers = Unique(Bindings.Items(document, "layers"), "/layers", context);
        Unique(Bindings.Items(document, "smartSymbols"), "/smartSymbols", context);
        var ids = Unique(Bindings.Items(document, "elements"), "/elements", context);

        var definition = 0;
        foreach (var local in Bindings.Items(document, "smartSymbols"))
        {
            context.Problems.AddRange(SmartSymbolObjectType.Slots(local, "/smartSymbols/" + definition++));
        }

        var map = Bindings.Text(document, "kind") == "map";
        if (map && Bindings.Object(document, "map") is null)
        {
            context.Problems.Add(Invalid("required", "/map"));
        }

        Dictionary<string, List<string>> groups = new(StringComparer.Ordinal);
        var index = 0;
        foreach (var element in Bindings.Items(document, "elements"))
        {
            var path = "/elements/" + index++;
            if (!layers.Contains(Bindings.Text(element, "layer")!))
            {
                context.Problems.Add(Invalid("layer_unknown", path + "/layer"));
            }

            if (Bindings.Text(element, "type") == "device")
            {
                foreach (var coordinate in map ? (string[])["lon", "lat"] : ["x", "y"])
                {
                    if (!element.TryGetProperty(coordinate, out _))
                    {
                        context.Problems.Add(Invalid("required", path + "/" + coordinate));
                    }
                }
            }

            if (Bindings.Text(element, "type") != "group")
            {
                continue;
            }

            var children = Bindings.Items(element, "children").Select(c => c.GetString()!).ToList();
            if (children.Any(c => !ids.Contains(c)))
            {
                context.Problems.Add(Invalid("child_unknown", path + "/children"));
            }

            groups[Bindings.Text(element, "id")!] = children;
        }

        if (HasCycle(groups))
        {
            context.Problems.Add(Invalid("group_cycle", "/elements"));
        }
    }

    private static HashSet<string> Unique(IEnumerable<JsonElement> items, string path, Context context)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in items)
        {
            if (!ids.Add(Bindings.Text(item, "id")!))
            {
                context.Problems.Add(Invalid("id_duplicate", path + "/" + index + "/id"));
            }

            index++;
        }

        return ids;
    }

    /// <summary>Whether a group contains itself, without recursion: a document decides how deep its groups go.</summary>
    private static bool HasCycle(Dictionary<string, List<string>> groups)
    {
        Dictionary<string, bool> done = new(StringComparer.Ordinal);
        foreach (var start in groups.Keys)
        {
            var stack = new Stack<(string Id, bool Leave)>([(start, false)]);
            while (stack.TryPop(out var step))
            {
                if (step.Leave)
                {
                    done[step.Id] = true;
                    continue;
                }

                if (done.TryGetValue(step.Id, out var finished))
                {
                    if (!finished)
                    {
                        return true;
                    }

                    continue;
                }

                if (!groups.TryGetValue(step.Id, out var children))
                {
                    continue;
                }

                done[step.Id] = false;
                stack.Push((step.Id, true));
                foreach (var child in children)
                {
                    stack.Push((child, false));
                }
            }
        }

        return false;
    }

    private async Task BindingsAsync(JsonElement document, Context context, CancellationToken ct)
    {
        Dictionary<(BindingKind, Guid, bool), bool> known = [];
        var background = Bindings.Object(document, "canvas") is { } canvas ? Bindings.Object(canvas, "background") : null;
        foreach (var binding in Bindings.Of(document))
        {
            // A file is asked about as what it is used for: the background and a picture may be of different categories.
            var key = (binding.Kind, binding.Id, binding.Path.StartsWith("/canvas/", StringComparison.Ordinal));
            if (!known.TryGetValue(key, out var exists))
            {
                exists = binding.Kind switch
                {
                    BindingKind.Device => Known(DeviceId.From(binding.Id), context),
                    BindingKind.Location => registry.GetLocation(LocationId.From(binding.Id)).IsSuccess
                        ? context.Anyone(s => s.KnowsLocationAsEditor(LocationId.From(binding.Id)))
                        : context.Drafted(LocationType, binding.Id, created: true) is not null,
                    BindingKind.File => await UsableAsync(
                        binding.Id, binding.Path.StartsWith("/canvas/", StringComparison.Ordinal) && background is { } b ? [SynopticTypes.BackgroundCategory(Bindings.Text(b, "kind"))] : SynopticTypes.ImageCategories,
                        context, ct).ConfigureAwait(false),
                    BindingKind.Synoptic => await ExistsAsync(SynopticTypes.Document, binding.Id, context, ct).ConfigureAwait(false),
                    BindingKind.SmartSymbol => await ExistsAsync(SynopticTypes.SmartSymbol, binding.Id, context, ct).ConfigureAwait(false),
                    _ => await ExistsAsync(SynopticTypes.Automation, binding.Id, context, ct).ConfigureAwait(false),
                };
                known[key] = exists;
            }

            if (!exists)
            {
                var code = binding.Kind switch
                {
                    BindingKind.Device => SynopticErrors.DeviceMissing,
                    BindingKind.Location => SynopticErrors.LocationMissing,
                    BindingKind.File => SynopticErrors.FileMissing,
                    BindingKind.Synoptic => SynopticErrors.SynopticMissing,
                    BindingKind.SmartSymbol => SynopticErrors.SymbolMissing,
                    _ => SynopticErrors.AutomationMissing,
                };
                context.Add(context.Live.Bindings.Contains((binding.Kind, binding.Id)), code, binding.Path, ("id", binding.Id));
            }
        }

        // The background must fit what the document says it is.
        if (background is { } plan && Guid.TryParse(Bindings.Text(plan, "file"), out var file)
            && await FileAsync(file, [SynopticTypes.BackgroundCategory(Bindings.Text(plan, "kind"))], ct).ConfigureAwait(false) is { } info)
        {
            await BackgroundAsync(Bindings.Text(plan, "kind"), info, context, ct).ConfigureAwait(false);
        }
    }

    private async ValueTask BackgroundAsync(string? kind, Watchpoint.Files.Contracts.FileInfo info, Context context, CancellationToken ct)
    {
        var fits = kind switch
        {
            "image" => info.ContentType is "image/png" or "image/jpeg",
            "svg" => info.ContentType == "image/svg+xml",
            _ => true,
        };
        if (!fits)
        {
            context.Problems.Add(Invalid("background_kind", "/canvas/background/kind"));
        }
        else if (kind == "svg" && (await files.OpenAsync(info.Id, null, ct).ConfigureAwait(false)).TryGetValue(out var content, out _))
        {
            await using (content.ConfigureAwait(false))
            {
                if (!Pictures.SvgFits(content.Stream, info.Size))
                {
                    context.Problems.Add(Error(SynopticErrors.BackgroundTooLarge, "/canvas/background/file", ("limit", "svg"),
                        ("maxBytes", Pictures.MaxSvgBytes), ("maxNodes", Pictures.MaxSvgNodes)));
                }
            }
        }
    }

    private async ValueTask<Watchpoint.Files.Contracts.FileInfo?> FileAsync(Guid id, IReadOnlyList<string> categories, CancellationToken ct) =>
        (await files.GetInfoAsync(FileId.From(id), ct).ConfigureAwait(false)).TryGetValue(out var info, out _)
        && info.State == FileState.Available && categories.Contains(info.Category.Code) ? info : null;

    /// <summary>
    /// A device that is there and that an editor of the draft knows of, or that the draft itself creates: the same answer for "not there"
    /// and "not yours", so that the problems of a draft tell nothing about the rest of the site.
    /// </summary>
    private bool Known(DeviceId id, Context context) =>
        registry.GetDevice(id).IsSuccess ? context.Anyone(s => s.KnowsAsEditor(id)) : context.Drafted(DeviceType, id.Value, created: true) is not null;

    /// <summary>A plan file that is there and, when the published plan does not use it already, that an editor may read.</summary>
    private async ValueTask<bool> UsableAsync(Guid id, IReadOnlyList<string> categories, Context context, CancellationToken ct)
    {
        if (await FileAsync(id, categories, ct).ConfigureAwait(false) is not { } info)
        {
            return false;
        }

        if (context.Draft.Editors.Count == 0 || context.Live.Bindings.Contains((BindingKind.File, id)) || context.Draft.IsRollback)
        {
            return true;
        }

        var used = await references.GetAsync(info.Id, ct).ConfigureAwait(false);
        foreach (var editor in context.Draft.Editors)
        {
            if (await access.MayReadAsync(info, used, editor, sights.Of(editor), ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private static async ValueTask<bool> ExistsAsync(string type, Guid id, Context context, CancellationToken ct) =>
        (await context.Draft.GetAsync(new ConfigObjectRef(type, id), ct).ConfigureAwait(false)).Source is DraftObjectSource.Draft or DraftObjectSource.Live;

    /// <summary>Addresses, commands, properties and expressions, element by element.</summary>
    private void Elements(JsonElement document, Context context)
    {
        Dictionary<string, CompileResult> compiled = new(StringComparer.Ordinal);
        var index = 0;
        foreach (var element in Bindings.Items(document, "elements"))
        {
            var path = "/elements/" + index++;
            Addresses(element, path, context);
            var type = DefinitionOf(Bindings.Text(element, "device"), context);
            if (Bindings.Text(element, "command") is { } command)
            {
                Command(element, command, type, path, context);
            }

            if (Bindings.Text(element, "property") is { } property && type is not null && !HasProperty(type, property))
            {
                Property(context, Bindings.Text(element, "device"), property, path + "/property");
            }

            var series = 0;
            foreach (var item in Bindings.Items(element, "series"))
            {
                var at = path + "/series/" + series++;
                if (DefinitionOf(Bindings.Text(item, "device"), context) is { } of && !HasProperty(of, Bindings.Text(item, "property")!))
                {
                    Property(context, Bindings.Text(item, "device"), Bindings.Text(item, "property")!, at + "/property");
                }
            }

            if (Bindings.Object(element, "visibleWhen") is { } visible)
            {
                Condition(visible, path + "/visibleWhen", Bindings.Text(element, "device"), type, compiled, context);
            }

            var rule = 0;
            foreach (var appearance in Bindings.Items(element, "appearance"))
            {
                Condition(Bindings.Object(appearance, "when")!.Value, path + "/appearance/" + rule++ + "/when", Bindings.Text(element, "device"), type, compiled, context);
            }
        }
    }

    private void Addresses(JsonElement element, string path, Context context)
    {
        if (Bindings.Object(element, "target") is { } target && Bindings.Text(target, "url") is { } link && !UrlAllowList.Allows(settings.AllowedUrls, link))
        {
            context.Problems.Add(Error(SynopticErrors.UrlNotAllowed, path + "/target/url"));
        }

        // A page shown inside ours is https only.
        if (Bindings.Text(element, "url") is { } url && (!UrlAllowList.Allows(settings.AllowedUrls, url)
            || (Bindings.Text(element, "widget") == "webPage" && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))))
        {
            context.Problems.Add(Error(SynopticErrors.UrlNotAllowed, path + "/url"));
        }

        // The text widget is Markdown: no links, images or HTML, so that a document loads nothing from elsewhere.
        if (Bindings.Text(element, "widget") == "text" && Bindings.Object(element, "text") is { } text
            && text.EnumerateObject().Any(t => External(t.Value.GetString()!)))
        {
            context.Problems.Add(Error(SynopticErrors.UrlNotAllowed, path + "/text"));
        }
    }

    private static bool External(string markdown) =>
        markdown.Contains("](", StringComparison.Ordinal) || markdown.Contains("]:", StringComparison.Ordinal)
        || markdown.Contains("://", StringComparison.Ordinal) || markdown.Contains("www.", StringComparison.OrdinalIgnoreCase)
        || markdown.Select((c, i) => c == '<' && i + 1 < markdown.Length && (char.IsAsciiLetter(markdown[i + 1]) || markdown[i + 1] is '/' or '!')).Any(x => x);

    private DeviceTypeDefinition? DefinitionOf(string? device, Context context) =>
        Guid.TryParse(device, out var id) && Known(DeviceId.From(id), context)
        && (registry.GetDevice(DeviceId.From(id)).TryGetValue(out var found, out _) ? found.Type : TypeOf(context.Drafted(DeviceType, id))) is { } reference
        && types.Get(reference).TryGetValue(out var type, out _) ? type : null;

    /// <summary>The type (<c>id@version</c>) of a device that the draft creates; a wrong one is the device's problem, which its own entry tells.</summary>
    private static TypeRef? TypeOf(JsonElement? device)
    {
        var text = device is { ValueKind: JsonValueKind.Object } created ? Bindings.Text(created, "type") ?? string.Empty : string.Empty;
        var at = text.LastIndexOf('@');
        return at > 0 && TypeId.Parse(text[..at]).TryGetValue(out var id, out _) && SemVersion.Parse(text[(at + 1)..]).TryGetValue(out var version, out _)
            ? new TypeRef(id, version)
            : null;
    }

    private static bool HasProperty(DeviceTypeDefinition type, string property) => type.Properties.Keys.Any(k => k.Value == property);

    private static void Property(Context context, string? device, string property, string path) =>
        context.Add(context.Live.Uses.Contains("property:" + device + ":" + property), SynopticErrors.PropertyUnknown, path, ("property", property));

    private void Command(JsonElement element, string command, DeviceTypeDefinition? type, string path, Context context)
    {
        List<DeviceTypeDefinition?> targets = [];
        if (Bindings.Object(element, "group") is { } group)
        {
            var all = types.List(new TypeQuery());
            targets.AddRange(Bindings.Items(group, "types").Select(t => all.Where(d => d.Ref.Id.Value == t.GetString()).MaxBy(d => d.Ref.Version)));
        }
        else if (type is not null)
        {
            targets.Add(type);
        }
        else
        {
            return; // The device or its type is missing: said already, or by the device's own entry.
        }

        var arguments = element.TryGetProperty("arguments", out var given) ? given : JsonSerializer.SerializeToElement(new Dictionary<string, object>());
        var reason = targets.Select(t => t is null ? "type_unknown"
            : t.Commands.Values.FirstOrDefault(c => c.Path.Value == command) is not { } definition ? "command_unknown"
            : !values.ValidateArguments(definition, arguments).IsSuccess ? "arguments"
            : null).FirstOrDefault(r => r is not null);
        if (reason is not null)
        {
            context.Add(context.Live.Uses.Contains("command:" + Bindings.Text(element, "device") + Bindings.Object(element, "group")?.GetRawText() + ":" + command),
                SynopticErrors.CommandInvalid, path + "/command", ("command", command), ("reason", reason));
        }
    }

    private void Condition(JsonElement condition, string path, string? device, DeviceTypeDefinition? type, Dictionary<string, CompileResult> compiled, Context context)
    {
        if (Bindings.Text(condition, "property") is { } property && type is not null && !HasProperty(type, property))
        {
            Property(context, device, property, path + "/property");
        }

        if (Bindings.Text(condition, "expression") is not { } source || (device is not null && type is null))
        {
            return; // No expression, or its device is missing: said already.
        }

        // Only the element's own device: no other device can be named, so an expression tells nothing about one.
        var key = type?.Ref.ToString() + "\n" + source;
        if (!compiled.TryGetValue(key, out var result))
        {
            result = compiled[key] = expressions.Compile(source, ExpressionEnvironment.ForSynoptic(type is null ? [] : [type]), ExpectedType.Bool);
        }

        if (!result.Success)
        {
            // Published like that, or an earlier version that comes back: the plan goes on as it was although an attribute does not fit (EXP §4.5), so it can still be saved.
            var asBefore = (context.Draft.IsRollback || context.Live.Uses.Contains(ExpressionUse(device, source)))
                && expressions.Compile(source, new ExpressionEnvironment { DeviceTypes = type is null ? [] : [type], AttributesUnchecked = true }, ExpectedType.Bool).Success;
            var first = result.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error);
            (string Name, object? Value)[] args = [("diagnostic", first.Code), ("start", first.Start), ("length", first.Length),
                .. first.Args.Where(a => a.Key is "name").Select(a => (a.Key, a.Value))];
            if (asBefore)
            {
                context.Warn(SynopticErrors.ExpressionInvalid, path + "/expression", args);
            }
            else
            {
                context.Problems.Add(Error(SynopticErrors.ExpressionInvalid, path + "/expression", args));
            }
        }
    }

    /// <summary>The slots of a smart symbol that an instance leaves empty, by the definition of the plan, else that of the draft or the site.</summary>
    private static async Task SlotsAsync(JsonElement document, Context context, CancellationToken ct)
    {
        var known = Bindings.Items(document, "smartSymbols").GroupBy(d => Bindings.Text(d, "id")!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (JsonElement?)g.First(), StringComparer.Ordinal);
        var index = 0;
        foreach (var element in Bindings.Items(document, "elements"))
        {
            var path = "/elements/" + index++ + "/parameters";
            if (Bindings.Text(element, "type") != "smartSymbolInstance" || Bindings.Text(element, "definition") is not { } id)
            {
                continue;
            }

            if (!known.TryGetValue(id, out var definition))
            {
                definition = known[id] = Guid.TryParse(id, out var symbol)
                    ? (await context.Draft.GetAsync(new ConfigObjectRef(SynopticTypes.SmartSymbol, symbol), ct).ConfigureAwait(false)).Document?.Content : null;
            }

            foreach (var slot in definition is { } found ? SmartSymbolObjectType.EmptySlots(found, element) : [])
            {
                context.Warn(SynopticErrors.SlotEmpty, path, ("slot", slot));
            }
        }
    }

    private void Warnings(JsonElement document, Context context)
    {
        OutsideLocation(document, context);
        Overlaps(document, context);
        Translations(document, context);
    }

    private void OutsideLocation(JsonElement document, Context context)
    {
        if (!Guid.TryParse(Bindings.Text(document, "location"), out var location))
        {
            return;
        }

        var place = LocationId.From(location);
        Dictionary<LocationId, bool> inside = [];
        foreach (var binding in Bindings.Of(document).Where(b => b.Kind == BindingKind.Device))
        {
            if (!Known(DeviceId.From(binding.Id), context) || LocationOf(DeviceId.From(binding.Id), context) is not { } at)
            {
                continue;
            }

            if (!inside.TryGetValue(at, out var within))
            {
                within = inside[at] = Inside(at, place, context);
            }

            if (!within)
            {
                context.Warn(SynopticErrors.OutsideLocation, binding.Path, ("id", binding.Id));
            }
        }
    }

    /// <summary>Where a device is once the draft is published.</summary>
    private LocationId? LocationOf(DeviceId id, Context context) =>
        context.Drafted(DeviceType, id.Value) is { } drafted ? PlaceIn(drafted, "locationId")
        : registry.GetDevice(id).TryGetValue(out var device, out _) ? device.LocationId : null;

    /// <summary>Whether a location is another one or below it once the draft is published. A draft can put two into each other, which its own entries tell.</summary>
    private bool Inside(LocationId location, LocationId place, Context context)
    {
        HashSet<LocationId> passed = [];
        for (LocationId? at = location; at is { } current && passed.Add(current);)
        {
            if (current == place)
            {
                return true;
            }

            at = context.Drafted(LocationType, current.Value) is { } drafted ? PlaceIn(drafted, "parentId")
                : registry.GetLocation(current).TryGetValue(out var live, out _) ? live.ParentId : null;
        }

        return false;
    }

    private static LocationId? PlaceIn(JsonElement document, string field) =>
        document.ValueKind == JsonValueKind.Object && Guid.TryParse(Bindings.Text(document, field), out var id) ? LocationId.From(id) : null;

    /// <summary>Device symbols that cover more than 80 % of one another, and symbols too small to see; found through a grid.</summary>
    private static void Overlaps(JsonElement document, Context context)
    {
        var zoom = Zoom(document);
        List<(double X, double Y, double Size, string Id)> symbols = [];
        List<string> paths = [];
        var index = 0;
        foreach (var element in Bindings.Items(document, "elements"))
        {
            var path = "/elements/" + index++;
            if (Bindings.Text(element, "type") != "device" || Number(element, "x") is not { } x || Number(element, "y") is not { } y)
            {
                continue;
            }

            var size = (Number(element, "size") ?? SymbolSize) * (Number(element, "scale") ?? 1);
            if (size * zoom < 16)
            {
                context.Warn(SynopticErrors.SymbolTooSmall, path + "/size");
            }

            symbols.Add((x, y, size, Bindings.Text(element, "id")!));
            paths.Add(path);
        }

        if (symbols.Count < 2)
        {
            return;
        }

        var cell = Math.Max(1, symbols.Select(s => s.Size).Order().ElementAt(symbols.Count / 2));
        Dictionary<(long, long), List<int>> grid = [];
        for (var i = 0; i < symbols.Count && !context.Full(SynopticErrors.SymbolsOverlap); i++)
        {
            var (x, y, size, _) = symbols[i];
            var (column, row) = ((long)Math.Floor(x / cell), (long)Math.Floor(y / cell));
            var other = Neighbours(grid, column, row).FirstOrDefault(j => Covered(symbols[i], symbols[j]) > 0.8, -1);
            if (other >= 0)
            {
                context.Warn(SynopticErrors.SymbolsOverlap, paths[i], ("other", symbols[other].Id));
            }

            if (!grid.TryGetValue((column, row), out var here))
            {
                grid[(column, row)] = here = [];
            }

            // Symbols piled on one spot warn once each; the pile does not make every later one slower.
            if (here.Count < 16)
            {
                here.Add(i);
            }
        }
    }

    private static IEnumerable<int> Neighbours(Dictionary<(long, long), List<int>> grid, long column, long row)
    {
        for (var dx = -1; dx <= 1; dx++)
        {
            for (var dy = -1; dy <= 1; dy++)
            {
                if (grid.TryGetValue((column + dx, row + dy), out var found))
                {
                    foreach (var i in found)
                    {
                        yield return i;
                    }
                }
            }
        }
    }

    private static double Covered((double X, double Y, double Size, string Id) a, (double X, double Y, double Size, string Id) b)
    {
        double Side(double p, double q) => Math.Max(0, Math.Min(p + (a.Size / 2), q + (b.Size / 2)) - Math.Max(p - (a.Size / 2), q - (b.Size / 2)));
        var smaller = Math.Min(a.Size, b.Size);
        return Side(a.X, b.X) * Side(a.Y, b.Y) / (smaller * smaller);
    }

    /// <summary>The zoom a plan opens at: the stated one, else what fits it on a 1920 × 1080 screen.</summary>
    private static double Zoom(JsonElement document)
    {
        if (Bindings.Object(document, "settings") is { } settingsObject && Number(settingsObject, "defaultZoom") is { } stated)
        {
            return stated;
        }

        var canvas = Bindings.Object(document, "canvas")!.Value;
        return Math.Min(1920 / Number(canvas, "width")!.Value, 1080 / Number(canvas, "height")!.Value);
    }

    private static double? Number(JsonElement owner, string name) =>
        owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static void Translations(JsonElement document, Context context)
    {
        var expected = _languages.Where(l => Bindings.Object(document, "name")!.Value.TryGetProperty(l, out _)).ToList();
        void Check(JsonElement owner, string field, string path)
        {
            if (Bindings.Object(owner, field) is { } text && expected.FirstOrDefault(l => !text.TryGetProperty(l, out _)) is { } missing)
            {
                context.Warn(SynopticErrors.TranslationMissing, path + "/" + field, ("language", missing));
            }
        }

        var index = 0;
        foreach (var layer in Bindings.Items(document, "layers"))
        {
            Check(layer, "name", "/layers/" + index++);
        }

        index = 0;
        foreach (var element in Bindings.Items(document, "elements"))
        {
            var path = "/elements/" + index++;
            Check(element, "label", path);
            Check(element, "text", path);
            Check(element, "confirm", path);
        }
    }

    private static Problem Limit(string limit, long max, long actual, string path) =>
        Error(SynopticErrors.DocumentTooLarge, path, ("limit", limit), ("max", max), ("actual", actual));

    private static Problem Invalid(string reason, string path, params (string Name, object? Value)[] args) =>
        Error(SynopticErrors.DocumentInvalid, path, [("reason", reason), .. args]);

    private static Problem Error(string code, string path, params (string Name, object? Value)[] args) => New(ProblemSeverity.Error, code, path, args);

    private static Problem New(ProblemSeverity severity, string code, string path, (string Name, object? Value)[] args) =>
        new(severity, code, args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal), null, path, []);

    private sealed record Live(HashSet<(BindingKind, Guid)> Bindings, HashSet<string> Uses);

    private sealed class Context(IDraftView draft, Live live, IReadOnlyList<ISight> editors)
    {
        /// <summary>Whether one of the draft's editors may; yes when nobody is known.</summary>
        public bool Anyone(Func<ISight, bool> may) => editors.Count == 0 || editors.Any(may);

        private readonly Dictionary<string, int> _warnings = new(StringComparer.Ordinal);

        public IDraftView Draft => draft;

        private Dictionary<ConfigObjectRef, DraftEntry>? _registry;

        /// <summary>The document that the draft gives a location or a device, or <see langword="null"/> when it leaves it as it is.</summary>
        public JsonElement? Drafted(string type, Guid id, bool created = false) =>
            (_registry ??= draft.Entries.Where(e => e.Operation != EntryOperation.Delete && e.Ref.Type is LocationType or DeviceType).ToDictionary(e => e.Ref))
                .TryGetValue(new ConfigObjectRef(type, id), out var entry) && (!created || entry.Operation == EntryOperation.Create) ? entry.Content : null;

        public Live Live => live;

        public List<Problem> Problems { get; } = [];

        /// <summary>A missing target: a warning for what the published plan held or a rollback brings back, else an error.</summary>
        public void Add(bool published, string code, string path, params (string Name, object? Value)[] args)
        {
            if (published || draft.IsRollback)
            {
                Warn(code, path, args);
            }
            else if (Problems.Count < MaxWarnings * 10)
            {
                Problems.Add(Error(code, path, args));
            }
        }

        public bool Full(string code) => _warnings.GetValueOrDefault(code) >= MaxWarnings;

        public void Warn(string code, string path, params (string Name, object? Value)[] args)
        {
            if (!Full(code))
            {
                _warnings[code] = _warnings.GetValueOrDefault(code) + 1;
                Problems.Add(New(ProblemSeverity.Warning, code, path, args));
            }
        }
    }
}
