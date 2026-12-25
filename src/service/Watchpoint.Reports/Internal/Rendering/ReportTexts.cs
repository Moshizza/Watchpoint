using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Kernel.Text;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>The texts of reports by translation key: the app translations of the UI (embedded) and those of the device types, English when a language lacks one.</summary>
internal sealed partial class ReportTexts(ITypeResources? types = null)
{
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> _app = new(StringComparer.Ordinal);

    /// <summary>The texts of one language, for one report: type translations change when a package is installed.</summary>
    public Language For(string culture)
    {
        List<IReadOnlyDictionary<string, string>> bundles = [];
        foreach (var candidate in new[] { culture, SupportedCultures.Default }.Distinct(StringComparer.Ordinal))
        {
            bundles.Add(_app.GetOrAdd(candidate, App));
            if (types is not null)
            {
                bundles.Add(Flatten(types.GetTranslationBundle(candidate, out _)));
            }
        }

        return new Language(bundles);
    }

    /// <summary>The supported language of a culture name: <c>fr-CA</c> is <c>fr</c>, an unknown one English.</summary>
    public static string LanguageOf(string? culture) => culture?.Split('-')[0] is { } neutral && SupportedCultures.IsSupported(neutral) ? neutral : SupportedCultures.Default;

    private static Dictionary<string, string> App(string culture)
    {
        using var stream = typeof(ReportTexts).Assembly.GetManifestResourceStream($"Watchpoint.Reports.i18n.{culture}.json")!;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return Flatten(memory.ToArray());
    }

    private static Dictionary<string, string> Flatten(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        Add(document.RootElement, string.Empty);
        return texts;

        void Add(JsonElement node, string path)
        {
            if (node.ValueKind == JsonValueKind.Object)
            {
                foreach (var member in node.EnumerateObject())
                {
                    Add(member.Value, path.Length == 0 ? member.Name : path + "." + member.Name);
                }
            }
            else if (node.ValueKind == JsonValueKind.String)
            {
                texts[path] = node.GetString()!;
            }
        }
    }

    /// <summary>The texts of one language.</summary>
    internal sealed partial class Language(IReadOnlyList<IReadOnlyDictionary<string, string>> bundles)
    {
        /// <summary>The text of a key, or the part of the key that names the thing when there is none.</summary>
        public string Of(string key) => Find(key) ?? key.Split('.').Last(part => part is not ("title" or "name" or "label"));

        /// <summary>The text of a key with its arguments filled in.</summary>
        public string Of(string key, params (string Name, string Value)[] arguments) =>
            Argument().Replace(Of(key), m => arguments.FirstOrDefault(a => a.Name == m.Groups[1].Value).Value ?? m.Value);

        /// <summary>A text that stands for many events or states: its placeholders have no value here.</summary>
        public string Term(string key) => Argument().Replace(Of(key), "…");

        private string? Find(string key)
        {
            foreach (var bundle in bundles)
            {
                if (bundle.TryGetValue(key, out var text))
                {
                    return text;
                }
            }

            return null;
        }

        [GeneratedRegex(@"\{(\w+)\}")]
        private static partial Regex Argument();
    }
}
