using System.Globalization;
using System.Text;

namespace Watchpoint.Integration.Snmp.Mib;

/// <summary>The base type, enumerations and display hint a syntax resolves to through its textual conventions.</summary>
/// <param name="BaseType">The SMI base type (<c>INTEGER</c>, <c>OCTET STRING</c>, <c>Counter64</c>, …).</param>
/// <param name="Enums">The enumerated values, if any.</param>
/// <param name="DisplayHint">The closest textual convention's display hint, if any.</param>
/// <param name="TextualConvention">The outermost named type when it is not a base type (<c>DisplayString</c>, <c>TruthValue</c>).</param>
internal sealed record MibResolvedType(
    string BaseType,
    IReadOnlyDictionary<long, string>? Enums,
    string? DisplayHint,
    string? TextualConvention);

/// <summary>A conceptual table: its row entry, columns and index objects.</summary>
/// <param name="Table">The table node (<c>SEQUENCE OF</c>).</param>
/// <param name="Entry">The row node.</param>
/// <param name="Columns">The columns, by sub-identifier.</param>
/// <param name="Index">The index objects (those of the augmented row for <c>AUGMENTS</c>).</param>
/// <param name="ImpliedLast">Whether the last index is <c>IMPLIED</c>.</param>
internal sealed record MibTable(MibNode Table, MibNode Entry, IReadOnlyList<MibNode> Columns, IReadOnlyList<MibNode> Index, bool ImpliedLast);

/// <summary>What an import of MIB text produced (C-SNMP §5).</summary>
/// <param name="Modules">The module names the text defines.</param>
/// <param name="Problems">Parse and resolution problems of those modules.</param>
/// <param name="MissingModules">Modules they import that are not loaded; the user uploads them too.</param>
/// <param name="Objects">The number of objects defined.</param>
/// <param name="Notifications">The number of notifications defined.</param>
internal sealed record MibImportResult(
    IReadOnlyList<string> Modules,
    IReadOnlyList<MibProblem> Problems,
    IReadOnlyList<string> MissingModules,
    int Objects,
    int Notifications)
{
    /// <summary>Gets a value indicating whether the import has errors (warnings do not count).</summary>
    public bool HasErrors => Problems.Any(p => p.Error);
}

/// <summary>
/// The bundled MIBs plus the connection's site MIBs, resolved to OIDs: name ⇄ OID lookup with instance suffixes, textual convention
/// resolution, table structure (C-SNMP §5). Immutable once built; an import builds a new repository.
/// </summary>
internal sealed class MibRepository
{
    /// <summary>The maximum size of one site MIB text.</summary>
    public const int MaxTextSize = 2 * 1024 * 1024;

    /// <summary>The maximum number of site modules.</summary>
    public const int MaxSiteModules = 200;

    private static readonly HashSet<string> _baseTypes = new(StringComparer.Ordinal)
    {
        "INTEGER", "Integer32", "Unsigned32", "Gauge32", "Counter32", "Counter64", "TimeTicks", "IpAddress", "Opaque", "OCTET STRING",
        "OBJECT IDENTIFIER", "BITS", "Counter", "Gauge", "NetworkAddress", "SEQUENCE OF", "SEQUENCE", "CHOICE",
    };

    private static readonly HashSet<string> _importableKeywords = new(MibParser.Macros, StringComparer.Ordinal) { "TEXTUAL-CONVENTION" };

    private static readonly Dictionary<string, long> _roots = new(StringComparer.Ordinal) { ["ccitt"] = 0, ["iso"] = 1, ["joint-iso-ccitt"] = 2 };

    private static readonly Lazy<List<(string Name, string Text)>> _bundled = new(ReadBundled);

    private readonly Dictionary<string, MibModule> _modules = new(StringComparer.Ordinal);
    private readonly HashSet<string> _siteModules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MibNode> _byOid = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<MibNode>> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<MibNode>> _children = new(StringComparer.Ordinal);
    private readonly Dictionary<MibNode, string> _oids = [];
    private readonly List<MibProblem> _problems = [];

    private MibRepository()
    {
    }

    /// <summary>Gets the loaded modules by name.</summary>
    public IReadOnlyDictionary<string, MibModule> Modules => _modules;

    /// <summary>Gets the names of the site (imported) modules.</summary>
    public IReadOnlyCollection<string> SiteModules => _siteModules;

    /// <summary>Gets every problem of every loaded module.</summary>
    public IReadOnlyList<MibProblem> Problems => _problems;

    /// <summary>Gets the names of the bundled MIB files.</summary>
    public static IEnumerable<string> BundledNames => _bundled.Value.Select(b => b.Name);

    /// <summary>Builds a repository from the bundled MIBs and the given site MIB texts.</summary>
    public static MibRepository Create(IEnumerable<string>? siteTexts = null) => Create(siteTexts, out _);

    /// <summary>Builds a repository from the bundled MIBs and site MIB texts, with the import result of each text.</summary>
    public static MibRepository Create(IEnumerable<string>? siteTexts, out IReadOnlyList<MibImportResult> imports)
    {
        var repository = new MibRepository();
        foreach (var (_, text) in _bundled.Value)
        {
            foreach (var module in MibParser.Parse(text))
            {
                repository._modules[module.Name] = module;
            }
        }

        var parsed = new List<List<MibModule>>();
        foreach (var text in siteTexts ?? [])
        {
            if (text.Length > MaxTextSize)
            {
                parsed.Add([new MibModule { Name = "(text)", Size = text.Length, Problems = { new MibProblem("(text)", 0, "MIB text exceeds 2 MB", Error: true) } }]);
                continue;
            }

            var modules = MibParser.Parse(text);
            if (modules.Count == 0)
            {
                modules.Add(new MibModule { Name = "(text)", Size = text.Length, Problems = { new MibProblem("(text)", 1, "no module definition found", Error: true) } });
            }

            parsed.Add(modules);
            foreach (var module in modules.Where(m => m.Name != "(text)"))
            {
                if (repository._siteModules.Count >= MaxSiteModules && !repository._siteModules.Contains(module.Name))
                {
                    module.Problems.Add(new MibProblem(module.Name, 1, $"more than {MaxSiteModules} site modules: not loaded", Error: true));
                    continue;
                }

                if (repository._modules.ContainsKey(module.Name) && !repository._siteModules.Contains(module.Name))
                {
                    module.Problems.Add(new MibProblem(module.Name, 1, "replaces the bundled module of the same name"));
                }

                repository._modules[module.Name] = module;
                repository._siteModules.Add(module.Name);
            }
        }

        repository.Resolve();
        imports = [.. parsed.Select(repository.ResultOf)];
        return repository;
    }

    /// <summary>Gets the resolved OID of a node, or <see langword="null"/> when it does not resolve.</summary>
    public string? OidOf(MibNode node) => _oids.GetValueOrDefault(node);

    /// <summary>Finds a node by <c>MODULE::name</c>, <c>name</c> or numeric OID, ignoring any instance suffix.</summary>
    public MibNode? Find(string nameOrOid) => TryResolve(nameOrOid, out var oid) ? Lookup(oid, out _) : null;

    /// <summary>Resolves <c>MODULE::name[.suffix]</c>, <c>name[.suffix]</c> or a numeric OID (with or without a leading dot) to a numeric OID.</summary>
    public bool TryResolve(string nameOrOid, out string oid)
    {
        oid = string.Empty;
        if (string.IsNullOrWhiteSpace(nameOrOid))
        {
            return false;
        }

        var text = nameOrOid.Trim();
        if (text[0] == '.')
        {
            text = text[1..];
        }

        if (IsNumeric(text))
        {
            oid = text;
            return true;
        }

        string? module = null;
        var separator = text.IndexOf("::", StringComparison.Ordinal);
        if (separator >= 0)
        {
            module = text[..separator];
            text = text[(separator + 2)..];
        }

        var dot = text.IndexOf('.', StringComparison.Ordinal);
        var name = dot >= 0 ? text[..dot] : text;
        var suffix = dot >= 0 ? text[(dot + 1)..] : string.Empty;
        if (suffix.Length > 0 && !IsNumeric(suffix))
        {
            return false;
        }

        var node = module is null ? FindByName(name) : FindInModule(module, name);
        if (node is null || OidOf(node) is not { } baseOid)
        {
            return false;
        }

        oid = suffix.Length > 0 ? baseOid + "." + suffix : baseOid;
        return true;
    }

    /// <summary>Finds the deepest node whose OID is a prefix of <paramref name="oid"/>, with the remaining instance suffix.</summary>
    public MibNode? Lookup(string oid, out string suffix)
    {
        suffix = string.Empty;
        var current = oid.TrimStart('.');
        while (current.Length > 0)
        {
            if (_byOid.TryGetValue(current, out var node))
            {
                suffix = oid.TrimStart('.')[current.Length..].TrimStart('.');
                return node;
            }

            var dot = current.LastIndexOf('.');
            current = dot > 0 ? current[..dot] : string.Empty;
        }

        return null;
    }

    /// <summary>Gets <c>MODULE::name.suffix</c> for an OID, or the numeric OID when no node covers it.</summary>
    public string NameOf(string oid)
    {
        var node = Lookup(oid, out var suffix);
        return node is null ? oid.TrimStart('.') : suffix.Length > 0 ? node.FullName + "." + suffix : node.FullName;
    }

    /// <summary>Gets the child nodes of a node, by sub-identifier.</summary>
    public IReadOnlyList<MibNode> ChildrenOf(MibNode node) =>
        OidOf(node) is { } oid && _children.TryGetValue(oid, out var children) ? children : [];

    /// <summary>Resolves a node's syntax through its textual conventions.</summary>
    public MibResolvedType? TypeOf(MibNode node) => node.Syntax is null ? null : ResolveType(node.Syntax, node.Module);

    /// <summary>Gets the table structure of a table, row or column node.</summary>
    public MibTable? TableOf(MibNode node)
    {
        var table = node;
        if (node.Syntax?.Name != "SEQUENCE OF")
        {
            table = Parent(node) is { } parent && parent.Syntax?.Name == "SEQUENCE OF" ? parent
                : Parent(node) is { } row && Parent(row) is { } grand && grand.Syntax?.Name == "SEQUENCE OF" ? grand
                : null;
        }

        if (table is null || ChildrenOf(table).FirstOrDefault(c => c.Kind == MibNodeKind.Object) is not { } entry)
        {
            return null;
        }

        var indexOwner = entry;
        if (entry.Augments is { } augmented && FindByName(augmented, entry.Module) is { } target)
        {
            indexOwner = target;
        }

        var index = indexOwner.Index.Select(i => FindByName(i, indexOwner.Module)).OfType<MibNode>().ToList();
        var columns = ChildrenOf(entry).Where(c => c.Kind == MibNodeKind.Object).ToList();
        return new MibTable(table, entry, columns, index, indexOwner.ImpliedLast);
    }

    /// <summary>Gets the parent node of a node.</summary>
    public MibNode? Parent(MibNode node)
    {
        if (OidOf(node) is not { } oid)
        {
            return null;
        }

        var dot = oid.LastIndexOf('.');
        return dot > 0 ? Lookup(oid[..dot], out _) : null;
    }

    /// <summary>Gets every node with a resolved OID, in OID order.</summary>
    public IEnumerable<MibNode> AllNodes() => _byOid.OrderBy(p => p.Key, OidComparer.Instance).Select(p => p.Value);

    private static bool IsNumeric(string text)
    {
        if (text.Length == 0 || text[0] == '.' || text[^1] == '.')
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (!(char.IsAsciiDigit(text[i]) || (text[i] == '.' && text[i - 1] != '.')))
            {
                return false;
            }
        }

        return true;
    }

    private static List<(string Name, string Text)> ReadBundled()
    {
        var assembly = typeof(MibRepository).Assembly;
        var list = new List<(string Name, string Text)>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("mibs/", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            list.Add((name["mibs/".Length..], reader.ReadToEnd()));
        }

        return list;
    }

    private MibNode? FindByName(string name) => _byName.TryGetValue(name, out var nodes) ? nodes[0] : null;

    /// <summary>Finds a symbol as seen from a module: its own definitions, then its imports, then any module.</summary>
    private MibNode? FindByName(string name, string fromModule) => Symbol(fromModule, name) ?? FindByName(name);

    private MibNode? FindInModule(string module, string name) =>
        _modules.TryGetValue(module, out var m) ? m.Nodes.FirstOrDefault(n => n.Name == name && _oids.ContainsKey(n)) : null;

    private MibNode? Symbol(string module, string name, int depth = 0)
    {
        if (depth > 8 || !_modules.TryGetValue(module, out var m))
        {
            return null;
        }

        return m.Nodes.FirstOrDefault(n => n.Name == name)
            ?? (m.Imports.TryGetValue(name, out var from) ? Symbol(from, name, depth + 1) : null);
    }

    private MibTypeDefinition? TypeSymbol(string module, string name, out string definingModule, int depth = 0)
    {
        definingModule = module;
        if (depth > 8 || !_modules.TryGetValue(module, out var m))
        {
            return null;
        }

        if (m.Types.TryGetValue(name, out var type))
        {
            return type;
        }

        if (m.Imports.TryGetValue(name, out var from))
        {
            return TypeSymbol(from, name, out definingModule, depth + 1);
        }

        // Undeclared use of a well-known TC (vendor MIBs often forget the import).
        foreach (var other in _modules.Values)
        {
            if (other.Types.TryGetValue(name, out var found))
            {
                definingModule = other.Name;
                return found;
            }
        }

        return null;
    }

    private MibResolvedType ResolveType(MibSyntax syntax, string module)
    {
        var enums = syntax.Enums;
        string? hint = null;
        string? convention = _baseTypes.Contains(syntax.Name) ? null : syntax.Name;
        var current = syntax;
        var currentModule = module;
        for (var depth = 0; depth < 16 && !_baseTypes.Contains(current.Name); depth++)
        {
            if (TypeSymbol(currentModule, current.Name, out var defining) is not { } definition)
            {
                break;
            }

            hint ??= definition.DisplayHint;
            enums ??= definition.Syntax.Enums;
            current = definition.Syntax;
            currentModule = defining;
        }

        return new MibResolvedType(current.Name, enums, hint, convention);
    }

    private void Resolve()
    {
        foreach (var module in _modules.Values)
        {
            _problems.AddRange(module.Problems);
            CheckImports(module);
        }

        // SMIv2 modules first, so their names win over the SMIv1 aliases of the same OIDs (sysDescr is SNMPv2-MIB, not RFC1213-MIB).
        foreach (var module in _modules.Values.OrderBy(m => m.Imports.ContainsValue("RFC1155-SMI") ? 1 : 0))
        {
            foreach (var node in module.Nodes)
            {
                var oid = ResolveOid(node, 0);
                if (oid is null)
                {
                    var problem = new MibProblem(module.Name, node.Line, $"cannot resolve the OID of {node.Name}", Error: true);
                    module.Problems.Add(problem);
                    _problems.Add(problem);
                    continue;
                }

                if (!_byName.TryGetValue(node.Name, out var named))
                {
                    _byName[node.Name] = named = [];
                }

                named.Add(node);

                // The first definition of an OID wins.
                if (_byOid.TryAdd(oid, node))
                {
                    var dot = oid.LastIndexOf('.');
                    if (dot > 0)
                    {
                        var parent = oid[..dot];
                        if (!_children.TryGetValue(parent, out var list))
                        {
                            _children[parent] = list = [];
                        }

                        list.Add(node);
                    }
                }
            }
        }

        foreach (var list in _children.Values)
        {
            list.Sort((a, b) => OidComparer.Instance.Compare(_oids[a], _oids[b]));
        }
    }

    private void CheckImports(MibModule module)
    {
        foreach (var group in module.Imports.GroupBy(i => i.Value, i => i.Key))
        {
            if (!_modules.TryGetValue(group.Key, out var from))
            {
                var symbols = group.Where(s => !_importableKeywords.Contains(s)).ToList();
                if (symbols.Count > 0)
                {
                    var problem = new MibProblem(module.Name, 1, $"missing module {group.Key} (imports {string.Join(", ", symbols)})", Error: true);
                    module.Problems.Add(problem);
                    _problems.Add(problem);
                }

                continue;
            }

            foreach (var symbol in group.Where(s => !_importableKeywords.Contains(s)))
            {
                if (!from.Types.ContainsKey(symbol) && !from.Nodes.Any(n => n.Name == symbol) && !from.Imports.ContainsKey(symbol))
                {
                    var problem = new MibProblem(module.Name, 1, $"{symbol} is not defined in {group.Key}");
                    module.Problems.Add(problem);
                    _problems.Add(problem);
                }
            }
        }
    }

    /// <summary>The modules a set of modules imports from that are not loaded.</summary>
    private List<string> MissingModulesOf(IEnumerable<MibModule> modules) =>
        [.. modules.SelectMany(m => m.Imports.Where(i => !_importableKeywords.Contains(i.Key)).Select(i => i.Value))
            .Where(name => !_modules.ContainsKey(name)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private MibImportResult ResultOf(List<MibModule> modules) => new(
        [.. modules.Select(m => m.Name)],
        [.. modules.SelectMany(m => m.Problems)],
        MissingModulesOf(modules),
        modules.Sum(m => m.Nodes.Count(n => n.Kind == MibNodeKind.Object)),
        modules.Sum(m => m.Nodes.Count(n => n.Kind == MibNodeKind.Notification)));

    private string? ResolveOid(MibNode node, int depth)
    {
        if (_oids.TryGetValue(node, out var known))
        {
            return known;
        }

        if (depth > 64)
        {
            return null;
        }

        var builder = new StringBuilder();
        if (node.TrapEnterprise is { } enterprise)
        {
            // SMIv1 trap: enterprise.0.specific (RFC 3584 §3.1).
            if (Symbol(node.Module, enterprise) is not { } enterpriseNode || ResolveOid(enterpriseNode, depth + 1) is not { } enterpriseOid)
            {
                return null;
            }

            builder.Append(enterpriseOid).Append(".0");
        }

        for (var i = 0; i < node.Value.Count; i++)
        {
            var component = node.Value[i];
            string? part;
            if (component.Number is { } number)
            {
                part = number.ToString(CultureInfo.InvariantCulture);
            }
            else if (i == 0 && component.Name is { } name)
            {
                part = _roots.TryGetValue(name, out var root) ? root.ToString(CultureInfo.InvariantCulture)
                    : Symbol(node.Module, name) is { } parent && parent != node ? ResolveOid(parent, depth + 1)
                    : null;
            }
            else
            {
                part = null;
            }

            if (part is null)
            {
                return null;
            }

            if (builder.Length > 0)
            {
                builder.Append('.');
            }

            builder.Append(part);
        }

        var oid = builder.ToString();
        _oids[node] = oid;
        return oid;
    }

    /// <summary>Orders numeric OIDs by component values.</summary>
    internal sealed class OidComparer : IComparer<string>
    {
        public static readonly OidComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null || y is null)
            {
                return x is null ? -1 : 1;
            }

            var a = x.AsSpan().TrimStart('.');
            var b = y.AsSpan().TrimStart('.');
            while (a.Length > 0 && b.Length > 0)
            {
                var ia = a.IndexOf('.');
                var ib = b.IndexOf('.');
                var pa = ia < 0 ? a : a[..ia];
                var pb = ib < 0 ? b : b[..ib];
                var c = pa.Length != pb.Length ? pa.Length.CompareTo(pb.Length) : pa.SequenceCompareTo(pb);
                if (c != 0)
                {
                    return c;
                }

                a = ia < 0 ? [] : a[(ia + 1)..];
                b = ib < 0 ? [] : b[(ib + 1)..];
            }

            return a.Length.CompareTo(b.Length);
        }
    }
}
