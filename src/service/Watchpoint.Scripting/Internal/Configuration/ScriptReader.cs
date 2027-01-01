using System.Text;
using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Validation;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Configuration;

/// <summary>Reads the document <c>scripts.script</c> (spec SCR §6). Its form is checked by the schema (CFG §4); this is what the schema cannot say.</summary>
internal static class ScriptReader
{
    /// <summary>The most files of a script.</summary>
    public const int MaxFiles = 50;

    /// <summary>The most bytes of all files of a script.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>The key of a document, or <see langword="null"/>.</summary>
    public static string? KeyOf(JsonElement? content) => Text(content, "key");

    /// <summary>Whether the script is switched on.</summary>
    public static bool Enabled(JsonElement content) => !content.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.False;

    /// <summary>The user it acts as; none when the document has no valid one.</summary>
    public static UserId IdentityOf(JsonElement content) => Guid.TryParse(Text(content, "identity"), out var id) ? UserId.From(id) : default;

    /// <summary>What is wrong with the files.</summary>
    public static IEnumerable<Problem> Check(JsonElement content)
    {
        if (!content.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        var count = 0;
        var bytes = 0L;
        foreach (var file in files.EnumerateObject())
        {
            count++;
            bytes += file.Value.ValueKind == JsonValueKind.String ? Encoding.UTF8.GetByteCount(file.Value.GetString()!) : 0;
            if (file.Name.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
            {
                yield return Error(ScriptErrors.DocumentTypeScript, JsonPointer.Append("/files", file.Name));
            }
            else if (!IsFileName(file.Name))
            {
                yield return Error(ScriptErrors.DocumentFileName, JsonPointer.Append("/files", file.Name), ("name", file.Name));
            }
        }

        if (count > MaxFiles || bytes > MaxBytes)
        {
            yield return Error(ScriptErrors.DocumentTooLarge, "/files", ("files", MaxFiles), ("kilobytes", MaxBytes / 1024));
        }

        if (Text(content, "entry") is { } entry && !files.TryGetProperty(entry, out _))
        {
            yield return Error(ScriptErrors.DocumentEntryMissing, "/entry", ("name", entry));
        }
    }

    /// <summary>The script as it is deployed. The document was checked when it was published.</summary>
    public static ScriptDocument Read(Guid id, long version, JsonElement content)
    {
        var defaults = ScriptLimits.Default;
        var limits = content.TryGetProperty("limits", out var given) ? given : default;
        return new ScriptDocument(id, KeyOf(content) ?? id.ToString("D"), version, Text(content, "entry") ?? string.Empty,
            [.. content.GetProperty("files").EnumerateObject().Select(f => new ScriptModuleSource(f.Name, f.Value.GetString() ?? string.Empty))])
        {
            Identity = IdentityOf(content),
            Enabled = Enabled(content),
            HttpEndpoints = content.TryGetProperty("httpEndpoints", out var endpoints) ? [.. endpoints.EnumerateArray().Select(e => e.GetGuid())] : [],
            EventTypes = ScriptEventTypes.Read(content),
            SkipStaleAfter = Number(content, "skipStaleAfter") is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
            Limits = defaults with
            {
                HeapBytes = Number(limits, "heapMb") is { } heap ? heap * 1024 * 1024 : defaults.HeapBytes,
                CpuPerInvocation = Number(limits, "cpuMs") is { } cpu ? TimeSpan.FromMilliseconds(cpu) : defaults.CpuPerInvocation,
                CpuSharePercent = Number(limits, "cpuSharePercent") is { } share ? (int)share : defaults.CpuSharePercent,
                MaxConcurrent = Number(limits, "concurrent") is { } concurrent ? (int)concurrent : defaults.MaxConcurrent,
                MaxTimers = Number(limits, "timers") is { } timers ? (int)timers : defaults.MaxTimers,
            },
        };
    }

    /// <summary>A problem that prevents publishing.</summary>
    public static Problem Error(string code, string? path, params (string Name, object? Value)[] args) =>
        new(ProblemSeverity.Error, code, args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal), null, path, []);

    /// <summary>Folders and a name of letters, digits, <c>_</c>, <c>-</c> and <c>.</c>, ending in <c>.js</c>: what an import of another file of the script can name.</summary>
    private static bool IsFileName(string name) =>
        name.Length <= 200 && name.EndsWith(".js", StringComparison.Ordinal)
        && name.Split('/').All(p => p.Length > 0 && p[0] != '.' && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'));

    internal static string? Text(JsonElement? value, string name) =>
        value is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    private static long? Number(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var found) ? found : null;
}
