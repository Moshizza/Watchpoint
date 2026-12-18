using System.Collections.Concurrent;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Watchpoint.ScriptHost.Isolates;

namespace Watchpoint.ScriptHost.Compiler;

/// <summary>
/// Resolves the imports of one script (SCR §5): its own files (relative paths), site libraries (<c>@site/&lt;lib&gt;</c>, deployed
/// with the script), the bundled utilities (<c>@wp/date</c>, <c>@wp/csv</c>, <c>@wp/crypto</c>) and the <c>watchpoint</c> API
/// module. Anything else (Node built-ins, packages, URLs, files outside the script) is refused with
/// <c>scr.module.not_allowed</c>; nothing is ever read from disk.
/// </summary>
internal sealed class ModuleLoader : DocumentLoader
{
    /// <summary>The name of the synthetic module that imports the entry and hands its exports to the runtime.</summary>
    public const string EntryName = "wp:entry";

    private static readonly ConcurrentDictionary<string, string> _resources = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, string> _modules;
    private readonly Func<string, object> _context;

    /// <param name="modules">The script's modules: normalized path (<c>main.js</c>, <c>lib/util.js</c>) or <c>@site/&lt;lib&gt;</c> → code.</param>
    /// <param name="context">The <c>import.meta.wp</c> value of a bundled module, by its specifier.</param>
    public ModuleLoader(IReadOnlyDictionary<string, string> modules, Func<string, object> context)
    {
        _modules = modules;
        _context = context;
    }

    /// <summary>The error code of a refused import.</summary>
    public const string NotAllowed = "scr.module.not_allowed";

    public override Task<Document> LoadDocumentAsync(DocumentSettings settings, DocumentInfo? sourceInfo, string specifier, DocumentCategory category, DocumentContextCallback contextCallback)
    {
        ArgumentNullException.ThrowIfNull(specifier);
        if (category != ModuleCategory.Standard)
        {
            throw Refused(specifier);
        }

        var name = Resolve(sourceInfo?.Name, specifier) ?? throw Refused(specifier);
        var info = new DocumentInfo(name) { Category = ModuleCategory.Standard };
        string code;
        if (Bundled(name) is { } resource)
        {
            code = resource;
            if (name is "watchpoint" or "@wp/crypto")
            {
                var value = _context(name);
                info.ContextCallback = _ => new Dictionary<string, object> { ["wp"] = value };
            }
        }
        else
        {
            code = _modules[name];
        }

        return Task.FromResult<Document>(new StringDocument(info, code));
    }

    /// <summary>
    /// The module a specifier names from a referrer, or <see langword="null"/> when not allowed. Relative specifiers resolve against
    /// the referrer's folder and may not leave the script; <c>.js</c> and <c>/index.js</c> are tried for extensionless paths.
    /// </summary>
    internal string? Resolve(string? referrer, string specifier)
    {
        if (specifier is "watchpoint" or "@wp/date" or "@wp/csv" or "@wp/crypto")
        {
            return specifier;
        }

        if (specifier.StartsWith("@site/", StringComparison.Ordinal))
        {
            return _modules.ContainsKey(specifier) ? specifier : null;
        }

        if (!specifier.StartsWith("./", StringComparison.Ordinal) && !specifier.StartsWith("../", StringComparison.Ordinal))
        {
            return null;
        }

        var folder = referrer is null || referrer == EntryName || referrer.StartsWith('@') || !referrer.Contains('/', StringComparison.Ordinal)
            ? string.Empty
            : referrer[..referrer.LastIndexOf('/')];
        if (referrer is not null && referrer.StartsWith('@'))
        {
            // Libraries import only other libraries and the bundled modules.
            return null;
        }

        var parts = new List<string>(folder.Length == 0 ? [] : folder.Split('/'));
        foreach (var segment in specifier.Split('/'))
        {
            switch (segment)
            {
                case "." or "":
                    continue;
                case "..":
                    if (parts.Count == 0)
                    {
                        return null;
                    }

                    parts.RemoveAt(parts.Count - 1);
                    break;
                default:
                    parts.Add(segment);
                    break;
            }
        }

        var path = string.Join('/', parts);
        foreach (var candidate in new[] { path, path + ".js", path + "/index.js" })
        {
            if (candidate.Length > 0 && _modules.ContainsKey(candidate) && !candidate.StartsWith('@'))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>The source of a bundled module (embedded resource), or <see langword="null"/>.</summary>
    internal static string? Bundled(string name) => name switch
    {
        "watchpoint" => Resource("watchpoint.js"),
        "@wp/date" => Resource("wp-date.js"),
        "@wp/csv" => Resource("wp-csv.js"),
        "@wp/crypto" => Resource("wp-crypto.js"),
        _ => null,
    };

    /// <summary>An embedded runtime file.</summary>
    internal static string Resource(string file) => _resources.GetOrAdd(file, static f =>
    {
        using var stream = typeof(ModuleLoader).Assembly.GetManifestResourceStream("Watchpoint.ScriptHost.Runtime." + f)
            ?? throw new InvalidOperationException($"Missing runtime resource {f}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    private static ScriptModuleException Refused(string specifier) => new(NotAllowed, $"{NotAllowed}: import of '{specifier}' is not allowed: scripts import their own files, @site/ libraries, @wp/ utilities and 'watchpoint'.");
}
